#r "SQLitePCLRaw.core.dll"
#r "SQLitePCLRaw.provider.e_sqlite3.dll"
#r "SQLitePCLRaw.batteries_v2.dll"
#r "Microsoft.Data.Sqlite.dll"
#r "YamlDotNet.dll"
#r "Hermes.Core.dll"

// Offline helper of serve-ready-payslip.mjs. `seed` publishes the planned payslips;
// `republish` publishes the planned correction as a new generation of an existing document.
// All inputs come from plan.json inside the owned temp directory; nothing is read from a real archive.
open System
open System.IO
open System.Text.Json
open System.Threading.Tasks
open Hermes.Core

let require value message = if not value then invalidOp message
let result (work: Task<'a>) = work.GetAwaiter().GetResult()
let action =
    match fsi.CommandLineArgs |> Array.skip 1 |> Array.toList with
    | [ ("seed" | "republish") as chosen ] -> chosen
    | _ -> invalidOp "Use the action seed or republish"
let root = Directory.GetCurrentDirectory()
let archive = Path.Combine(root, "archive")
let sources = Path.Combine(archive, "local")
let configDir = Path.Combine(root, "config")
let marker = Path.Combine(root, ".hermes-joint-fixture")
let planPath = Path.Combine(root, "plan.json")
let config = Path.Combine(configDir, "config.yaml")
let dbPath = Path.Combine(archive, "db.sqlite")

require (Path.GetRelativePath(Path.GetTempPath(), root) = "." && Path.GetFileName(root).StartsWith("hermes-joint-payslip-"))
        "Not the owned joint fixture temp directory"
for path in [root; marker; archive; sources; planPath; configDir; config] do
    require (not ((File.GetAttributes path).HasFlag FileAttributes.ReparsePoint)) "Refusing linked fixture input"
require (File.ReadAllText marker = "Hermes synthetic MCP payslip v2") "Missing fixture ownership"

let plan = JsonDocument.Parse(File.ReadAllText planPath).RootElement
let text (element: JsonElement) key = element.GetProperty(key: string).GetString() |> Option.ofObj |> Option.defaultValue ""
let documents = [ for item in plan.GetProperty("documents").EnumerateArray() -> text item "name", text item "canonical" ]
let republication = plan.GetProperty("republication")
let sourcePath name = Path.Combine(sources, name)

let fs = Interpreters.realFileSystem
let env : Algebra.Environment =
    { homeDirectory = fun () -> root
      documentsDirectory = fun () -> root
      configDirectory = fun () -> configDir }
let settings = Config.loadForOperator fs env config |> result |> Result.defaultWith invalidOp
require (settings.ArchiveDir = archive && settings.Accounts.IsEmpty && settings.WatchFolders.IsEmpty
         && not settings.Ollama.Enabled && settings.Ollama.BaseUrl = "http://127.0.0.1:0") "Unsafe fixture configuration"

let snapshot = """
    INSERT INTO extraction(document_id,method) VALUES (@id,'synthetic-fixture');
    INSERT INTO triage(document_id,document_type,category,confidence) VALUES (@id,'payslip','payslips',1);
    INSERT INTO comprehension(document_id,document_type,category,confidence) VALUES (@id,'payslip','payslips',1);
    INSERT INTO stage_publications(document_id,stage_name,generation,response_json)
        VALUES (@id,'deep-comprehend',@generation,@raw);
    INSERT INTO stage_completions(document_id,stage_name) VALUES (@id,'extract'),(@id,'triage'),(@id,'deep-comprehend');
    -- Suppress embed scheduling in this synthetic snapshot; no vector is claimed.
    INSERT INTO stage_completions(document_id,stage_name) VALUES (@id,'embed');"""

let seedOne (tx: Algebra.TransactionScope) (name, canonical) = task {
    let source = sourcePath name
    let! key = tx.execScalar
                    """INSERT INTO documents(original_name,category,source_type,source_path,saved_path,sha256,extracted_at)
                       VALUES (@name,'payslips','watched_folder',@source,@saved,@sha,datetime('now')) RETURNING id"""
                    [ "@name", box name; "@source", box source; "@saved", box (Path.GetRelativePath(archive, source))
                      "@sha", box (File.ReadAllBytes source |> SourceFiles.hash) ]
    let id = unbox<int64> key
    let! token = Generation.currentIn tx id
    let! _ = tx.execNonQuery snapshot ["@id", box id; "@generation", box token.Value; "@raw", box canonical]
    return ()
}

let seedRows (tx: Algebra.TransactionScope) = task {
    for document in documents do
        do! seedOne tx document
    return Ok ()
}

let withDatabase (work: Algebra.Database -> unit) =
    let db = Database.fromPath dbPath
    try work db finally db.dispose ()

let seed () =
    require (Directory.GetFileSystemEntries archive = [| sources |]) "Archive is not fresh"
    require ((Directory.GetFileSystemEntries sources |> Array.sort) = (documents |> List.map (fst >> sourcePath) |> List.toArray |> Array.sort))
            "Unexpected fixture sources"
    for name, _ in documents do
        File.Copy(sourcePath name, sourcePath name + ".extracted.md", overwrite = false)
    File.Open(dbPath, FileMode.CreateNew, FileAccess.Write, FileShare.None).Dispose()
    withDatabase (fun db ->
        let deps: Stages.Deps =
            { Fs = fs; Db = db; Logger = Logging.silent; Clock = Interpreters.systemClock
              Extractor = Interpreters.nullTextExtractor; Embedder = None; ChatProvider = None; TriageProvider = None
              ContentRules = []; ComprehensionPrompt = None; TriagePrompt = None; Preferences = ""; ArchiveDir = archive }
        db.initSchema() |> result |> Result.defaultWith invalidOp
        PipelineV5.initSchema db (StagesV5.standardStages deps) |> result
        db.inTransaction seedRows |> result |> Result.defaultWith invalidOp)

// One transaction: a live Service never observes the document without its current publication.
let republishSql = """
    INSERT INTO comprehension(document_id,document_type,category,confidence) VALUES (@id,'payslip','payslips',1);
    INSERT INTO stage_publications(document_id,stage_name,generation,response_json)
        VALUES (@id,'deep-comprehend',@generation,@raw);
    INSERT INTO stage_completions(document_id,stage_name) VALUES (@id,'deep-comprehend');
    UPDATE documents SET category='payslips' WHERE id=@id;"""

let republishRows (tx: Algebra.TransactionScope) = task {
    let! key = tx.execScalar "SELECT id FROM documents WHERE original_name=@name" ["@name", box (text republication "name")]
    let id = unbox<int64> key
    let! token = Generation.bump tx id
    do! StageState.invalidate tx id "deep-comprehend" "comprehension"
    let! _ = tx.execNonQuery republishSql ["@id", box id; "@generation", box token.Value; "@raw", box (text republication "canonical")]
    do! StageState.updateDocumentProjection tx id
    return Ok ()
}

let republish () =
    require (File.Exists dbPath) "Fixture database is missing"
    withDatabase (fun db ->
        db.inTransaction republishRows |> result |> Result.defaultWith invalidOp
        let published =
            db.execScalar """SELECT d.id || ':' || MAX(p.generation) FROM documents d
                             JOIN stage_publications p ON p.document_id=d.id AND p.stage_name='deep-comprehend'
                             WHERE d.original_name=@name""" ["@name", box (text republication "name")]
            |> result |> string
        let parts = published.Split ':'
        printfn "%s" (JsonSerializer.Serialize({| republished = {| documentId = int64 parts[0]; publicationGeneration = int64 parts[1] |} |})))

match action with
| "seed" -> seed ()
| _ -> republish ()
