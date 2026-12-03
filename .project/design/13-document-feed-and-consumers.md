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

**Transport.** The supported Service endpoint is an IPv4 loopback HTTP JSON-RPC endpoint: `POST http://127.0.0.1:21741/mcp`, `Content-Type: application/json`, JSON response. `HERMES_PORT` selects the listening port (1–65535; `21742` is a conventional explicit dev port). There is no supported stdio feed or SSE subscription. `initialize` advertises `2024-11-05`; `tools/list` exposes the accessible tool definitions. A native consumer can omit `Origin`; the Service validates loopback peer, Host and port, and allowlists any supplied Origin. The two list tools and `hermes_get_comprehension` are anonymous `Read` capabilities: do not obtain a UI session, pair an owner, enable mutations or send `HERMES_MCP_TOKEN` for this handoff.

For example:

```json
{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"hermes_list_ready_documents","arguments":{"since_sequence":0,"limit":1}}}
```
```json
{"jsonrpc":"2.0","id":1,"result":{"content":[{"type":"text","text":"[{\"document_id\":2,\"publication_generation\":0,\"sequence\":1}]"}]}}
```

`hermes_list_documents` uses the same envelope with an insertion metadata array as the inner JSON. `hermes_get_comprehension` uses an object. Successful replies omit `isError`. Handle HTTP failures, a top-level JSON-RPC `error` (e.g. `-32602` for invalid readiness parameters), and `result.isError: true` (inspect the inner status/error) before interpreting a successful payload.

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

The two-document `ReadyDocumentsHttpTests` capture proves ordering and source provenance only. Its synthetic canonical fields use `withheld_tax`, currency `SYN`, and have no `employee` or `pay_date`. It **cannot** satisfy Osprey's salary mapper, which expects `tax_withheld`, an explicitly mapped employee, and a pay date; do not silently rename fields, supply a person, or assume a currency.

For the joint transport check, use the [provider-free payslip recipe](../testing-register.md#joint-payslip-recipe-windows-x64). That separate fixture exposes a precomputed `payslip` with a synthetic employee, date, and numeric `gross_pay`, `tax_withheld`, and `super_guarantee`. Only the consumer maps the fixture employee to a person; Hermes does not identify a household member or post a salary transaction.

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
