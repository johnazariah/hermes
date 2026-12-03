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

let private expectMismatch server (field: string) (arguments: obj | null) (currentPublication: string) =
    task {
        let! data = resolve server arguments
        Assert.Equal("mismatch", text "status" data)
        let mismatched = [ for item in data.GetProperty("mismatched").EnumerateArray() -> item.GetString() |> Option.ofObj |> Option.defaultValue "" ]
        Assert.Equal<string list>([ field ], mismatched)
        Assert.Equal(currentPublication, data.GetProperty("current") |> text "publicationSha256")
    }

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
        let current = tuple.publication_sha256
        do! expectMismatch server "publication_generation" (box {| tuple with publication_generation = 7L |}) current
        do! expectMismatch server "source_sha256" (box {| tuple with source_sha256 = flip tuple.source_sha256 |}) current
        do! expectMismatch server "publication_sha256" (box {| tuple with publication_sha256 = flip tuple.publication_sha256 |}) current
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

// ─── Freshness contract: what a successful resolve does and does not promise ───
// A reply describes one instant inside the call. Nothing is held afterwards, so every case below
// is "resolve at T1, something changes, resolve at T2", and the replies show which changes a
// consumer can see at T2 and which it cannot.

let private readyFeed server =
    task {
        let! reply = mcpCall server "hermes_list_ready_documents" (box {| since_sequence = 0L; limit = 10 |})
        return [ for row in (payload reply).EnumerateArray() -> row.GetRawText() ]
    }

let private metadataOf (data: JsonElement) = data.GetProperty("effectiveMetadata").GetRawText()

// seedComprehension completes the stages before it publishes, so the document is not in the feed yet.
let private announce server id =
    task {
        do! executeSql server "DELETE FROM stage_completions WHERE document_id=@id AND stage_name='deep-comprehend'"
                [ "@id", Database.boxVal id ]
        do! PipelineV5.markCompleted server.Db id "deep-comprehend"
    }

let private sourcePath = "/archive/evidence/freshness.txt"

let private sourceBytes = Text.Encoding.UTF8.GetBytes("immutable synthetic source " + sourcePath)

let private applyCorrection (server: Server) id (field: string) (value: string) =
    task {
        let! corrected = DocumentManagement.correctField server.Db id field value None
        Assert.Equal(Ok (), corrected)
    }

[<Fact; Trait("Category", "Integration")>]
let ``EvidenceResolution_Resolve_MetadataOnlyCorrection_StaysResolvedWithNewMetadataAndNoFeedSignal`` () =
    withServer None (fun server -> task {
        let! id = seedComprehension server sourcePath (payslip 5200)
        do! announce server id
        let! tuple = reference server id
        let! feedBefore = readyFeed server
        let! t1 = resolve server tuple
        Assert.Equal("resolved", text "status" t1)
        do! applyCorrection server id "category" "tax_records"
        do! applyCorrection server id "extracted_vendor" "Synthetic Employer Pty Ltd"
        do! applyCorrection server id "extracted_amount" "5200.5"
        let! t2 = resolve server tuple
        Assert.Equal("resolved", text "status" t2)
        Assert.NotEqual<string>(metadataOf t1, metadataOf t2)
        Assert.Equal("tax_records", t2.GetProperty("effectiveMetadata") |> text "category")
        Assert.Equal(0L, integer "publicationGeneration" t2)
        Assert.Equal(tuple.publication_sha256, text "publicationSha256" t2)
        let! feedAfter = readyFeed server
        Assert.Equal<string list>(feedBefore, feedAfter)
        Assert.Equal(1, feedAfter.Length)
        let! again = reference server id
        Assert.Equal(tuple, again)
    })

// The same batch the fixture harness posts (tests/SyntheticFixtures/serve-ready-payslip.mjs "correct-metadata").
// The amount is deliberately non-integer and differs from the payslip's gross_pay: it is a metadata observation only.
let private harnessCorrection =
    """{"corrections":[{"field":"extracted_vendor","value":"Example Pty Ltd"},{"field":"extracted_amount","value":"5200.50"},{"field":"extracted_date","value":"2025-09-15"}],"note":"Synthetic metadata correction (fixture only)"}"""

let private grossPay server documentId =
    task {
        let! reply = mcpCall server "hermes_get_comprehension" (box {| document_id = documentId |})
        return (payload reply).GetProperty("comprehension").GetProperty("fields").GetProperty("gross_pay").GetInt64()
    }

let private correct (client: Net.Http.HttpClient) (id: int64) (body: string) =
    task {
        use content = new Net.Http.StringContent(body, Text.Encoding.UTF8, "application/json")
        use! response = client.PostAsync($"/api/documents/{id}/correct", content)
        let! reply = response.Content.ReadAsStringAsync()
        return int response.StatusCode, reply
    }

let private metadataProperty name (data: JsonElement) = data.GetProperty("effectiveMetadata").GetProperty(name: string)

[<Fact; Trait("Category", "Integration")>]
let ``EvidenceResolution_Resolve_AuthenticatedHttpCorrection_ChangesEffectiveMetadataOnly`` () =
    withServer None (fun server -> task {
        let! id = seedComprehension server sourcePath (payslip 5200)
        do! announce server id
        let! tuple = reference server id
        let! feedBefore = readyFeed server
        let! t1 = resolve server tuple
        Assert.NotEqual("Example Pty Ltd", (metadataProperty "vendor" t1).GetString())
        Assert.NotEqual(5200.5, (metadataProperty "amount" t1).GetDouble())
        use guest = newGuestClient server
        let! refused, _ = correct guest id harnessCorrection
        Assert.Equal(401, refused)
        let! untouched = resolve server tuple
        Assert.Equal(metadataOf t1, metadataOf untouched)
        let! status, reply = correct server.Client id harnessCorrection
        Assert.Equal(200, status)
        Assert.Equal("""{"corrected":true}""", reply)
        let! t2 = resolve server tuple
        Assert.Equal("resolved", text "status" t2)
        Assert.Equal("Example Pty Ltd", (metadataProperty "vendor" t2).GetString())
        Assert.Equal("2025-09-15", (metadataProperty "date" t2).GetString())
        Assert.Equal(JsonValueKind.Number, (metadataProperty "amount" t2).ValueKind)
        Assert.Equal(5200.5, (metadataProperty "amount" t2).GetDouble())
        let! gross = grossPay server id
        Assert.Equal(5200L, gross)
        Assert.Equal(text "category" (t1.GetProperty "effectiveMetadata"), text "category" (t2.GetProperty "effectiveMetadata"))
        Assert.Equal(tuple.publication_sha256, text "publicationSha256" t2)
        Assert.Equal(tuple.source_sha256, t2.GetProperty("sourceSha256").GetString())
        Assert.Equal(tuple.publication_generation, integer "publicationGeneration" t2)
        let! feedAfter = readyFeed server
        Assert.Equal<string list>(feedBefore, feedAfter)
        let! again = reference server id
        Assert.Equal(tuple, again)
    })

[<Theory; Trait("Category", "Integration")>]
[<InlineData("extracted_vendor", "vendor", "Example Pty Ltd", "\"Example Pty Ltd\"")>]
[<InlineData("extracted_vendor", "vendor", "", "\"\"")>]
[<InlineData("extracted_date", "date", "", "\"\"")>]
[<InlineData("extracted_amount", "amount", "5200", "5200")>]
[<InlineData("extracted_amount", "amount", "5200.50", "5200.5")>]
[<InlineData("extracted_amount", "amount", "not-a-number", "null")>]
[<InlineData("extracted_amount", "amount", "", "null")>]
let ``EvidenceResolution_Resolve_HttpCorrectionValue_ReadsBackWithDocumentedNullSemantics`` (field: string, property: string, value: string, expected: string) =
    withServer None (fun server -> task {
        let! id = seedComprehension server sourcePath (payslip 5200)
        let! tuple = reference server id
        let body = JsonSerializer.Serialize({| corrections = [ {| field = field; value = value |} ] |})
        let! status, _ = correct server.Client id body
        Assert.Equal(200, status)
        let! resolved = resolve server tuple
        Assert.Equal("resolved", text "status" resolved)
        Assert.Equal(expected, (metadataProperty property resolved).GetRawText())
    })

[<Theory; Trait("Category", "Integration")>]
[<InlineData("""{"corrections":[{"field":"extracted_vendor","value":null}]}""", "value must be a string")>]
[<InlineData("""{"corrections":[{"field":"extracted_amount","value":5200}]}""", "value must be a string")>]
[<InlineData("""{"corrections":[{"field":"extracted_vendor"}]}""", "value is required")>]
[<InlineData("""{"corrections":[{"field":"gross_pay","value":"1"}]}""", "Field 'gross_pay' is not correctable")>]
[<InlineData("""{"corrections":[{"field":"extracted_vendor","value":"must-not-persist"},{"field":"extracted_amount","value":null}]}""", "value must be a string")>]
let ``EvidenceResolution_Resolve_InvalidHttpCorrection_IsRejectedAndLeavesMetadataUnchanged`` (body: string, error: string) =
    withServer None (fun server -> task {
        let! id = seedComprehension server sourcePath (payslip 5200)
        let! tuple = reference server id
        let! before = resolve server tuple
        let! status, reply = correct server.Client id body
        Assert.Equal(400, status)
        Assert.Equal(error, (json reply).GetProperty("error").GetString())
        let! after = resolve server tuple
        Assert.Equal("resolved", text "status" after)
        Assert.Equal(metadataOf before, metadataOf after)
    })

[<Fact; Trait("Category", "Integration")>]
let ``EvidenceResolution_Resolve_HttpCorrectionThenRepublication_KeepsCorrectedMetadataOnNewGeneration`` () =
    withServer None (fun server -> task {
        let! id = seedComprehension server sourcePath (payslip 5200)
        let! old = reference server id
        let! status, _ = correct server.Client id harnessCorrection
        Assert.Equal(200, status)
        do! executeSql server "INSERT INTO document_generations(document_id,generation) VALUES (@id,1)"
                [ "@id", Database.boxVal id ]
        do! persistCanonical server id 1L (payslip 5225)
        let! fresh = reference server id
        Assert.Equal(1L, fresh.publication_generation)
        let! stale = resolve server old
        Assert.Equal("mismatch", text "status" stale)
        let! current = resolve server fresh
        Assert.Equal("resolved", text "status" current)
        Assert.Equal("Example Pty Ltd", (metadataProperty "vendor" current).GetString())
        Assert.Equal(5200.5, (metadataProperty "amount" current).GetDouble())
        Assert.Equal("2025-09-15", (metadataProperty "date" current).GetString())
    })

[<Fact; Trait("Category", "Integration")>]
let ``EvidenceResolution_Resolve_SourceUnavailable_HoldsOnlyWhileUnavailableAndLeaksNoPath`` () =
    withServer None (fun server -> task {
        let! id = seedComprehension server sourcePath (payslip 5200)
        let! tuple = reference server id
        let! t1 = resolve server tuple
        Assert.Equal("resolved", text "status" t1)
        server.Files.Fs.deleteFile sourcePath
        let! gone = resolve server tuple
        Assert.Equal("not_available", text "status" gone)
        Assert.Equal("source_or_publication_unavailable", text "error" gone)
        Assert.DoesNotContain("/archive", gone.GetRawText())
        do! server.Files.Fs.writeAllBytes sourcePath sourceBytes
        let! restored = resolve server tuple
        Assert.Equal("resolved", text "status" restored)
        Assert.Equal(metadataOf t1, metadataOf restored)
    })

[<Fact; Trait("Category", "Integration")>]
let ``EvidenceResolution_Resolve_IdenticalContentRepublication_SupersedesOnGenerationAlone`` () =
    withServer None (fun server -> task {
        let! id = seedComprehension server sourcePath (payslip 5200)
        let! old = reference server id
        do! executeSql server "INSERT INTO document_generations(document_id,generation) VALUES (@id,1)"
                [ "@id", Database.boxVal id ]
        do! persistCanonical server id 1L (payslip 5200)
        let! fresh = reference server id
        Assert.Equal(1L, fresh.publication_generation)
        Assert.Equal(old.publication_sha256, fresh.publication_sha256)
        Assert.Equal(old.source_sha256, fresh.source_sha256)
        let! stale = resolve server old
        Assert.Equal("mismatch", text "status" stale)
        Assert.Equal<string list>([ "publication_generation" ], [ for item in stale.GetProperty("mismatched").EnumerateArray() -> item.GetString() |> Option.ofObj |> Option.defaultValue "" ])
        Assert.Equal(1L, stale.GetProperty("current") |> integer "publicationGeneration")
        let! current = resolve server fresh
        Assert.Equal("resolved", text "status" current)
    })

[<Fact; Trait("Category", "Integration")>]
let ``EvidenceResolution_Resolve_WithdrawalThenReplacement_OldTupleNeverResolvesAgainAndFeedStaysSilent`` () =
    withServer None (fun server -> task {
        let! id = seedComprehension server sourcePath (payslip 5200)
        do! announce server id
        let! old = reference server id
        let! before = readyFeed server
        let! cursor = task {
            let! reply = mcpCall server "hermes_list_ready_documents" (box {| since_sequence = 0L; limit = 10 |})
            return (payload reply).EnumerateArray() |> Seq.map (integer "sequence") |> Seq.max
        }
        Assert.Equal(1, before.Length)
        do! applyReflow server id "reembed"
        let! carried = resolve server old
        Assert.Equal("resolved", text "status" carried)
        let! carriedFeed = readyFeed server
        Assert.Equal<string list>(before, carriedFeed)
        do! applyReflow server id "recomprehend"
        let! withdrawn = resolve server old
        Assert.Equal("not_available", text "status" withdrawn)
        Assert.Equal("comprehension_outputs_not_current", text "error" withdrawn)
        let! hidden = readyFeed server
        Assert.Empty(hidden)
        let! generation = server.Db.execScalar "SELECT generation FROM document_generations WHERE document_id=@id" [ "@id", Database.boxVal id ]
        let republished = unbox<int64> generation
        do! persistCanonical server id republished (payslip 5225)
        do! executeSql server
                """INSERT INTO comprehension(document_id,document_type,category,confidence)
                   VALUES (@id,'payslip','payslips',0.99);
                   DELETE FROM stage_completions WHERE document_id=@id AND stage_name IN ('triage','deep-comprehend');
                   INSERT INTO stage_completions(document_id,stage_name) VALUES (@id,'triage'),(@id,'deep-comprehend');"""
                [ "@id", Database.boxVal id ]
        let! stale = resolve server old
        Assert.Equal("mismatch", text "status" stale)
        let! fresh = reference server id
        Assert.Equal(republished, fresh.publication_generation)
        Assert.True(fresh.publication_generation > old.publication_generation)
        let! current = resolve server fresh
        Assert.Equal("resolved", text "status" current)
        let! later = mcpCall server "hermes_list_ready_documents" (box {| since_sequence = cursor; limit = 10 |})
        let rows = (payload later).EnumerateArray() |> Seq.toList
        Assert.Equal(republished, integer "publication_generation" (List.exactlyOne rows))
        let! stillStale = resolve server old
        Assert.Equal("mismatch", text "status" stillStale)
    })
