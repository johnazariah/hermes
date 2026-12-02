module Hermes.Tests.EvidenceResolutionHttpTests

open System
open System.Text.Json
open System.Threading.Tasks
open Xunit
open Hermes.Core
open Hermes.Tests.HttpRegressionFixture
open Hermes.Tests.RetrievalHttpFixtures

let private payslip (gross: int) =
    """{"document_type":"payslip","confidence":0.93,"summary":"Synthetic payslip","tags":[],"fields":{"gross_pay":GROSS,"super_guarantee":598,"allowances":160,"fringe_benefits":210}}"""
        .Replace("GROSS", string gross)

let private text key (element: JsonElement) =
    element.GetProperty(key: string).GetString() |> Option.ofObj |> Option.defaultValue ""

let private integer key (element: JsonElement) = element.GetProperty(key: string).GetInt64()

let private archiveId server =
    task {
        let! reply = rawCall server "hermes_get_archive_identity" "{}"
        let data = payload reply
        Assert.Equal("available", text "status" data)
        return text "archiveId" data
    }

let private reference server documentId =
    task {
        let! archive = archiveId server
        let! reply = mcpCall server "hermes_get_comprehension" (box {| document_id = documentId |})
        let data = payload reply
        return
            {| archive_id = archive
               document_id = documentId
               publication_generation = integer "publicationGeneration" data
               source_sha256 = data.GetProperty("source") |> text "sha256"
               publication_sha256 = text "publicationSha256" data |}
    }

let private resolve server (arguments: obj | null) =
    task {
        let! reply = mcpCall server "hermes_resolve_evidence" arguments
        return payload reply
    }

let private flip (digest: string) =
    (if digest[0] = '0' then "1" else "0") + digest.Substring 1

[<Fact; Trait("Category", "Integration")>]
let ``EvidenceResolution_ArchiveIdentity_StableAcrossCallsAndSchemaInitAndDistinctPerArchive`` () =
    withServer None (fun first -> task {
        let! listing = post first "/mcp" (box {| jsonrpc = "2.0"; id = 1; method = "tools/list" |})
        let tools = listing.GetProperty("result").GetProperty("tools").EnumerateArray() |> Seq.toList
        for name in [ "hermes_get_archive_identity"; "hermes_resolve_evidence" ] do
            let tool = tools |> List.find (fun tool -> text "name" tool = name)
            Assert.True(tool.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean())
        let! id = archiveId first
        Assert.True(Guid.TryParseExact(id, "D") |> fst)
        do! TestHelpers.initV5 first.Db
        let! again = archiveId first
        Assert.Equal(id, again)
        do! withServer None (fun second -> task {
            let! other = archiveId second
            Assert.NotEqual<string>(id, other)
        })
    })

[<Fact; Trait("Category", "Integration")>]
let ``EvidenceResolution_Resolve_ExactReference_ReturnsMetadataWithoutPaths`` () =
    withServer None (fun server -> task {
        let! id = seedComprehension server "/archive/evidence/payslip.txt" (payslip 5200)
        let! tuple = reference server id
        let! data = resolve server tuple
        Assert.Equal("resolved", text "status" data)
        Assert.Equal(tuple.archive_id, text "archiveId" data)
        Assert.Equal(id, integer "documentId" data)
        Assert.Equal(0L, integer "publicationGeneration" data)
        Assert.Equal(tuple.source_sha256, text "sourceSha256" data)
        Assert.Equal(tuple.publication_sha256, text "publicationSha256" data)
        Assert.Equal("source.png", data.GetProperty("document") |> text "originalName")
        Assert.Equal("invoices", data.GetProperty("effectiveMetadata") |> text "category")
        let raw = data.GetRawText()
        for forbidden in [ "savedPath"; "sourcePath"; "/archive"; "evidence/payslip" ] do
            Assert.DoesNotContain(forbidden, raw)
        let! upper = resolve server {| tuple with source_sha256 = tuple.source_sha256.ToUpperInvariant() |}
        Assert.Equal("resolved", text "status" upper)
    })

[<Fact; Trait("Category", "Integration")>]
let ``EvidenceResolution_Resolve_EachDifferingMember_ReportsMismatchWithCurrentReference`` () =
    withServer None (fun server -> task {
        let! id = seedComprehension server "/archive/evidence/payslip.txt" (payslip 5200)
        let! tuple = reference server id
        let cases =
            [ "publication_generation", box {| tuple with publication_generation = 7L |}
              "source_sha256", box {| tuple with source_sha256 = flip tuple.source_sha256 |}
              "publication_sha256", box {| tuple with publication_sha256 = flip tuple.publication_sha256 |} ]
        for field, arguments in cases do
            let! data = resolve server arguments
            Assert.Equal("mismatch", text "status" data)
            Assert.Equal<string list>([ field ], [ for item in data.GetProperty("mismatched").EnumerateArray() -> item.GetString() |> Option.ofObj |> Option.defaultValue "" ])
            Assert.Equal(tuple.publication_sha256, data.GetProperty("current") |> text "publicationSha256")
        let! foreign = resolve server {| tuple with archive_id = Guid.NewGuid().ToString("D") |}
        Assert.Equal("archive_mismatch", text "status" foreign)
        Assert.Equal(tuple.archive_id, text "archiveId" foreign)
        let! unknown = resolve server {| tuple with document_id = 99L |}
        Assert.Equal("missing", text "status" unknown)
    })

[<Fact; Trait("Category", "Integration")>]
let ``EvidenceResolution_Resolve_SupersededPublication_MismatchesAndNewReferenceResolves`` () =
    withServer None (fun server -> task {
        let! id = seedComprehension server "/archive/evidence/payslip.txt" (payslip 5200)
        let! old = reference server id
        let! before = resolve server old
        Assert.Equal("resolved", text "status" before)
        do! executeSql server "INSERT INTO document_generations(document_id,generation) VALUES (@id,1)"
                [ "@id", Database.boxVal id ]
        do! persistCanonical server id 1L (payslip 5225)
        let! stale = resolve server old
        Assert.Equal("mismatch", text "status" stale)
        let! fresh = reference server id
        Assert.Equal(1L, fresh.publication_generation)
        Assert.NotEqual<string>(old.publication_sha256, fresh.publication_sha256)
        Assert.Equal(fresh.publication_sha256, stale.GetProperty("current") |> text "publicationSha256")
        Assert.Equal(1L, stale.GetProperty("current") |> integer "publicationGeneration")
        let! current = resolve server fresh
        Assert.Equal("resolved", text "status" current)
    })

[<Fact; Trait("Category", "Integration")>]
let ``EvidenceResolution_Resolve_MissingPublication_ReportsCodeWithoutPaths`` () =
    withServer None (fun server -> task {
        let! id = seedComprehension server "/archive/evidence/payslip.txt" (payslip 5200)
        let! tuple = reference server id
        do! executeSql server "DELETE FROM stage_publications WHERE document_id=@id" [ "@id", Database.boxVal id ]
        let! gone = resolve server tuple
        Assert.NotEqual<string>("resolved", text "status" gone)
        Assert.DoesNotContain("/archive", gone.GetRawText())
    })

[<Theory; Trait("Category", "Integration")>]
[<InlineData("""{"document_id":1,"publication_generation":0,"source_sha256":"%D","publication_sha256":"%D"}""")>]
[<InlineData("""{"archive_id":"a","document_id":0,"publication_generation":0,"source_sha256":"%D","publication_sha256":"%D"}""")>]
[<InlineData("""{"archive_id":"a","document_id":1,"publication_generation":-1,"source_sha256":"%D","publication_sha256":"%D"}""")>]
[<InlineData("""{"archive_id":"a","document_id":1,"publication_generation":0,"source_sha256":"%S","publication_sha256":"%D"}""")>]
[<InlineData("""{"archive_id":"a","document_id":1,"publication_generation":0,"source_sha256":"%D","publication_sha256":"not-hex"}""")>]
[<InlineData("""{"archive_id":"a","document_id":1,"publication_generation":"0","source_sha256":"%D","publication_sha256":"%D"}""")>]
let ``EvidenceResolution_Resolve_MalformedArguments_ReturnsProtocolError`` (template: string) =
    withServer None (fun server -> task {
        let arguments = template.Replace("%D", String('a', 64)).Replace("%S", String('a', 63))
        let! response = rawCall server "hermes_resolve_evidence" arguments
        Assert.Equal(-32602, response.GetProperty("error").GetProperty("code").GetInt32())
    })
