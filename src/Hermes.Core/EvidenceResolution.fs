namespace Hermes.Core

open System
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.RegularExpressions
open System.Threading.Tasks

/// Read-only resolution of an evidence reference (archive id, document id,
/// publication generation, source digest, publication digest) to document
/// metadata. Only the CURRENT verified publication resolves; a superseded
/// reference is reported as a mismatch next to the current tuple. No file path is
/// ever part of a reference or of any output of this module.
[<RequireQualifiedAccess>]
module internal EvidenceResolution =

    type Reference =
        { ArchiveId: string
          DocumentId: int64
          PublicationGeneration: int64
          SourceSha256: string
          PublicationSha256: string }

    let private digestPattern = Regex("^[0-9A-Fa-f]{64}$", RegexOptions.Compiled)
    let private codePattern = Regex("^[a-z_]+$", RegexOptions.Compiled)
    let private unavailable = "source_or_publication_unavailable"

    // ─── Request ────────────────────────────────────────────────────

    let private requiredText (arguments: JsonNode) key =
        McpTools.Args.text arguments key
        |> Result.bind (function
            | Some value when not (String.IsNullOrWhiteSpace value) -> Ok value
            | _ -> Error $"{key} is required")

    let private integerAtLeast (lower: int64) (arguments: JsonNode) key =
        McpTools.Args.requiredInteger arguments key
        |> Result.bind (fun value ->
            if value >= lower then Ok value else Error $"{key} must be at least {lower}")

    let private digest (arguments: JsonNode) key =
        requiredText arguments key
        |> Result.bind (fun value ->
            if digestPattern.IsMatch value then Ok(value.ToLowerInvariant())
            else Error $"{key} must be 64 hexadecimal characters")

    let private andThen next partial =
        partial |> Result.bind (fun build -> next |> Result.map build)

    let private build archiveId documentId generation source publication =
        { ArchiveId = archiveId
          DocumentId = documentId
          PublicationGeneration = generation
          SourceSha256 = source
          PublicationSha256 = publication }

    /// All five members are required; the first invalid one is reported.
    let parse (arguments: JsonNode) : Result<Reference, string> =
        Ok build
        |> andThen (requiredText arguments "archive_id")
        |> andThen (integerAtLeast 1L arguments "document_id")
        |> andThen (integerAtLeast 0L arguments "publication_generation")
        |> andThen (digest arguments "source_sha256")
        |> andThen (digest arguments "publication_sha256")

    // ─── Comparison ─────────────────────────────────────────────────

    let current archiveId (snapshot: ComprehensionContract.Snapshot) : Reference =
        { ArchiveId = archiveId
          DocumentId = snapshot.Source.DocumentId
          PublicationGeneration = snapshot.PublicationGeneration
          SourceSha256 = snapshot.Source.Sha256.ToLowerInvariant()
          PublicationSha256 = snapshot.PublicationSha256.ToLowerInvariant() }

    /// Argument names of the requested members that differ from the current publication.
    let mismatches (requested: Reference) (actual: Reference) : string list =
        [ "publication_generation", requested.PublicationGeneration = actual.PublicationGeneration
          "source_sha256", requested.SourceSha256 = actual.SourceSha256
          "publication_sha256", requested.PublicationSha256 = actual.PublicationSha256 ]
        |> List.filter (snd >> not)
        |> List.map fst

    // ─── Rendering ──────────────────────────────────────────────────

    let private addReference (target: JsonObject) (reference: Reference) : JsonObject =
        target["archiveId"] <- JsonValue.Create(reference.ArchiveId)
        target["documentId"] <- JsonValue.Create(reference.DocumentId)
        target["publicationGeneration"] <- JsonValue.Create(reference.PublicationGeneration)
        target["sourceSha256"] <- JsonValue.Create(reference.SourceSha256)
        target["publicationSha256"] <- JsonValue.Create(reference.PublicationSha256)
        target

    let private failure status message : JsonObject =
        let node = JsonObject()
        node["status"] <- JsonValue.Create(status: string)
        node["error"] <- JsonValue.Create(message: string)
        node

    let private fileName (stored: string) =
        stored.Split([| '/'; '\\' |], StringSplitOptions.RemoveEmptyEntries) |> Array.tryLast

    let private documentNode (name: string option) (source: ComprehensionContract.SourceIdentity) =
        JsonSerializer.SerializeToNode(
            {| originalName = name |> Option.toObj
               sourceType = source.SourceType
               account = source.Account |> Option.toObj
               providerId = source.ProviderId |> Option.toObj
               threadId = source.ThreadId |> Option.toObj |})

    let private resolvedNode name (snapshot: ComprehensionContract.Snapshot) actual : JsonNode =
        let node = JsonObject()
        node["status"] <- JsonValue.Create("resolved")
        let node = addReference node actual
        node["document"] <- documentNode name snapshot.Source
        node["effectiveMetadata"] <- ComprehensionContract.effectiveNode snapshot.Effective
        node

    let private mismatchedArray (fields: string list) =
        let array = JsonArray()
        fields |> List.iter (fun field -> array.Add(field))
        array

    let private mismatchNode (fields: string list) actual : JsonNode =
        let node = failure "mismatch" "reference does not match the current publication"
        node["mismatched"] <- mismatchedArray fields
        node["current"] <- addReference (JsonObject()) actual
        node

    let private archiveMismatchNode archiveId : JsonNode =
        let node = failure "archive_mismatch" "archive_id does not identify this archive"
        node["archiveId"] <- JsonValue.Create(archiveId: string)
        node

    /// Failure text may embed archive paths; only machine codes are passed through.
    let private failureNode (error: ComprehensionContract.Failure) : JsonNode =
        match error with
        | ComprehensionContract.NotAvailable message when not (codePattern.IsMatch message) ->
            ComprehensionContract.failureNode (ComprehensionContract.NotAvailable unavailable)
        | other -> ComprehensionContract.failureNode other

    let identityNode (identity: string option) : JsonNode =
        match identity with
        | Some archiveId ->
            let node = JsonObject()
            node["status"] <- JsonValue.Create("available")
            node["archiveId"] <- JsonValue.Create(archiveId)
            node
        | None -> ComprehensionContract.failureNode (ComprehensionContract.NotAvailable "archive_identity_missing")

    // ─── Resolution ─────────────────────────────────────────────────

    let private originalName (db: Algebra.Database) documentId : Task<string option> =
        task {
            let! rows = db.execReader "SELECT original_name FROM documents WHERE id = @id" [ "@id", Database.boxVal documentId ]
            return
                rows
                |> List.tryHead
                |> Option.bind (fun row -> (Prelude.RowReader row).OptString "original_name")
                |> Option.bind fileName
        }

    let private outcome (requested: Reference) archiveId name (snapshot: ComprehensionContract.Snapshot) : JsonNode =
        let actual = current archiveId snapshot
        match mismatches requested actual with
        | [] -> resolvedNode name snapshot actual
        | fields -> mismatchNode fields actual

    let private resolveIn db fs archiveDir (requested: Reference) archiveId =
        task {
            let! read = PersistedComprehension.read db fs archiveDir requested.DocumentId
            match read with
            | Error error -> return failureNode error
            | Ok snapshot ->
                let! name = originalName db requested.DocumentId
                return outcome requested archiveId name snapshot
        }

    let resolve db fs archiveDir (requested: Reference) : Task<JsonNode> =
        task {
            let! identity = ArchiveIdentity.read db
            match identity with
            | None -> return identityNode None
            | Some archiveId when not (String.Equals(archiveId, requested.ArchiveId, StringComparison.OrdinalIgnoreCase)) ->
                return archiveMismatchNode archiveId
            | Some archiveId -> return! resolveIn db fs archiveDir requested archiveId
        }
