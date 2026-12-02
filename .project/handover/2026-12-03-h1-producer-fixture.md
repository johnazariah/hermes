# H1 producer fixture report (2026-12-03)

Task H1: make the synthetic Hermes ready-document producer complete enough for
Osprey's first end-to-end slice (S1). Hermes stays a document
hunter/gatherer/washer/collector/curator. Nothing here adds calendar, bills,
scheduling, assistant, tax or ledger logic. All data is synthetic. No real
mailbox, archive, return or credential was read.

Branch `johnazariah-hermes-h1-producer-fixture-harness`, based on
`65db335` (PR #34 head, readiness feed).

## Commits

| SHA | Subject |
| --- | --- |
| `dff6b7e` | feat: add archive identity and evidence resolution MCP tools |
| `b555188` | feat: extend synthetic payslip fixture with two payslips, republication and verify |
| `2572912` | docs: document evidence resolution, digest/generation semantics and the S1 fixture |

The report and journal commits follow this one on the same branch (see
`git log 65db335..HEAD`).

## Startup, verify, teardown (one command each)

Windows x64 only. Needs .NET SDK 9, Node 22 and PowerShell. No credentials, no
network beyond IPv4 loopback.

```powershell
node tests\SyntheticFixtures\serve-ready-payslip.mjs --verify --build   # fresh checkout: build, prove the contract, tear down
node tests\SyntheticFixtures\serve-ready-payslip.mjs --verify           # already built
node tests\SyntheticFixtures\serve-ready-payslip.mjs --serve [--build]  # long-lived producer for a consumer
```

- `--build` runs `npm ci` and `npm run build` only when the web bundle is
  missing, and always runs `dotnet build ... Hermes.Service.fsproj -c Release`.
- `--serve` prints the endpoint, archive id and both references. A stdin line
  `republish` publishes document 2 as a new generation once (a second line is
  ignored). stdin EOF waits for an in-flight republish, then stops. It also
  stops on Ctrl+C or after 10 minutes.
- Teardown: stdin EOF to `Hermes.Service --control-stdin` is a graceful
  shutdown. The harness then removes the temp root and proves the port is closed.
- The harness picks a free port. It refuses 21740-21742.

## Commands, exit codes, counts

| Command | Exit | Result |
| --- | --- | --- |
| `npm ci` and `npm run build` in `src\Hermes.Web` | 0 | bundle built |
| `dotnet build -c Release src\Hermes.Service\Hermes.Service.fsproj` | 0 | 0 warnings, 41 s |
| `dotnet build tests\Hermes.Tests\Hermes.Tests.fsproj` | 0 | 0 warnings, 0 errors, 249 s |
| `dotnet test tests\Hermes.Tests\Hermes.Tests.fsproj --no-build --filter "Platform!=Unix"` | 0 | 2153 passed, 0 failed, 0 skipped, 2153 total (2 m 17 s) |
| `node tests\SyntheticFixtures\serve-ready-payslip.mjs --verify` | 0 | 8 steps passed, 7 s, 0 temp roots left |
| `node tests\SyntheticFixtures\serve-ready-payslip.mjs --verify --build` | 0 | passed, 10 s, 0 temp roots left |
| `"republish`nrepublish`n" \| node tests\SyntheticFixtures\serve-ready-payslip.mjs --serve` | 0 | `republished` event, then `republish-ignored`, clean teardown |

Validation caveats, all unrelated to this change:

- `dotnet build hermes.slnx` exits 1 (`NETSDK1147`). `Hermes.Shell` (MAUI,
  excluded from support) needs the `maui-tizen` workload, which is not
  installed here. I built the supported projects directly instead.
- An unfiltered `dotnet test` run gave 5 failed, 2152 passed, 2157 total.
  Four failures are Unix-only tests (`OwnedPipeAdmissionTests`) whose own
  message says to use `--filter "Platform!=Unix"` on Windows. The fifth was
  `CanonicalUiStartupTests` ("rejects mixed module entries"), a 21 s
  process-wait timeout during the parallel run. It passed 3/3 in isolation and
  the whole filtered suite passed on the rerun above, so I treat it as a load
  flake. The first filtered run (1 failed, 2152 passed) is the one that hit it.
- The repo docs still quote 867 discovered tests. That figure is stale. It was
  not touched.

## Feed ordering and digests (from `--verify`)

Tuples are `[readySequence, documentId, publicationGeneration]`.

| Point in time | Feed |
| --- | --- |
| After seeding | `[[1,1,0],[2,2,0]]` |
| `since_sequence=2` after republication | `[[3,2,1]]` |
| Replay from 0 after republication | `[[1,1,0],[3,2,1]]` |

The old sequence 2 disappears from replay. The ready feed is global and
AUTOINCREMENT, so gaps are normal.

| Document | Generation | `source_sha256` | `publication_sha256` |
| --- | --- | --- | --- |
| 1 FY2025 payslip | 0 | `15e883c12c72c2a014c5976da3ab5630869e0b72549ef6642f9b5e2f71307c13` | `7aef5e17f166013a8207909ff78fda1810c3c0d76d50d4740f1451cf331c657b` |
| 2 FY2026 payslip | 0 | `6d8a676d1108754e46583d44f02aa0dda18defecd2c02dbd385ca0c29c4efe56` | `f3b43d0f5028fec257859ba63dcdfe77abab25485cfe1630e77a1143a2ea7836` |
| 2 FY2026 republished | 1 | `6d8a676d1108754e46583d44f02aa0dda18defecd2c02dbd385ca0c29c4efe56` | `56b369f3fd49abd9993fba1c842c73f282e4a9d899249a40bdf0c4bc881940f6` |

Digests are deterministic across runs. The archive id is a fresh UUID on every
launch of the fixture (it is stable across restarts of the same `db.sqlite`;
the harness proves that with its restart step).

Teardown line: `{"teardown":{"serviceExit":{"code":0,"signal":null},"tempRootRemoved":true,"portClosed":true}}`.

## Synthetic documents

Both: employee `Fixture Employee A`, employer `Example Pty Ltd`, AUD,
confidence 0.93. Australian FY N runs 1 July N-1 to 30 June N.

| Field | FY2025 doc | FY2026 doc | FY2026 republished |
| --- | --- | --- | --- |
| pay_date | 2025-03-15 | 2025-09-15 | 2025-09-15 |
| period | 2025-03-01..2025-03-14 | 2025-09-01..2025-09-14 | same |
| gross_pay | 5000 | 5200 | 5200 |
| tax_withheld | 1100 | 1150 | 1150 |
| super_guarantee | 575 | 598 | 598 |
| allowances | 150 | 160 | 160 |
| fringe_benefits | 200 | 210 | 225 |
| net_pay | 3900 | 4050 | 4050 |

## Final field names

`allowances` and `fringe_benefits`, flat snake_case numbers next to
`super_guarantee`. Osprey's proposed names fit Hermes's schema, so they were
kept.

- `allowances`: the printed total of allowances already included in
  `gross_pay`.
- `fringe_benefits`: the printed reportable fringe benefits amount.
- Both are omitted when the document does not print them. They are never 0 and
  never guessed.

Declared in `prompts/comprehension.md` and documented in design 13.

## Evidence resolution shape

Two read-only MCP tools, loopback only, both `readOnlyHint`. No file path is
ever returned or accepted.

`hermes_get_archive_identity({})`

```json
{"status":"available","archiveId":"<uuid>"}
```

If the identity row is missing it returns `not_available` with
`archive_identity_missing`.

`hermes_resolve_evidence({archive_id, document_id, publication_generation, source_sha256, publication_sha256})`

All five arguments are required. `document_id >= 1`,
`publication_generation >= 0`, digests are 64 hex characters (case-insensitive,
compared lowercase). Malformed input is JSON-RPC `-32602`.

| `status` | `isError` | Body |
| --- | --- | --- |
| `resolved` | no | `archiveId`, `documentId`, `publicationGeneration`, `sourceSha256`, `publicationSha256`, `document{originalName,sourceType,account,providerId,threadId}`, `effectiveMetadata` |
| `mismatch` | yes | `mismatched[]` (any of `publication_generation`, `source_sha256`, `publication_sha256`) and `current{...}` |
| `archive_mismatch` | yes | `error`, `archiveId` (the archive that answered) |
| `missing` | yes | `error: "document_not_found"` |
| `not_available` | yes | sanitised code matching `^[a-z_]+$`, else `source_or_publication_unavailable` |

Only the current publication resolves. A superseded reference returns
`mismatch` with `current` set to the new tuple. `originalName` is a bare file
name, not a path.

Options considered (full table in design 13): (a) two tools, **implemented**;
(b) overload `hermes_get_comprehension`, rejected; (c) Hermes-computed metadata
hash, deferred; (d) resolve a superseded reference to historical content, not
implemented; (e) a REST route, not implemented.

## Digest and generation semantics

- `source.sha256` is SHA-256 of the verified source bytes.
- `publicationSha256` is SHA-256 of the UTF-8 bytes of the stored
  `response_json` for that publication.
- The first publication is generation **0**. A republication gets a strictly
  greater per-document generation (not necessarily consecutive) and a later
  ready sequence.
- Document 1's reference is unaffected by document 2's republication.
- `generation` can exceed `publicationGeneration` after a re-embed.

## Person mapping contract

Hermes emits only document-derived names (`Fixture Employee A`). Mapping a name
to a person belongs to Osprey (for the fixture, `Fixture Employee A` ->
`fixture-person-a`). Hermes implements no mapping, and the harness no longer
prints a `fixtureOnlyPersonMap`.

## Findings for the consumer

1. **Generation base.** Hermes starts at generation 0. Osprey's own fixture
   uses 1. Osprey should treat the value as opaque, or align on 0.
2. **Loopback whitelist.** Osprey's `LoopbackMcpFeed` whitelists only
   `hermes_list_documents`, `hermes_list_ready_documents` and
   `hermes_get_comprehension`. It must add `hermes_get_archive_identity` and
   `hermes_resolve_evidence`.
3. **Archive id before polling.** Osprey's cursor is scoped by archive, so call
   `hermes_get_archive_identity` before the first poll.
4. **Path exposure.** `hermes_get_comprehension` still exposes `savedPath` and
   `sourcePath`. Only `hermes_resolve_evidence` is path-free. A consumer must
   not treat either path as identity.
5. **Cloned archive id.** Copying `db.sqlite` into a second live archive
   duplicates the archive id. Hermes does not detect this (design 13, open
   question 7).

## Deviations

- The repo mandates `@fsharp-dev` for F# code. That agent is read-only here (no
  edit or shell tools), so I wrote the F# directly and followed the idiom
  standards (small functions, pipelines, no `mutable`, records of functions).
  A review by `@fsharp-dev` is still worth doing.
- `prompts/deep/payslip.md` was left alone.
- No schema version bump. `CurrentSchemaVersion` stays 17. The
  `archive_identity` table is created with `CREATE TABLE IF NOT EXISTS` and an
  `INSERT OR IGNORE` in `initSchema`, and no schema-snapshot test broke.

## Decisions needed from the user

1. Must a superseded reference resolve to its historical content (option d)? It
   is needed only if a correction has to be reproducible from the old reference
   alone. Today it resolves as `mismatch` plus the current tuple.
2. Should Hermes detect a cloned archive id (open question 7)?
