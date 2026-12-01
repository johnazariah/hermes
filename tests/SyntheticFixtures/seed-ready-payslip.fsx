#r "SQLitePCLRaw.core.dll"
#r "SQLitePCLRaw.provider.e_sqlite3.dll"
#r "SQLitePCLRaw.batteries_v2.dll"
#r "Microsoft.Data.Sqlite.dll"
#r "YamlDotNet.dll"
#r "Hermes.Core.dll"

open System
open System.IO
open System.Threading.Tasks
open Hermes.Core

let require value message = if not value then invalidOp message
let result (work: Task<'a>) = work.GetAwaiter().GetResult()
let root = Directory.GetCurrentDirectory()
let name = "synthetic-fy2026-payslip.txt"
let archive = Path.Combine(root, "archive")
let configDir = Path.Combine(root, "config")
let source = Path.Combine(archive, "local", name)
let marker = Path.Combine(root, ".hermes-joint-fixture")
let canonical = Path.Combine(root, "canonical.json")
let config = Path.Combine(configDir, "config.yaml")

require (Path.GetRelativePath(Path.GetTempPath(), root) = "." && Path.GetFileName(root).StartsWith("hermes-joint-payslip-"))
        "Not the owned joint fixture temp directory"
for path in [root; marker; archive; Path.Combine(archive, "local"); source; canonical; configDir; config] do
    require (not ((File.GetAttributes path).HasFlag FileAttributes.ReparsePoint)) "Refusing linked fixture input"
require (File.ReadAllText marker = "Hermes synthetic MCP payslip v1") "Missing fixture ownership"
require (Directory.GetFileSystemEntries archive = [| Path.GetDirectoryName(source) |]) "Archive is not fresh"
require (Directory.GetFileSystemEntries (Path.GetDirectoryName source) = [| source |]) "Unexpected fixture source"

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

let seedRows (tx: Algebra.TransactionScope) = task {
    let! key = tx.execScalar
                    """INSERT INTO documents(original_name,category,source_type,source_path,saved_path,sha256,extracted_at)
                       VALUES (@name,'payslips','watched_folder',@source,@saved,@sha,datetime('now')) RETURNING id"""
                    [ "@name", box name; "@source", box source; "@saved", box (Path.GetRelativePath(archive, source))
                      "@sha", box (File.ReadAllBytes source |> SourceFiles.hash) ]
    let id = unbox<int64> key
    let! token = Generation.currentIn tx id
    let! _ = tx.execNonQuery snapshot ["@id", box id; "@generation", box token.Value; "@raw", box (File.ReadAllText canonical)]
    return Ok ()
}

let seed () =
    let dbPath = Path.Combine(archive, "db.sqlite")
    require (not (dbPath.Contains(';'))) "Unsupported fixture temp path"
    File.Copy(source, source + ".extracted.md", overwrite = false)
    File.Open(dbPath, FileMode.CreateNew, FileAccess.Write, FileShare.None).Dispose()
    let db = Database.fromPath dbPath
    try
        let deps: Stages.Deps =
            { Fs = fs; Db = db; Logger = Logging.silent; Clock = Interpreters.systemClock
              Extractor = Interpreters.nullTextExtractor; Embedder = None; ChatProvider = None; TriageProvider = None
              ContentRules = []; ComprehensionPrompt = None; TriagePrompt = None; Preferences = ""; ArchiveDir = archive }
        db.initSchema() |> result |> Result.defaultWith invalidOp
        PipelineV5.initSchema db (StagesV5.standardStages deps) |> result
        db.inTransaction seedRows |> result |> Result.defaultWith invalidOp
    finally db.dispose()

seed ()
