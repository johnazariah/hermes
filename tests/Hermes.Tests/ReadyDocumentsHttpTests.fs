module Hermes.Tests.ReadyDocumentsHttpTests

open System
open System.IO
open System.Text
open System.Text.Json
open System.Threading
open Xunit
open Xunit.Abstractions
open Hermes.Core
open Hermes.Service
open Hermes.Tests.HttpRegressionFixture
open Hermes.Tests.RetrievalHttpFixtures

let private ready server since limit =
    task {
        let! reply = mcpCall server "hermes_list_ready_documents" (box {| since_sequence = since; limit = limit |})
        return (payload reply).EnumerateArray() |> Seq.toList
    }

let private integer key (row: JsonElement) = row.GetProperty(key: string).GetInt64()
let private logger = TestHelpers.silentLogger
let private clock = TestHelpers.defaultClock
let private archive = "/archive"
let private watch = "/synthetic-inbox"

let private collect server name content =
    let files = server.Files
    files.Fs.createDirectory watch
    files.Put (Path.Combine(watch, name)) content
    let context: ProducerCycle.Context =
        { Db = server.Db; Fs = files.Fs; Logger = logger; Clock = clock
          Config = { TestHelpers.testConfig archive with Accounts = []; WatchFolders = [{ Path = watch; Patterns = ["*.txt"] }] }
          CreateEmailProvider = fun _ -> failwith "No provider is allowed in this fixture" }
    ProducerCycle.run context CancellationToken.None

let private syntheticResponse =
    """{"document_type":"payslip","confidence":0.95,"summary":"Synthetic payslip","tags":[],"fields":{"gross_pay":125.0,"withheld_tax":25.0,"currency":"SYN"}}"""

let private stages server =
    let simulated = Some(TestHelpers.fakeChatProvider syntheticResponse)
    let deps: Stages.Deps =
        { Fs = server.Files.Fs; Db = server.Db; Logger = logger; Clock = clock
          Extractor = Interpreters.nullTextExtractor; Embedder = None
          TriageProvider = simulated; ChatProvider = simulated; Preferences = ""
          ComprehensionPrompt = None; TriagePrompt = None; ContentRules = []; ArchiveDir = archive }
    let dag = StagesV5.standardStages deps |> PipelineV5.buildDag |> Result.defaultWith failwith
    deps, dag

let private runStage server (dag: PipelineV5.Dag) name =
    task {
        let! count = PipelineV5.processStageForDag dag dag.Stages[name] server.Db logger
                         (PipelineV5.createGpuScheduler logger) 1 (TimeSpan.FromSeconds 5.) CancellationToken.None
        Assert.Equal(1, count)
    }

let private assertEvidence server (candidate: JsonElement) (text: string) (output: ITestOutputHelper) =
    task {
        let documentId = integer "document_id" candidate
        let! reply = mcpCall server "hermes_get_comprehension" (box {| document_id = documentId |})
        let data = payload reply
        let source = data.GetProperty("source")
        Assert.Equal("available", data.GetProperty("status").GetString())
        Assert.Equal(documentId, integer "documentId" source)
        Assert.Equal(integer "publication_generation" candidate, integer "publicationGeneration" data)
        Assert.Equal("watched_folder", source.GetProperty("sourceType").GetString())
        Assert.Equal(SourceFiles.hash (Encoding.UTF8.GetBytes text), source.GetProperty("sha256").GetString())
        Assert.Equal(125M, data.GetProperty("comprehension").GetProperty("fields").GetProperty("gross_pay").GetDecimal())
        let! raw = mcpCall server "hermes_get_document_content" (box {| document_id = documentId; format = "raw" |})
        Assert.Equal(text, (payload raw).GetProperty("content").GetString())
        output.WriteLine("ready: " + candidate.GetRawText())
        output.WriteLine("evidence: " + data.GetRawText())
    }

let private lateJourney output =
    withServer None (fun server -> task {
        let older = "Synthetic pay A: gross 125.00, withheld 25.00 SYN"
        let newer = "Synthetic pay B: gross 125.00, withheld 25.00 SYN"
        do! collect server "older.txt" older
        do! collect server "newer.txt" newer
        let! inserted = DocumentFeed.listDocuments server.Db 0L None 10
        let first = inserted.Head.Id
        let second = inserted |> List.last |> _.Id
        Assert.Equal(2, inserted.Length)
        let deps, dag = stages server
        // Release only the newer extraction; the real DAG cannot triage the older source yet.
        let! extracted = StagesV5.extract deps server.Db logger second
        Assert.Equal(PipelineV5.Completed, extracted)
        do! PipelineV5.markCompleted server.Db second "extract"
        do! runStage server dag "triage"
        let! before = ready server 0L 1
        Assert.Empty(before)
        do! runStage server dag "deep-comprehend"
        let! firstPage = ready server 0L 1
        let b = List.exactlyOne firstPage
        Assert.Equal(second, integer "document_id" b)
        do! assertEvidence server b newer output
        let! legacy = DocumentFeed.listDocuments server.Db 0L (Some "payslips") 1
        Assert.Equal(second, (List.exactlyOne legacy).Id)
        do! runStage server dag "extract"
        do! runStage server dag "triage"
        do! runStage server dag "deep-comprehend"
        let! missed = DocumentFeed.listDocuments server.Db second (Some "payslips") 1
        Assert.Empty(missed)
        let! secondPage = ready server (integer "sequence" b) 1
        let a = List.exactlyOne secondPage
        Assert.Equal(first, integer "document_id" a)
        Assert.True(integer "sequence" a > integer "sequence" b)
        do! assertEvidence server a older output
        let! replay = ready server 0L 100
        Assert.Equal<int64 list>([second; first], replay |> List.map (integer "document_id"))
        let! endOfPage = ready server (integer "sequence" a) 1
        Assert.Empty(endOfPage)
    })

type Handoff(output: ITestOutputHelper) =
    [<Fact; Trait("Category", "Integration")>]
    member _.``Late payslip survives an advanced cursor from folder intake through V5 and MCP`` () =
        lateJourney output

[<Fact; Trait("Category", "Integration")>]
let ``Rolled back completion never escapes and replacement gets a larger sequence`` () =
    withServer None (fun server -> task {
        let! id = seedComprehension server "/archive/ready-replay/sample.txt" syntheticResponse
        let parameters = ["@id", Database.boxVal id]
        do! executeSql server "DELETE FROM stage_completions WHERE document_id=@id AND stage_name='deep-comprehend'" parameters
        let! rejected = server.Db.inTransaction (fun tx -> task {
            let! _ = tx.execNonQuery "INSERT INTO stage_completions(document_id,stage_name) VALUES(@id,'deep-comprehend')" parameters
            return Error "synthetic rollback"
        })
        Assert.Equal(Error "synthetic rollback", rejected)
        let! events = server.Db.execScalar "SELECT count(*) FROM comprehension_ready" []
        Assert.Equal(0L, unbox<int64> events)
        do! PipelineV5.markCompleted server.Db id "deep-comprehend"
        let! initial = ready server 0L 1
        let entry = List.exactlyOne initial
        do! applyReflow server id "reembed"
        let! carried = ready server 0L 10
        Assert.Equal(entry.GetRawText(), (List.exactlyOne carried).GetRawText())
        do! applyReflow server id "recomprehend"
        let! hidden = ready server 0L 10
        Assert.Empty(hidden)
        let! unavailable = mcpCall server "hermes_get_comprehension" (box {| document_id = id |})
        Assert.Equal("not_available", (payload unavailable).GetProperty("status").GetString())
        let! path = readDocument server id
        server.Files.Put ((Prelude.RowReader path).String "saved_path" "" + ".extracted.md") "synthetic replay text"
        let _, dag = stages server
        do! runStage server dag "triage"
        do! runStage server dag "deep-comprehend"
        let! replacement = ready server (integer "sequence" entry) 10
        let fresh = List.exactlyOne replacement
        Assert.Equal(id, integer "document_id" fresh)
        let! evidence = mcpCall server "hermes_get_comprehension" (box {| document_id = id |})
        let origin = integer "publicationGeneration" (payload evidence)
        Assert.True(origin > integer "publication_generation" entry)
        Assert.Equal(origin, integer "publication_generation" fresh)
    })

let private legacyArchive server = task {
    do! executeSql server "DROP TRIGGER comprehension_ready_after_deep; DROP TABLE comprehension_ready" []
    let! id = seedComprehension server "/archive/upgrade/payslip.txt" syntheticResponse
    do! applyReflow server id "reembed"
    let! skipped = seedSource server "/archive/upgrade/gated.txt" "synthetic letter"
    do! seedCompletions server skipped
    let! pending = seedComprehension server "/archive/upgrade/pending.txt" syntheticResponse
    do! executeSql server "DELETE FROM stage_completions WHERE document_id=@id AND stage_name='deep-comprehend'"
            ["@id", Database.boxVal pending]
}

let private checkUpgrade server = task {
    let! response = rawCall server "hermes_list_ready_documents" "{}"
    let item = (payload response).EnumerateArray() |> Seq.exactlyOne
    Assert.Equal(1L, integer "document_id" item)
    Assert.Equal(0L, integer "publication_generation" item)
    Assert.Equal(1L, integer "sequence" item)
    let! cursor = server.Db.execScalar "SELECT seq FROM sqlite_sequence WHERE name='comprehension_ready'" []
    Assert.Equal(1L, unbox<int64> cursor)
    let! next = ready server 1L 1
    Assert.Empty(next)
}

[<Fact; Trait("Category", "Integration")>]
let ``Upgrade backfills carried origins only and reopening preserves the cursor`` () =
    CanonicalUiTestSupport.withDirectory (fun root ->
        let reopen = withServerUsing (fileDatabase (Path.Combine(root, "fixture.sqlite"))) None McpAccess.readOnly [] None
        task {
            do! reopen legacyArchive
            do! reopen checkUpgrade
            do! reopen checkUpgrade
        })

[<Fact; Trait("Category", "Integration")>]
let ``Metadata refresh keeps canonical fields digest and ready sequence`` () =
    withServer None (fun server -> task {
        let stored = syntheticResponse.Replace(":", ": ")
        let! id = seedComprehension server "/archive/ready-edit/source.txt" stored
        do! executeSql server "DELETE FROM stage_completions WHERE stage_name='deep-comprehend'" []
        do! PipelineV5.markCompleted server.Db id "deep-comprehend"
        let! before = ready server 0L 1
        let fields = [ {| field = "extracted_amount"; value = "500.01" |}; {| field = "category"; value = "review" |} ]
        let! edit = post server $"/api/documents/{id}/correct" (box {| corrections = fields; note = "synthetic operator edit" |})
        Assert.True(edit.GetProperty("corrected").GetBoolean())
        use client = newGuestClient server
        let guest = { server with Client = client }
        let! legacy = mcpCall guest "hermes_list_documents" (box {| since_id = 0 |})
        Assert.Equal("review", (payload legacy).[0].GetProperty("category").GetString())
        let! current = mcpCall guest "hermes_get_comprehension" (box {| document_id = id |})
        let data = payload current
        Assert.Equal(SourceFiles.hash (Encoding.UTF8.GetBytes stored), data.GetProperty("publicationSha256").GetString())
        Assert.Equal(125M, data.GetProperty("comprehension").GetProperty("fields").GetProperty("gross_pay").GetDecimal())
        Assert.Equal(500.01M, data.GetProperty("effectiveMetadata").GetProperty("amount").GetDecimal())
        Assert.Equal("review", data.GetProperty("effectiveMetadata").GetProperty("category").GetString())
        Assert.Equal(0L, integer "publicationGeneration" data)
        Assert.Equal(0L, integer "generation" data)
        let! after = ready guest 0L 10
        Assert.Equal((List.exactlyOne before).GetRawText(), (List.exactlyOne after).GetRawText())
    })

[<Theory; Trait("Category", "Integration")>]
[<InlineData("""{"since_sequence":null}""")>]
[<InlineData("""{"since_sequence":-1}""")>]
[<InlineData("""{"since_sequence":9223372036854775808}""")>]
[<InlineData("""{"limit":"1"}""")>]
[<InlineData("""{"limit":0}""")>]
[<InlineData("""{"limit":1.5}""")>]
[<InlineData("""{"limit":101}""")>]
let ``Invalid readiness page is a protocol error not a replay or empty success`` arguments =
    withServer None (fun server -> task {
        let! response = rawCall server "hermes_list_ready_documents" arguments
        Assert.Equal(-32602, response.GetProperty("error").GetProperty("code").GetInt32())
    })
