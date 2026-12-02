namespace Hermes.Core

open System
open System.Threading.Tasks

/// Stable archive-level identity for consumers that scope cursors and evidence
/// references by archive. The id is generated once, stored in db.sqlite and never
/// regenerated, so it survives restarts and a restore of the same database file.
/// It is not derived from any path. Copying db.sqlite into a second live archive
/// duplicates the id; that is an operator concern, not something Hermes detects.
[<RequireQualifiedAccess>]
module internal ArchiveIdentity =

    let private schema =
        """CREATE TABLE IF NOT EXISTS archive_identity (
               id INTEGER PRIMARY KEY CHECK (id = 1),
               archive_id TEXT NOT NULL,
               created_at TEXT NOT NULL DEFAULT (datetime('now'))
           )"""

    let private insertIfAbsent =
        "INSERT OR IGNORE INTO archive_identity(id, archive_id) VALUES (1, @archive)"

    let private candidate () =
        [ "@archive", Database.boxVal (Guid.NewGuid().ToString("D")) ]

    /// Idempotent: an existing identity always wins over the freshly generated candidate.
    let initSchema (db: Algebra.Database) : Task<unit> =
        db.transaction.Run(fun tx -> task {
            let! _ = tx.execNonQuery schema []
            let! _ = tx.execNonQuery insertIfAbsent (candidate ())
            return ()
        })

    let private identityOf (rows: Map<string, obj> list) =
        rows |> List.tryHead |> Option.map (fun row -> Map.find "archive_id" row |> string)

    /// Never writes; None when the archive has not been initialised with an identity.
    let read (db: Algebra.Database) : Task<string option> =
        task {
            let! installed = db.tableExists "archive_identity"
            if installed then
                let! rows = db.execReader "SELECT archive_id FROM archive_identity WHERE id = 1" []
                return identityOf rows
            else
                return None
        }
