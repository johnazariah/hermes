# Hermes — Document Feed & Consumer Model

> Design doc for making Hermes a platform that serves a canonical document feed to downstream consumers.  
> Created: 2026-04-01

---

## 1. Problem

Hermes was designed as a self-contained document intelligence service. Now it needs to be a **platform** — Osprey (tax processing) is the first consumer, but insurance trackers, expense managers, and other apps will follow.

The naive approach — tagging documents with consumer-specific state (`"tax-processed"`, `"insurance-reviewed"`) — has fundamental problems:

- Hermes must know about every consumer
- Consumers fight over shared mutable state on documents they don't own
- Adding a new consumer requires Hermes schema changes
- No way to replay or reprocess — once tagged, it's invisible
- Consumer failures corrupt platform state

### Consumer-owned cursors

Hermes exposes document identities in insertion order. Each consumer maintains its own high-water mark. The metadata returned for an identity is a **current projection**, not an immutable event: an old document can acquire a category or a comprehension after its insertion position has been consumed.

```
Hermes (producer)                 Consumers
┌──────────────┐                  ┌─────────────────┐
│ doc #1       │                  │ Osprey           │
│ doc #2       │  ←── poll ───    │ cursor: #12,487  │
│ ...          │                  │ (my state, my DB)│
│ doc #12,487  │                  └─────────────────┘
│ doc #12,488  │                  ┌─────────────────┐
│ doc #12,489  │  ←── poll ───    │ Insurance App    │
│ ...          │                  │ cursor: #11,203  │
└──────────────┘                  └─────────────────┘
```

---

## 2. Design

### 2.1 — Document sequence number

The `documents.id` column (INTEGER PRIMARY KEY AUTOINCREMENT) is a monotonically increasing sequence. IDs are stable but may contain gaps, which does not affect `id > cursor` pagination.

`documents.id` is the position in the **insertion feed only**. The ready feed below has its own sequence.

### 2.2 — Feed semantics

The document feed has **at-least-once** delivery semantics:

- **Producer guarantee**: Every ingested document gets an `id`. IDs never decrease. Documents are never removed.
- **Consumer guarantee**: Consumers poll for documents with `id > cursor`. They may see the same document twice if they crash between processing and saving their cursor. Consumers must be idempotent.
- **Ordering**: By `id` ascending — which is insertion order. This is the order documents were ingested, not the order they were classified or extracted.

### 2.3 — Document states visible to consumers

Insertion and processing are separate. Do not treat every internal signal as a field in `hermes_list_documents`:

| State | Meaning | How consumer knows |
|-------|---------|-------------------|
| **Ingested** | File saved to archive, basic metadata recorded | `ingested_at IS NOT NULL` |
| **Triaged** | Fast type/category/confidence produced | Internal `triage` output; the feed's category is mutable |
| **Extracted** | An extraction was recorded | `extracted_at` is an optional projection; `hermes_get_document_content` checks current extraction before returning Markdown or text |
| **Comprehended** | A canonical, document-attributed deep publication is readable | `hermes_get_comprehension` returns `status: "available"`; a gated stage completion or a shared thread sidecar is insufficient |
| **Embedded** | Embedding work processed | Independent of comprehension; not required for this handoff |

A consumer like Osprey needs **comprehended** financial documents with source evidence. A category-filtered insertion poll is not a readiness subscription.

A consumer that needs full text search might only care about **ingested** documents and does its own extraction.

### 2.4 — Consumer cursor storage

Cursors live in the **consumer's** database/config, not in Hermes. Examples:

**Insertion consumer** (illustrative SQLite schema):
```sql
-- In the consumer's own database; this is not Osprey's readiness cursor
CREATE TABLE hermes_cursor (
    consumer_id  TEXT PRIMARY KEY,
    last_doc_id  INTEGER NOT NULL,
    updated_at   TEXT NOT NULL
);
-- Example row: ('inventory', 12487, '2026-04-01T10:30:00Z')
```

**Any MCP client** (stored however the client wants):
```json
{ "hermes_cursor": 12487 }
```

### 2.5 — Replay and reprocessing

For the insertion feed:

- **New consumer**: Starts at cursor `0`, processes the entire archive from the beginning
- **Reprocess**: Consumer resets its cursor to `0` (or any earlier position)
- **Catch up after downtime**: An unfiltered insertion poll finds subsequent insertions; it does not replay later changes to older rows
- **Schema migration in consumer**: Consumer resets cursor, reprocesses everything with new logic

### 2.6 — Document updates

When a document is re-extracted or re-classified, the existing row is updated (same `id`). Consumers that only poll by `id > cursor` won't see the update.

For example, if document 2 is classified before document 1, a category-filtered poll can return 2. Once the consumer saves `since_id = 2`, a subsequent category change on 1 cannot make it pass `id > 2`. Adding a `ready` filter to the same insertion cursor does not fix that ordering. Keep the legacy feed for insertion discovery.

---

## 3. MCP Feed Tools

**Transport.** The supported Service endpoint is an IPv4 loopback HTTP JSON-RPC endpoint: `POST http://127.0.0.1:21741/mcp`, `Content-Type: application/json`, JSON response. `HERMES_PORT` selects the listening port (1–65535; `21742` is a conventional explicit dev port). There is no supported stdio feed or SSE subscription. `initialize` advertises `2024-11-05`; `tools/list` exposes the accessible tool definitions. A native consumer can omit `Origin`; the Service validates loopback peer, Host and port, and allowlists any supplied Origin. The list tools, `hermes_get_comprehension`, `hermes_get_archive_identity` and `hermes_resolve_evidence` are anonymous `Read` capabilities: do not obtain a UI session, pair an owner, enable mutations or send `HERMES_MCP_TOKEN` for this handoff.

For example:

```json
{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"hermes_list_ready_documents","arguments":{"since_sequence":0,"limit":1}}}
```
```json
{"jsonrpc":"2.0","id":1,"result":{"content":[{"type":"text","text":"[{\"document_id\":2,\"publication_generation\":0,\"sequence\":1}]"}]}}
```

`hermes_list_documents` uses the same envelope with an insertion metadata array as the inner JSON. `hermes_get_comprehension` uses an object. Successful replies omit `isError`. Handle HTTP failures, a top-level JSON-RPC `error` (e.g. `-32602` for invalid readiness or evidence parameters), and `result.isError: true` (inspect the inner status/error) before interpreting a successful payload. `hermes_resolve_evidence` reports `mismatch`, `archive_mismatch`, `missing` and `not_available` as `isError: true` results, not as protocol errors.

### `hermes_list_documents`

The primary feed tool. Returns documents in `id` order.

```json
{
  "name": "hermes_list_documents",
  "description": "List documents from the archive in canonical order. Use since_id for cursor-based pagination. Consumers should store the highest returned id as their cursor.",
  "inputSchema": {
    "type": "object",
    "properties": {
      "since_id": {
        "type": "integer",
        "default": 0,
        "description": "Return documents with id > since_id. Use 0 to start from the beginning."
      },
      "category": {
        "type": "string",
        "description": "Filter by category (e.g. 'invoices', 'payslips'). Optional."
      },
      "limit": {
        "type": "integer",
        "default": 100,
        "description": "Maximum documents to return per page."
      }
    }
  }
}
```

**Returns**: Array of document metadata and extracted field projections ordered by `id ASC`. The consumer saves `max(id)` from the response as its new cursor.

### `hermes_list_ready_documents`

For comprehension consumers, use `{"since_sequence":0,"limit":100}`. Both arguments are optional; the cursor is a nonnegative integer and the page size is 1–100. The response is an array, ordered by **readiness sequence**, not document ID. For example, two successive one-row pages can be:

```json
[{"sequence":1,"document_id":2,"publication_generation":0}]
```
```json
[{"sequence":2,"document_id":1,"publication_generation":0}]
```

The second poll used `since_sequence: 1`: document 1 finished **after** document 2. Treat sequences as opaque archive-local positions; gaps are normal. An empty page does not advance the cursor. An existing `since_id` value is **not** a starting readiness sequence. A new consumer starts at zero.

Only database-current, document-attributed deep publications are candidates. A gated skip, failed attempt, triage-only result or superseded publication is not a ready financial record. Discovery does not parse the canonical JSON or verify source bytes: use the accessor below, which can still report unavailable. A reextract/recomprehend that produces a new publication generates a new position; an embedding-only reflow does not. This is not a change feed for manual corrections, deletions or category edits.

### `hermes_get_comprehension`

Call with `{"document_id":1}`. On success the JSON payload includes `status: "available"`, the canonical variable-shape `comprehension` object, `effectiveMetadata` (including user corrections), and the following evidence:

| Field | Meaning |
|-------|---------|
| `source.documentId`, `source.savedPath`, `source.sha256` | Hermes document ID, archive source location, and verified digest of the original bytes |
| `source.sourceType`, `source.sourcePath`, `source.account`, `source.providerId`, `source.threadId` | Origin metadata; optional values can be null |
| `generation` | Current document generation used to fence the read |
| `publicationGeneration`, `publicationSha256` | Origin generation and lowercase SHA-256 of the UTF-8 bytes of the exact stored `stage_publications.response_json` string. Whitespace matters: do not hash a reserialized object, the whole MCP response, effective metadata, or the source file to reproduce this digest. |

`effectiveMetadata.category`, `.date`, `.amount`, and `.vendor` reflect the current document row. Missing projections may be null; extracted date/vendor strings can also be empty. They do **not** replace keys in `comprehension.fields`: for example, an operator-corrected effective `.amount` does not replace `fields.gross_pay` or `fields.withheld_tax`. A metadata-only correction/reclassification neither increments publication generation nor emits another readiness entry. Refresh by ID to obtain new effective values; they are outside the publication digest. Do not substitute thread-sidecar JSON or a generated summary for source evidence.

**`effectiveMetadata` value semantics.** The object always has exactly the four keys `category`, `date`, `amount`, `vendor` (a key is never absent) and is read from the document row on every call. `EvidenceResolutionHttpTests` pins each rule below.

| Key | JSON type | Rule |
|---|---|---|
| `category` | string | Always a string. |
| `date`, `vendor` | string or `null` | `null` means the row has no value (nothing extracted and nothing corrected). `""` is a real value, an operator-submitted empty string, and is **not** the same as `null`. |
| `amount` | number or `null` | A correction submitted as a numeric string is stored as a number and read back as a JSON number (`"5200"` reads `5200`, `"5200.50"` reads `5200.5`). A non-numeric or empty string is stored as text and reads back `null`. |

The correction API can never write SQL NULL (see the request rules under [Synthetic producer fixture](#synthetic-producer-fixture-s1)). After a correction, `null` for `date`/`vendor` therefore still means "never extracted", and `null` for `amount` means either never extracted or a non-numeric correction. A consumer that needs to tell those apart must keep the snapshot it took before.

### `hermes_get_archive_identity`

Call with `{}`. Returns `{"status":"available","archiveId":"<UUID>"}` (lowercase hyphenated, 36 chars). The id is generated once, when the archive's SQLite schema is first initialised, and stored in a one-row `archive_identity` table. It is **not** derived from any path, host, account or content. Consequences:

- It is stable across Service restarts and across a restore of the same `db.sqlite`; moving the archive directory does not change it.
- A fresh archive always has a new id, so a consumer cursor scoped by it cannot be replayed against a different archive by accident.
- Copying a `db.sqlite` into a **second live archive** duplicates the id. Hermes does not detect or prevent that; a consumer that must distinguish clones needs a separate decision.
- If the row is missing (an archive that has never had the schema initialised) the tool returns `status: "not_available"` with `error: "archive_identity_missing"`. It never invents an id on read.

A consumer reads the archive id **before** polling the ready feed and scopes its cursor and its evidence references by it.

### `hermes_resolve_evidence`

Resolves the five-member evidence reference a consumer holds to document metadata, without any file path acting as identity or being returned.

```json
{"archive_id":"<UUID>","document_id":2,"publication_generation":0,
 "source_sha256":"<64 hex>","publication_sha256":"<64 hex>"}
```

All five arguments are required. `document_id` is ≥ 1, `publication_generation` is ≥ 0, and both digests are exactly 64 hexadecimal characters (case-insensitive; compared lowercase). Malformed values are JSON-RPC `-32602`. Resolution uses the same verified read as `hermes_get_comprehension`: it re-reads the source bytes and the stored publication, so a missing or altered source is `not_available`, never a silent success.

| `status` | `isError` | Meaning |
|----------|-----------|---------|
| `resolved` | no | All five members equal the **current** publication at the instant of the call. Nothing is held afterwards; see [Freshness and race contract](#freshness-and-race-contract). `effectiveMetadata` can differ from what the consumer stored. |
| `mismatch` | yes | The archive and document are known but at least one member differs. `mismatched` lists the differing members from `publication_generation`, `source_sha256`, `publication_sha256`, in that order. `current` carries the current `archiveId`, `documentId`, `publicationGeneration`, `sourceSha256`, `publicationSha256`. |
| `archive_mismatch` | yes | `archive_id` is not this archive. Returns only `archiveId`, the id of the archive that answered. |
| `missing` | yes | No document has that ID (`error: "document_not_found"`). |
| `not_available` | yes | The document exists but has no readable current publication, or the verified read failed (for example, the source is missing or its bytes no longer match). `error` is a short snake_case code, or `source_or_publication_unavailable`; it never contains a path or exception text. |

A `resolved` reply is:

```json
{"status":"resolved","archiveId":"<UUID>","documentId":2,"publicationGeneration":0,
 "sourceSha256":"<64 hex>","publicationSha256":"<64 hex>",
 "document":{"originalName":"synthetic-fy2026-payslip.txt","sourceType":"watched_folder",
             "account":null,"providerId":null,"threadId":null},
 "effectiveMetadata":{"category":"payslips","date":null,"amount":null,"vendor":null}}
```

`document.originalName` is a file name only (no directory). The reply never contains `savedPath`, `sourcePath` or an absolute path; a path is a location, not an identity. Only the **current** publication resolves: a reference to a superseded publication returns `mismatch` plus the current reference, which is the signal to re-read `hermes_get_comprehension`. `effectiveMetadata` is a current projection outside the publication digest, exactly as in `hermes_get_comprehension`.

#### Evidence-resolution options considered

| Option | Shape | Decision |
|--------|-------|----------|
| a | Two read-only tools: `hermes_get_archive_identity` and `hermes_resolve_evidence`. Reuses the verified comprehension read; one new one-row table. | **Implemented**: smallest change that gives a consumer an archive id before it polls and a path-free resolution. |
| b | Add `archiveId` to every `hermes_get_comprehension` reply and make that tool also resolve. | Rejected. A consumer needs the archive id before its first poll to scope its cursor, and overloading the accessor mixes read-by-ID with verify-by-tuple. |
| c | Return a Hermes-computed digest of the metadata snapshot. | Deferred. Needs a canonicalisation contract for `effectiveMetadata`; a consumer can hash what it was given. |
| d | Resolve a **superseded** reference to its historical publication. | Not implemented. Hermes keeps only the current publication; this would need retention of superseded publications and an audit model. Decision for the owner if corrections must be reproducible from the old reference alone. |
| e | A REST route for the same capability. | Not implemented. MCP over loopback is the supported feed transport; a REST wrapper can follow without changing the contract. |

### Identity, digest and generation semantics

| Term | Exact meaning |
|------|---------------|
| Archive id | UUID described above; one per archive. |
| `document_id` | `documents.id`; stable within the archive, never reused. |
| Ready `sequence` | Archive-local, strictly increasing integer from an `AUTOINCREMENT` ledger, unique per `(document_id, publication_generation)`. Gaps are normal. Opaque cursor, not a clock. |
| `publicationGeneration` | Per-document generation at which the **current** canonical publication was produced. The first publication of a document is **generation 0**. A re-comprehension that publishes again has a strictly greater value for that document; consecutive values are not guaranteed. |
| `generation` | The document's current generation. It can exceed `publicationGeneration` after an embedding-only reflow, which keeps the original origin and its sequence. Fence reads with it; identify evidence with `publicationGeneration`. |
| `source.sha256` / `sourceSha256` | Lowercase SHA-256 of the original source bytes, verified against the saved file at read time. It does not change when only the publication changes. |
| `publicationSha256` | Lowercase SHA-256 of the UTF-8 bytes of the exact stored `stage_publications.response_json` string. It changes whenever the stored canonical JSON changes, even by whitespace. |

**Evidence reference (EvidenceRefV1)** is the tuple `(archive_id, document_id, publication_generation, source_sha256, publication_sha256)`. A consumer takes the first three from the ready row and the digests from `hermes_get_comprehension`, then can re-check them at any time with `hermes_resolve_evidence`.

**Republication.** When a document is re-comprehended and a different canonical publication replaces the current one, in a single transaction Hermes: bumps the document generation, withdraws the old outputs, stores the new publication at the new generation, and records a new ready row. Observable effects:

1. The ready feed gains a row with a **later sequence** and the strictly greater `publication_generation`; the old sequence is no longer replayed, because reads only return database-current publications.
2. `hermes_get_comprehension` returns the new `publicationGeneration` and a **different** `publicationSha256`; `source.sha256` is unchanged when the source bytes are unchanged.
3. The old tuple resolves as `mismatch` with `mismatched: ["publication_generation","publication_sha256"]` and `current` equal to the new tuple. The new tuple resolves. Other documents' tuples are unaffected.
4. A consumer that already consumed the old sequence sees the new one after its cursor; one that resets to zero sees only the current row for that document.

Hermes does not say **why** a publication changed and does not mark a correction as a withdrawal of an earlier fact. A document that is withdrawn and never republished stays absent from replay (see the handoff below).

### Freshness and race contract

This section says exactly what a successful `hermes_resolve_evidence` buys a consumer and for how long. It is written for S1 (Osprey's check-time freshness) and does not add a mechanism.

**What `resolved` guarantees.** At one instant inside the call, under the per-document publication fence that `hermes_get_comprehension` uses, all of these held together:

1. `archive_id` was this archive's id.
2. The document had a current, verified publication, and its generation and both digests were the supplied ones.
3. The source bytes on disk hashed to the stored source digest (re-read and re-hashed inside the call).
4. Source, publication and effective metadata did not change between the start and the end of the read. If they did, the reply is `not_available` with `comprehension_changed_during_read`.

**What it does not guarantee.** Anything after the reply. Hermes returns no token, lease, expiry or snapshot, keeps nothing per consumer, and the tool is read-only. The guarantee lasts for the duration of the call. The reply carries no timestamp, so the instant at which the facts held is somewhere inside the call and Hermes does not author it. The consumer's `checkedAt` is its own clock at check completion (when it observed the reply). It is an observation time, not a Hermes-issued validity instant, and the verified instant is at or before it. The honest label is **verified current as of the consumer's `checkedAt`**, read that way. "Fresh at last check" is not "current at ledger commit": anything the consumer does after the reply races republication, correction, withdrawal and source edits, and Hermes will not slow any of them down.

**What a later `resolve` of the same tuple shows.** The tests in `EvidenceResolutionHttpTests` pin this table.

| Change after the first check | Next `resolve` of the same tuple | Ready feed | Consequence for a consumer |
|---|---|---|---|
| Republication, any content, even byte-identical | `mismatch`; `mismatched` names `publication_generation`, plus `publication_sha256` if the text differs; `current` is the new tuple. **Permanent, provided the archive was not restored or rebound**: a publication is write-once per `(document, generation)` (primary key plus `ON CONFLICT DO NOTHING` in `Stages.fs`) and the only generation writers add one, so the old tuple does not become current again. | New row, later sequence, greater generation | Superseded. Hold; a new approval is needed for the changed evidence. |
| Metadata-only correction (category, vendor, amount, date by operator correction or reclassification) | **`resolved`**, same tuple, **different `effectiveMetadata`**. Not an error. No generation, digest or sequence changes. The fixture's `correct-metadata` command produces exactly this with the real operation. | Nothing | Invisible to the tuple. The consumer must compare the returned `effectiveMetadata` with the snapshot it stored; a difference is a change. |
| Withdrawal pending re-comprehension | `not_available` / `comprehension_outputs_not_current` until a new publication lands, then `mismatch` for good | Row disappears from a replay from zero; **no event** on an advanced cursor | Unverifiable. Hold. Silence from the feed means nothing. |
| Source file missing or altered | `not_available` / `source_or_publication_unavailable`, no path. **Recovers** to `resolved` if the same bytes return. | Nothing | Hold while unavailable. A later `resolved` does not prove the source was available in between. |
| Fence conflict inside the call | `not_available` / `comprehension_changed_during_read` | Nothing | Transient: retry. It is not a verdict either way. |
| Embedding-only reflow | `resolved`; tuple, digests and sequence unchanged | Unchanged | Nothing to do. |
| Hermes down, slow, or an unexpected reply | Not a Hermes answer | Not applicable | Unverifiable. Hold; never treat a missing answer as current. |

**The ready feed is not a change stream.** It lists current publications by sequence. Metadata corrections, withdrawals with no republication and source loss emit nothing. A consumer must not read "no new row" as "unchanged".

**Comparing two check-time observations (an optional post-check).** A consumer may resolve the same tuple X before an action and again after it. The two replies are two observations, each true only inside its own call. Hermes does not say when anything changed, so the position of any mutation relative to the consumer's ledger commit is unknown.

- **The observations disagree** (`mismatch`, a different `effectiveMetadata`, or `not_available`). Something changed between the two checks. It may have changed before the commit or after it and before the second check, so this does **not** show that the ledger committed against stale evidence.
- **The observations agree** (both `resolved`, same `effectiveMetadata`). That is all it shows. It does not show that source bytes and metadata were unchanged or available in between: the source can disappear and return, and metadata can change and revert, between two matching observations.
- A post-check detects a changed observation. It never proves atomic freshness and never prevents the race. It is an optional diagnostic and is not part of the S1 contract. A failed second check is "post-check incomplete", not "fine".

There is one narrower inference, and it is about publication identity only. It holds only if the archive was not restored or rebound between the checks (same `archiveId`, no older `db.sqlite` restored; see open question 7). Under that condition a document's publication generations only increase and a publication is write-once, so a superseded tuple does not come back: two `resolved` replies for X mean X was not superseded and replaced in between, and `mismatch` on the second means X was superseded at some point after the first observation. It says nothing about source or metadata continuity.

**What a consumer must record and hold to stay honest.**

1. At every check, record the tuple, the method, its own `checkedAt`, the outcome (`status` plus any `error` code or `mismatched` list) and the returned `effectiveMetadata`. `checkedAt` is the consumer's own observation time (check completion), not a Hermes-authored instant. Label the result "verified current as of `checkedAt`", never "current".
2. On every `resolved`, compare `effectiveMetadata` with the stored snapshot (hash of canonical JSON). Different means changed: hold as needs-attention, do not proceed as current.
3. Treat every outcome other than `resolved` with unchanged metadata as a hold. Only `comprehension_changed_during_read` may be retried; no other code is a verdict in either direction.
4. Never infer "unchanged" from ready-feed silence.
5. A ledger journal is correct for the tuple it records. Keep the tuple and `checkedAt` with the journal; do not present the effect as reflecting the latest document.
6. Re-resolve before export and on recovery, and show the unresolved state until the owner decides.

**Verdict for S1.** On the requirements as read from Osprey's WS3.4 (refresh before approval, posting and final export; hold on change), WS3.8 (until Hermes supplies change observability, refresh plus a visible unresolved status, no inference from silence) and WS2 (no distributed-transaction claims), check-time freshness plus frozen evidence plus a documented race is a truthful S1 position. No S1 MUST on that reading needs a lease. It becomes untruthful if the consumer drops the metadata comparison (item 2), calls a check "current", or treats the second resolve as having closed the race. Whether the owner accepts the residual race for S1 is a decision for the owner, not for this document.

#### Stronger mechanisms (not implemented)

Listed smallest first, for the owner to choose from if "detect, hold and reconcile" is not enough. None is built.

| # | Option | Hermes change | Read-only contract | Crash, restart, expiry | Gap that remains |
|---|---|---|---|---|---|
| 0 | Documented race, labels and metadata comparison (S1 position). A post-commit re-resolve is an optional diagnostic on top, not required | None | Unchanged | No Hermes state. A crash between ledger commit and an optional second check is the consumer's existing outcome-unknown path. | The race stays. A change seen after the commit is held and reconciled, but whether it preceded the commit is unknown. |
| 1 | Per-document `evidenceVersion` returned by `hermes_resolve_evidence` and `hermes_get_comprehension`, bumped by every writer of publication, withdrawal and effective metadata | A counter row and one bump in each writer | Replies grow one field; the tools stay read-only | Stored in the archive database, so it survives restart; never expires. A backup restore can rewind it. | Still detection only. It turns "metadata changed" into one integer comparison. Source unavailability is still only seen on read. |
| 2 | Change journal: append-only `change_sequence` ledger with `republished`, `metadata_changed`, `withdrawn` events and a new read-only `hermes_list_document_changes(since_sequence)` (H3 observability for S2) | A ledger table, writers append, one tool | One new read-only tool | Persisted; consumers keep their own cursors; no expiry. Source loss is a state Hermes only sees on read, so it needs a scanner to become an event. | A complete change stream, but still after the fact. |
| 3 | Lease or claim: `hermes_claim_evidence(tuple, ttl)` and a release. Hermes defers republication, correction or withdrawal of that document, or publishes and marks the claim broken | Stateful claim table, writers consult it | **Breaks it.** A write tool and consumer-owned state in Hermes, against section 6's "Hermes is stateless w.r.t. consumers" | A TTL longer than the consumer's posting lease plus ledger timeout is required (Osprey assumes 60 s plus 30 s). A crashed holder blocks the document until expiry. Persisted claims survive restart; unpersisted ones are lost and consumers must be told to re-check. | A lease alone does not make the ledger commit atomic. It could expire between check and commit, and a user can still edit or delete the source file. Closing the race needs a fencing token the ledger enforces, which is a distributed transaction and outside Osprey's WS2. |

Recommendation: ship option 0 for S1 and fix the consumer gap in item 2 above. The race itself stays unresolved under option 0; it is documented, not solved. Treat option 1 or 2 as the H3 choice for S2. Do not build option 3 unless the owner decides the ledger will enforce a fencing token.

### Payslip field contract

Hermes owns the comprehension schema. `fields` stays open-ended, but the `payslip` prompt asks for these flat snake_case keys; money values are JSON numbers:

| Field | Meaning |
|-------|---------|
| `employee`, `employer` | Names as printed on the document. See the [person mapping contract](#person-mapping-contract). |
| `pay_date`, `period_start`, `period_end` | ISO dates as printed. |
| `gross_pay`, `tax_withheld`, `net_pay`, `currency` | Amounts and currency as printed. |
| `super_guarantee` | Printed superannuation guarantee contribution. |
| `allowances` | Printed total of allowances **already included in** `gross_pay`. |
| `fringe_benefits` | Printed (reportable) fringe benefits amount. |

`allowances` and `fringe_benefits` are optional: when the document does not print them, they are **omitted**, not written as 0 and not guessed. Hermes reports what the document says. It does not decide whether any amount is taxable, deductible or reportable; that belongs to the consumer.

### `hermes_get_document_content`

Retrieve the full content of a document — extracted text, structured markdown, or raw file content for text-based formats.

```json
{
  "name": "hermes_get_document_content",
  "description": "Get the full content of a document. Returns extracted text, structured markdown, and for text-based files (CSV, TXT) the raw file content.",
  "inputSchema": {
    "type": "object",
    "properties": {
      "document_id": { "type": "integer" },
      "format": {
        "type": "string",
        "enum": ["text", "markdown", "raw"],
        "default": "markdown",
        "description": "'text' = plain extracted text. 'markdown' = structured with frontmatter and tables. 'raw' = original file content (text-based files only)."
      }
    },
    "required": ["document_id"]
  }
}
```

---

## 4. SQL Implementation

### Feed query

```sql
-- Basic feed: all documents after cursor
SELECT * FROM documents
WHERE id > @since_id
ORDER BY id ASC
LIMIT @limit;

-- Legacy filtered feed: category at the instant of the poll
SELECT * FROM documents
WHERE id > @since_id
  AND category = @category
ORDER BY id ASC
LIMIT @limit;
```

The insertion feed needs no new table; `documents.id` already indexes its position.

The separate readiness ledger assigns an explicit SQLite `INTEGER PRIMARY KEY AUTOINCREMENT` sequence, unique per `(document_id, publication_generation)`. It records the candidate **in the transaction that inserts the successful `deep-comprehend` completion**, after the document-scoped publication and outputs exist. Recording it when the model responds would be too early: another transaction could advance its cursor before the result became readable. A rollback of completion cannot expose a ready position.

On first installation, currently completed documents with attributable publications are backfilled in document-ID order, in the same transaction that installs the ledger and trigger. Historical completion order is not reconstructed. Reopening the archive does not allocate new positions. Subsequent reads validate the ledger's publication origin against the same current outputs and provenance used by the accessor. A listing never creates or repairs a publication and never reads the archive bytes.

---

## 5. Consumer Protocol

An **insertion** consumer (e.g. inventory, no dependency on later classification) can use:

```
1. CONNECT to Hermes MCP (localhost:21741)
2. LOAD cursor from own storage (default: 0)
3. POLL: hermes_list_documents(since_id=cursor, limit=100)
4. For each document:
   a. Decide if relevant (filter by category, sender, etc.)
   b. If relevant: hermes_get_document_content(id, format="markdown")
   c. Process (extract tax events, check insurance, etc.)
   d. Post results to own backend
5. SAVE cursor = max(id) from response
6. SLEEP interval, then goto 3
```

**Osprey's comprehension handoff**:

1. Poll `hermes_list_ready_documents` from the last **readiness** sequence in Osprey's own database. If the tool is not advertised, report the version mismatch; do not silently substitute a filtered insertion poll.
2. **Before fetching any comprehension**, durably enqueue every `(sequence, document_id, publication_generation)` on the page in Osprey and save the page's last sequence in the **same transaction**. Roll back both on failure; an empty page leaves the cursor unchanged.
3. **Resolve queued candidates independently of discovery.** Call `hermes_get_comprehension` and require `status: "available"`, matching `source.documentId` and matching `publicationGeneration` (not necessarily `generation`). Keep the original source digest and publication digest with the canonical fields. Select tax-relevant data in Osprey, not via a mutable Hermes category filter.

An unavailable source, digest failure or transport error stays explicitly unresolved for retry; it does not block polling later pages. If the accessor returns a **newer** origin for the same document, mark the queued old origin superseded, not imported. After invalidation, a successful replacement has both a later readiness sequence and a strictly greater **per-document** `publicationGeneration`. Embedding-only reflow keeps the original origin and sequence. A different document ID or a lower-than-listed origin is an inconsistency, not grounds for acknowledging success. If an invalidated document never republishes, there is no replacement or terminal-withdrawal signal: keep its unresolved state visible.

Reads and replays are at least once. Persist a per-archive idempotency key such as `(document_id, publicationGeneration, publicationSha256)`. Resetting the ready cursor replays **current** candidates, not withdrawn historical publications. The handoff neither certifies model accuracy nor computes a tax return.

**Evidence references.** Scope the readiness cursor by the archive id from `hermes_get_archive_identity`, read **before** the first poll. Store, with every imported fact, the reference `(archive_id, document_id, publication_generation, source_sha256, publication_sha256)`. Never store a file path as identity: `savedPath` and `sourcePath` are locations that may move; the tuple is the identity. To re-check a stored reference, call `hermes_resolve_evidence`: `resolved` means the evidence was the current publication **at the moment of that call and not afterwards** (see [Freshness and race contract](#freshness-and-race-contract)); a `resolved` reply can still carry changed `effectiveMetadata`, which the consumer compares with its stored snapshot. `mismatch` means it was superseded or tampered with (re-read `hermes_get_comprehension` and compare `current`); `archive_mismatch` means the consumer is talking to a different archive.

### Person mapping contract

Hermes emits **document-derived strings only**: `fields.employee` and `fields.employer` verbatim as printed on the document, plus origin metadata (`source.account`, `providerId`, `threadId`, `sourceType`, the original file name). Hermes never resolves a name to a household member, taxpayer, entity or ledger account; it never normalises names for matching; and it exposes no mapping tool, field or configuration. The consumer owns the mapping and keeps it in its own storage. An unmapped name is **unresolved** in the consumer, not guessed, and not silently attributed to a default person. The synthetic fixture's names are `Fixture Employee A` and `Example Pty Ltd`; the fixture-only mapping `Fixture Employee A → fixture-person-a` belongs to Osprey's test configuration and is not emitted by the fixture.

### Synthetic producer fixture (S1)

`tests/SyntheticFixtures/serve-ready-payslip.mjs` starts the real Service on an IPv4 loopback port with no credentials, serves synthetic payslips, and proves the contract above. The [testing register](../testing-register.md#joint-payslip-recipe-windows-x64) has the exact command, expected values and last recorded run; the [H1 report](../handover/2026-12-03-h1-producer-fixture.md) has the evidence.

| Document | Source file | Financial year | `pay_date` | `gross_pay` | `tax_withheld` | `super_guarantee` | `allowances` | `fringe_benefits` | `net_pay` |
|---|---|---|---|---|---|---|---|---|---|
| 1 | `synthetic-fy2025-payslip.txt` | 2025 | 2025-03-15 | 5000 | 1100 | 575 | 150 | 200 | 3900 |
| 2 | `synthetic-fy2026-payslip.txt` | 2026 | 2025-09-15 | 5200 | 1150 | 598 | 160 | 210 | 4050 |

Both carry `employee: "Fixture Employee A"`, `employer: "Example Pty Ltd"`, `currency: "AUD"`. The Australian financial year is derived by the consumer from `pay_date` (FY *N* runs 1 July *N*−1 to 30 June *N*); Hermes does not emit it. `--verify` runs, in order: the initial contract proofs, the **metadata correction** below, then a **republication** of document 2 as generation 1 with `fringe_benefits: 225` (a synthetic correction, not a model claim), then a restart and teardown. Expected feed before: `[(seq 1, doc 1, gen 0), (seq 2, doc 2, gen 0)]`. After republication, polling from sequence 2 returns `[(seq 3, doc 2, gen 1)]` and a replay from zero returns `[(seq 1, doc 1, gen 0), (seq 3, doc 2, gen 1)]`.

#### Metadata-correction driver (`correct-metadata`)

`--serve` reads two stdin commands, each applied once and serialised with the other: `republish` and `correct-metadata`. `correct-metadata` edits the FY2026 payslip's metadata through the **existing, production** operation `POST /api/documents/{id}/correct` (`DocumentManagement.correctField`), which requires `Capability.Mutate`. It is a fixture driver for that operation, not a correction workflow.

**Authentication is the shipped one; nothing is bypassed.** The MCP surface stays read-only (`HERMES_MCP_MUTATIONS=false`; all four tools are `readOnlyHint`) and no anonymous or test-only mutation route exists. The harness obtains a `Mutate` credential by the supported local pairing flow, confined to its own throwaway config directory and port:

1. `GET /api/access` (anonymous) gives the `instanceId`.
2. `POST /api/access/pairings` with the loopback `Origin` and `requestedCapabilities: ["mutate"]` creates a pending pairing and returns a `userCode`.
3. The owner approves it with the shipped owner CLI, `dotnet Hermes.Service.dll pair-ui <userCode> --config-dir <throwaway>\config --port <port>`, which confirms over the owner named pipe (current user only). The harness answers its `YES` prompt, which stands for the owner of this throwaway archive.
4. `POST /api/access/pairings/{id}/exchange` with the PKCE verifier returns a short-lived Bearer. The harness never prints the verifier or the token.
5. The correction is posted with that Bearer; the session is then revoked (`DELETE /api/access/session`, 204) and the revoked token is shown to get 401.

The harness also shows that the same request **without** a credential gets 401 and changes nothing.

**Request.** `{"corrections":[{"field":"…","value":"…"}, …], "note": "…"}`. `field` is one of `category`, `extracted_amount`, `extracted_vendor`, `extracted_date`. Every `value` is a JSON **string**. All corrections in one request are applied in one transaction, and each is also recorded in the `corrections` table.

| Case | Reply |
|---|---|
| Valid batch | `200 {"corrected":true}` |
| No credential, or a revoked one | `401` |
| `value` JSON `null` or a number | `400 {"error":"value must be a string"}` |
| `value` absent | `400 {"error":"value is required"}` |
| `field` not correctable (for example `gross_pay`) | `400 {"error":"Field 'gross_pay' is not correctable"}` |
| One invalid item in a batch | `400`; **nothing** from the batch is applied |
| Unknown document | `404 {"error":"Document N not found"}` |

So a field cannot be set to NULL through this API; the value semantics of the result are under [`hermes_get_comprehension`](#hermes_get_comprehension).

**The fixed fixture batch** (FY2026 payslip, document 2; category is deliberately untouched): `extracted_vendor` = `Example Pty Ltd`, `extracted_amount` = `"5200.50"`, `extracted_date` = `2025-09-15`, note `Synthetic metadata correction (fixture only)`. The amount is deliberately non-integer and differs from the raw publication's `gross_pay` (5200), so a consumer sees a fractional metadata number and cannot mistake it for the payslip's gross. It is a synthetic metadata observation only, never a financial fact to adopt.

| `effectiveMetadata` of document 2 | Before | After |
|---|---|---|
| `category` | `"payslips"` | `"payslips"` |
| `date` | `null` | `"2025-09-15"` |
| `amount` | `null` | `5200.5` (a JSON number) |
| `vendor` | `null` | `"Example Pty Ltd"` |

**Unchanged by the edit, and asserted by `--verify`:** the archive id; document id 2; `publicationGeneration` 0; `sourceSha256` `6d8a676d…efe56`; `publicationSha256` `f3b43d0f…a7836`; the whole `resolved` reply apart from `effectiveMetadata`; the `hermes_get_comprehension` payload apart from `effectiveMetadata` (so the raw publication's `gross_pay` stays 5200, not 5200.5); and the ready feed, which stays `[(1,1,0),(2,2,0)]` with **no new row**. Document 1's metadata stays at the baseline. The correction survives a later republication (the new generation-1 reference resolves with the corrected metadata) and a Service restart. The two stdin commands can run in either order; after a republication the harness resolves the generation-1 reference.

`EvidenceResolutionHttpTests` repeats the guarantees in-process through the same HTTP route, including the 400 and 401 cases and value semantics above. Its in-process seed starts from non-null generated metadata, so those tests assert a change from the baseline rather than from `null`.

The `ReadyDocumentsHttpTests` and `EvidenceResolutionHttpTests` captures prove ordering, source provenance, identity and resolution in-process. The former's synthetic canonical fields use `withheld_tax`, currency `SYN`, and have no `employee` or `pay_date`. They **cannot** satisfy Osprey's salary mapper, which expects `tax_withheld`, an explicitly mapped employee, and a pay date; do not silently rename fields, supply a person, or assume a currency.

The separate joint fixture is the one for transport checks. Only the consumer maps the fixture employee to a person; Hermes does not identify a household member or post a salary transaction.

---

## 6. What This Replaces

| Old pattern | New pattern |
|-------------|-------------|
| `hermes_tag_document("tax-processed")` | Consumer stores cursor in own DB |
| Hermes knows about consumer state | Hermes is stateless w.r.t. consumers |
| One consumer per document | N consumers, each with own cursor |
| Replay = reset tags on all docs | Replay = reset cursor to 0 |
| New consumer = add tag logic to Hermes | New consumer = start polling at id=0 |

---

## 7. Open Questions

| # | Question | Leaning |
|---|----------|---------|
| 1 | Should Hermes offer a "subscription" model (push via webhook/SSE) instead of polling? | Polling first — simpler, works for all MCP clients. Push is future optimisation |
| 2 | Should `hermes_list_documents` support multiple category filters? | Yes — `categories: ["invoices", "payslips"]` as an array parameter |
| 3 | Can insertion-feed stats estimate outstanding comprehensions? | No. `hermes_get_feed_stats` reports the number of documents, maximum **document ID**, and category counts; none is a readiness watermark. |
| 4 | Should document deletions be tracked (tombstone records)? | Not for v1 — documents are never deleted |
| 5 | Should we offer a `hermes_register_consumer` tool for discoverability? | No — consumers are anonymous. Hermes doesn't need to know. |
| 6 | Should a superseded evidence reference resolve to its historical publication? | Not yet. Only the current publication resolves (a stale tuple is a `mismatch` carrying the current tuple). Historical resolution needs retained superseded publications and an audit model; decide if corrections must be reproducible from the old reference alone. |
| 7 | Should Hermes detect an archive id duplicated by copying `db.sqlite` into a second live archive? | Not yet. The id is generated once and survives restore; clone detection needs a separate design. A restore from an older backup can also reuse generations, which voids the monotonic-publication inference in the freshness contract (a superseded tuple could resolve again); decide together with clone detection. |
| 8 | Does the owner accept check-time freshness plus frozen evidence with a documented race for S1, or require change observability first? | **Owner decision, unresolved.** Recommendation: accept for S1 with the consumer obligations in the freshness contract. For S2 choose between an `evidenceVersion` (option 1) and a change journal (option 2). A lease (option 3) is not recommended. |
