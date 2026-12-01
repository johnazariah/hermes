namespace Hermes.Core

[<RequireQualifiedAccess>]
module internal ReadyDocuments =

    type Publication =
        { Sequence: int64
          DocumentId: int64
          PublicationGeneration: int64 }

    let private current =
        $"""SELECT d.id, p.generation FROM documents d
            LEFT JOIN document_generations g ON g.document_id = d.id
            {ComprehensionProvenance.joins "COALESCE(g.generation, 0)"}
            WHERE p.generation IS NOT NULL AND {ComprehensionProvenance.currentOutputs}"""

    let private insertMissing =
        $"""INSERT INTO comprehension_ready(document_id, publication_generation)
            {current}
            AND NOT EXISTS (SELECT 1 FROM comprehension_ready seen
                            WHERE seen.document_id = d.id AND seen.publication_generation = p.generation)"""

    let private schema =
        $"""CREATE TABLE IF NOT EXISTS comprehension_ready (
                sequence INTEGER PRIMARY KEY AUTOINCREMENT,
                document_id INTEGER NOT NULL REFERENCES documents(id) ON DELETE CASCADE,
                publication_generation INTEGER NOT NULL,
                UNIQUE(document_id, publication_generation)
            );
            CREATE TRIGGER IF NOT EXISTS comprehension_ready_after_deep
            AFTER INSERT ON stage_completions WHEN NEW.stage_name = 'deep-comprehend'
            BEGIN
                {insertMissing} AND d.id = NEW.document_id;
            END;"""

    let initSchema (db: Algebra.Database) =
        db.transaction.Run(fun tx -> task {
            let! installed = tx.tableExists "comprehension_ready"
            let! _ = tx.execNonQuery schema []
            if not installed then
                // Pre-upgrade publications lack historical sequence numbers.
                let! _ = tx.execNonQuery (insertMissing + " ORDER BY d.id") []
                ()
        })

    let private pageSql =
        $"""SELECT r.sequence, r.document_id, r.publication_generation FROM comprehension_ready r
            WHERE r.sequence > @since AND EXISTS (
                {current} AND d.id = r.document_id AND p.generation = r.publication_generation
            ) ORDER BY r.sequence LIMIT @limit"""

    let private publication (row: Map<string, obj>) =
        let integer name = row |> Map.find name |> unbox<int64>
        { Sequence = integer "sequence"; DocumentId = integer "document_id"
          PublicationGeneration = integer "publication_generation" }

    let read (db: Algebra.Database) (since: int64) (limit: int64) =
        task {
            let! rows = db.execReader pageSql ["@since", Database.boxVal since; "@limit", Database.boxVal limit]
            return rows |> List.map publication
        }
