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
| `927935c` | feat: add correct-metadata driver to the synthetic producer harness (follow-up) |
| `92c4165` | test: pin metadata-correction semantics through the real HTTP route (follow-up) |

The report and journal commits follow on the same branch (see
`git log 65db335..HEAD`). `4e979e13652cbfdcd232c9c987f5144f360eb6b9` (amount
refinement, docs) is Osprey's fixed pin and is unchanged. The later
`CanonicalUiStartupTests` follow-up adds one test-only commit, `test: start the
crashing service child without Windows Error Reporting`, plus a docs commit on
top. Neither touches the producer, so the pin does not need to move. Their full
SHAs are in the handoff message. The publication follow-up adds
`0a4c565` (`test: move looped let! calls out of task blocks in the evidence
tests`, test-only, fixes the Release build) and a docs commit on top; PR #35 is
`johnazariah-hermes-h1-producer-fixture-harness` against the feed branch.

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
- `--serve` prints the endpoint, archive id and both references. Two stdin
  commands exist, each applied once and serialised with the other (a repeat is
  ignored): `republish` publishes document 2 as a new generation, and
  `correct-metadata` edits document 2's metadata only (see the follow-up
  section below). stdin EOF waits for an in-flight command, then stops. It also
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
  the whole filtered suite passed on the rerun above. The first filtered run
  (1 failed, 2152 passed) is the one that hit it. I first called this a load
  flake. The later diagnosis (section "CanonicalUiStartupTests timeout") shows
  it is a pre-existing Windows Error Reporting stall that load only amplifies.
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

## Metadata-correction driver (follow-up)

Closes the gap where Osprey could only test a metadata-only edit with a stub
resolver. The harness now performs the edit with the **real** operation, so the
change Osprey sees in `effectiveMetadata` is Hermes's own reply.

```text
"correct-metadata" + Enter  (on stdin of: node tests\SyntheticFixtures\serve-ready-payslip.mjs --serve)
```

It is a driver for the existing `POST /api/documents/{id}/correct`
(`DocumentManagement.correctField`), not a correction workflow. The edit is
fixed and deterministic: document 2 (FY2026), `extracted_vendor` =
`Example Pty Ltd`, `extracted_amount` = `"5200.50"`, `extracted_date` = `2025-09-15`,
one transaction, category untouched. The amount is deliberately non-integer and
differs from the raw publication's `gross_pay` (5200): it is a synthetic
metadata observation only, never a financial fact to adopt, and it lets a
consumer prove it accepts fractional metadata numbers.

**Auth: real, nothing bypassed.** `correct` requires `Capability.Mutate`. The
harness gets one the supported way, inside its own throwaway config dir and
port: anonymous `GET /api/access` for the instance id; `POST
/api/access/pairings` (loopback `Origin`, `requestedCapabilities:["mutate"]`);
owner approval by the shipped CLI `dotnet Hermes.Service.dll pair-ui <code>
--config-dir <throwaway>\config --port <port>` over the owner named pipe
(current user only), with its `YES` prompt answered by the harness; then `POST
.../exchange` with the PKCE verifier for a short-lived Bearer. The Bearer is
used once, then revoked (`DELETE /api/access/session` 204; the revoked token is
401). The harness never prints the verifier or the token. MCP stays read-only
and no anonymous or test-only mutation route was added. The pipe is per Windows
user, so the harness and the Service must run as the same user, which they do.

**Event printed by `--serve`** (key order as serialised; `feed` is
`[sequence, documentId, publicationGeneration]` tuples):

```json
{"event":"metadata-corrected","documentId":2,
 "request":{"corrections":[{"field":"extracted_vendor","value":"Example Pty Ltd"},{"field":"extracted_amount","value":"5200.50"},{"field":"extracted_date","value":"2025-09-15"}],"note":"Synthetic metadata correction (fixture only)"},
 "reply":{"corrected":true},
 "reference":{"archive_id":"<uuid>","document_id":2,"publication_generation":0,"source_sha256":"6d8a676d1108754e46583d44f02aa0dda18defecd2c02dbd385ca0c29c4efe56","publication_sha256":"f3b43d0f5028fec257859ba63dcdfe77abab25485cfe1630e77a1143a2ea7836"},
 "before":{"amount":null,"category":"payslips","date":null,"vendor":null},
 "after":{"amount":5200.5,"category":"payslips","date":"2025-09-15","vendor":"Example Pty Ltd"},
 "feed":[[1,1,0],[2,2,0]]}
```

`reference` is the tuple the correction left **unchanged**. If `republish` ran
first it is the generation-1 reference, and `feed` is `[[1,1,0],[3,2,1]]`.

**Before and after (from `--verify`, synthetic).**

| Observation | Before | After |
| --- | --- | --- |
| `effectiveMetadata` | `{amount:null, category:"payslips", date:null, vendor:null}` | `{amount:5200.5, category:"payslips", date:"2025-09-15", vendor:"Example Pty Ltd"}` |
| archive id, document id | unchanged | unchanged |
| `publicationGeneration` | 0 | 0 |
| `sourceSha256` | `6d8a676d…efe56` | same |
| `publicationSha256` | `f3b43d0f…a7836` | same |
| ready feed | `[[1,1,0],[2,2,0]]` | same: **no new ready row** |
| rest of the `resolved` and `hermes_get_comprehension` replies | | identical apart from `effectiveMetadata`; the raw publication `gross_pay` stays 5200 |
| document 1 `effectiveMetadata` | baseline | baseline |
| anonymous `POST /correct` | 401, nothing changed | |
| revoked token | | 401 |

The correction also survives a later republication (the generation-1 reference
resolves with the corrected metadata, so Osprey does not see it revert) and a
Service restart on the same archive. Both are asserted by `--verify`.

**Reply shape and value semantics (Osprey should not infer these from a stub).**

- Request `value` is always a JSON **string**. `null`, a number or an absent
  `value` is `400` (`value must be a string` / `value is required`); a field
  outside `category`, `extracted_amount`, `extracted_vendor`, `extracted_date`
  is `400` (`Field 'x' is not correctable`); one bad item rejects the whole
  batch with nothing applied. Success is `200 {"corrected":true}`. An unknown
  document is `404`.
- Result keys are always `category`, `date`, `amount`, `vendor`; none is ever
  absent. `null` means the row has no value (never extracted). `""` is a real
  empty string, not null. A numeric string reads back as a JSON **number**
  (`"5200"` is `5200`, `"5200.50"` is `5200.5`); a non-numeric or empty
  amount reads back `null`. The API cannot write NULL, so a consumer cannot
  distinguish "never extracted" from "non-numeric correction" for `amount`
  from the reply alone.

**Amount refinement.** The first version of the driver posted `"5200"`, which
read back as the integer `5200` and hid a consumer-domain gap: a canonicaliser
that rejects non-integer metadata numbers would never see one. The fixed amount
is now `"5200.50"`, which reads back as `5200.5`. It is deliberately not the
payslip's `gross_pay` (5200, unchanged in the raw publication and asserted by
`--verify`), so it can never be mistaken for a financial fact. The amount is
still not configurable, and there is still one command.

**Last validation of this follow-up** (synthetic, Windows x64, this worktree,
amount `"5200.50"`):

| Command | Exit | Result |
| --- | --- | --- |
| `dotnet test tests\Hermes.Tests\Hermes.Tests.fsproj --filter "FullyQualifiedName~EvidenceResolutionHttpTests"` | 0 | 29 passed, 0 failed (the correction and republication tests now assert `5200.5` and that `gross_pay` stays 5200) |
| `dotnet test tests\Hermes.Tests\Hermes.Tests.fsproj --filter "Platform!=Unix"` | 1 | 2170 passed, 1 failed, 0 skipped, 2171 total (2 m 17 s). The failure is the known `CanonicalUiStartupTests ... rejects mixed module entries` load timeout (it hit its 20 s limit under the full-suite load). It was not suppressed and its timeout was not raised. Diagnosed and fixed afterwards: see "CanonicalUiStartupTests timeout" |
| `dotnet test ... --no-build --filter "FullyQualifiedName~CanonicalUiStartupTests"` | 0 | 3 passed, 0 failed, run alone |
| `node tests\SyntheticFixtures\serve-ready-payslip.mjs --verify --build` | 0 | 9 steps passed, 49 s including builds, teardown clean |
| `node tests\SyntheticFixtures\serve-ready-payslip.mjs --verify` | 0 | 9 steps passed, 7 s, teardown clean; `after.amount` is `5200.5` |
| `--serve` with stdin `correct-metadata`, `correct-metadata`, EOF | 0 | `metadata-corrected` (`amount` 5200.5), plus `correct-metadata-ignored` for the repeat, clean teardown |
| `--serve` with stdin `republish`, `correct-metadata`, EOF | 0 | `republished` (feed `[[1,1,0],[3,2,1]]`), then `metadata-corrected` on the generation-1 reference, publication digest still `56b369f3…940f6` |
| `--serve` with stdin `correct-metadata`, `republish`, EOF | 0 | `metadata-corrected` then `republished`, same digests as `--verify` |
| `--serve` with stdin `republish`, `republish`, EOF | 0 | `republished`, plus `republish-ignored` for the repeat |
| `--serve` with stdin EOF only | 0 | clean teardown |

Every run ended with `{"teardown":{"serviceExit":{"code":0,"signal":null},"tempRootRemoved":true,"portClosed":true}}`
and left no temp root and no `Hermes.Service` or `pair-ui` process. No secret
appears in any output or document.

## CanonicalUiStartupTests timeout (follow-up diagnosis)

The case `Actual service rejects mixed module entries before creating its archive`
kept failing in full-suite runs and passing alone. Verdict: **pre-existing, not
caused by H1, and not load alone.** The test crashes the service on purpose, and
Windows Error Reporting (WER) holds each crashed child for about 8 s. Full-suite
concurrency stretches that past the test's 20 s limit. Fixed in the test only.
Producer, service and Osprey's pin `4e979e1` are untouched.

**Mechanism.**

1. The test copies 90 DLLs into a throwaway `deployed` directory and runs
   `dotnet exec Hermes.Service.dll` there with a bad web bundle. `runService`
   fails its canonical-UI preflight and throws (`Program.fs`,
   `CanonicalUi.preflight ... |> Result.defaultWith invalidOp`). The exception
   is unhandled, so the process dies with exit code `0xE0434352`. No archive,
   port or pipe exists yet.
2. Windows hands the dying `dotnet.exe` to WER. `WerFault.exe -u -p <pid> -s <n>`
   appears within 0.7 s and the child stays alive until it finishes.
3. Probe, same deployed layout, `Process.Start` with redirected streams from
   PowerShell, same environment as the test:

   | Child error mode | Child exit | WerFault | Stderr |
   | --- | --- | --- | --- |
   | default (what the xUnit host passes on) | 8.71 s, 8.31 s (7.1-8.1 s in three earlier probes) | seen at 0.6-0.7 s | `Canonical React UI unavailable ...` |
   | `SEM_NOGPFAULTERRORBOX` set in the parent first, inherited | 0.39 s | none seen | same message |

   A child started from Node `spawn` exited in 0.12-0.15 s (5 runs). I did not
   investigate why; the harness never crashes its service on purpose.
4. xUnit runs about 20 test classes at once on this 20-CPU machine. Under that
   load the same child took 13-26 s in the trx results, against a 20 s limit.
   This is the only test that crashes a child on purpose. `OwnedServiceProcess`,
   `LocalReindexProcess` and `OwnerControlPipeRestart` start children that do not.

**Ruled out.**

- *H1 coupling.* `git diff 65db335 4e979e1` leaves the test,
  `CanonicalUiTestSupport.fs`, `Program.fs`, `CanonicalUi.fs` and every package
  reference alone. The test project gained one `Compile` line, for the
  in-process `EvidenceResolutionHttpTests` (+29 tests). Both commits deploy 90
  DLLs. No test starts the Node harness. The baseline below fails without H1.
- *Process or directory cleanup.* After every run here, passing or failing, no
  `Hermes.Service`, `pair-ui` or Node process was left, and no
  `hermes-canonical-ui-*` temp root dated 12-03 was left. `readResult` kills the
  child tree in `finally`. (Stale roots dated 12-01 from earlier runs exist;
  they predate this work and were not touched by it.)
- *Shared state.* Each case uses its own GUID root, config and working
  directory. Port 21741 is never reached because the child dies before binding.
  Auth is not involved.

**Baseline comparison.** `65db335` (PR #34 head, no H1 code) was extracted with
`git archive` into `%TEMP%` and built there. The React `dist` was copied in from
this worktree because the Service build requires it. Nothing in any other
worktree was touched, and the checkout was deleted afterwards. Command each
time: `dotnet test tests\Hermes.Tests\Hermes.Tests.fsproj --no-build --filter "Platform!=Unix"`.

| Checkout | Run | Exit | Counts | This class's cases |
| --- | --- | --- | --- | --- |
| `65db335` | 1 | 1 | 2140 passed, 2 failed, 2142 total, 2 m 21 s | 20.8 s FAIL, 8.8 s, 21.6 s FAIL |
| `65db335` | 2 | 0 | 2142 passed, 2142 total, 2 m 29 s | 13.4 s, 7.7 s, 9.6 s |
| `65db335` | 3 | 0 | 2142 passed, 2142 total, 2 m 14 s | 7.9 s, 16.4 s, 16.4 s |
| `4e979e1`, before the fix (trx run) | 1 | 1 | 2170 passed, 1 failed, 2171 total, 2 m 53 s | 9.0 s, 13.3 s, 25.8 s FAIL |

The failure exists without H1 (1 of 3 baseline runs). Even the passing baseline
runs spent 8-16 s per case, so the test never had real headroom.

**Fix** (`tests\Hermes.Tests\CanonicalUiStartupTests.fs`, test only). A private
`ErrorMode.startWithoutErrorReporting` starts the child with
`SEM_NOGPFAULTERRORBOX` (0x0002, OR-ed into the current mode) set only around
`child.Start()`, under a lock, and restores the previous mode in `finally`. The
child inherits the flag. Other platforms start as before. It extends the file's
existing `DOTNET_DbgEnableMiniDump=0`, which was already trying to avoid
crash-dump cost. Not changed: the 20 s timeout, parallelism, the assertions, the
service, and the crash itself (same exit code, same stderr). No sleep, no skip.

**The assertion still runs.** With `"Invalid index.html"` temporarily changed to
`"Invalid index.html MUTANT"`, the class failed in 1 s (exit 1, 2 failed, 1
passed) with `Assert.Contains() Failure: Sub-string not found` for both
InlineData cases, which means the check reads the real child stderr. The
mutation was reverted before the runs below.

**Results after the fix.**

| Command | Exit | Result |
| --- | --- | --- |
| `dotnet test ... --no-build --filter "FullyQualifiedName~CanonicalUiStartupTests"` (twice) | 0, 0 | 3 passed each; 7 s and 5 s wall (cases 0.5-0.9 s), was 22 s |
| `dotnet test ... --no-build --filter "Platform!=Unix"` run 1 | 0 | 2171 passed, 0 failed, 2171 total, 2 m 47 s; cases 1.5 s, 1.6 s, 1.7 s |
| same, run 2 | 0 | 2171 passed, 2171 total, 3 m 55 s; cases 1.3 s, 1.5 s, 2.5 s |
| same, run 3 | 0 | 2171 passed, 2171 total, 2 m 42 s; cases 1.9 s, 2.2 s, 3.0 s |

Run 2's total was slower, but its cases took 1.3-2.5 s, so that time was spent
elsewhere (other load on this shared machine), not in this test. Three green
runs cannot prove a one-in-three flake is gone on their own. The evidence is the
mechanism, the mutation check, and the drop from 8-26 s to 1.3-3.0 s per case
under the same full-suite load.

**Not decided here.** The Service ends a failed canonical-UI preflight with an
unhandled exception, so a real Windows user with a bad bundle also gets a WER
crash report instead of a plain exit. Printing the message and exiting non-zero
from `main` would remove that, and would make the test fix unnecessary. That is
a production behaviour change outside this bounded follow-up, so I left it.

## Hosted CI and a Release-only build error (publication follow-up)

**Hosted CI does not run on PR #35.** `.github/workflows/ci.yml` triggers on
`pull_request` only for base `main`, and #35 targets the feed branch
`johnazariah-tax-document-feed-readiness` so it shows only the H1 delta. #35
therefore reports "no checks". PR #34 (base `main`) ran the full workflow at
`65db335` and passed all five jobs. I did not edit `ci.yml` or retarget #35.
To get real hosted results I pushed a scratch branch `ci-probe-h1-d7957ac` and
opened draft PR #36 into `main` with no extra changes: the same commits as #35,
merged with `main`. #36 was closed with its branch deleted after the results
below, and is not part of this work.

**First hosted run: failed, caused by this work.** Run 47052075527 at
`d7957ac`: `build-and-test` failed the `Build` step on both Windows and macOS.
Both jobs reported the same two errors in `EvidenceResolutionHttpTests.fs`:

```text
error FS3511: This state machine is not statically compilable. A resumable code
invocation at '(99,8--99,11)' could not be reduced.
error FS3511: ... at '(191,8--191,11)' ...
```

Both sites were a `for ... in ... do` loop with a `let!` inside a `task { }`
block: the three-case mismatch loop and the three-field correction loop. The CI
build uses `-c Release`, which runs the state-machine compiler and treats
FS3511 as an error. Debug builds skip it, and every earlier local build and test
run used the default Debug configuration, so I missed it. `build-tray`,
`build-shell-windows` and `build-shell-macos` passed in that run.

**Reproduced, then fixed in the test only.** `dotnet build
tests\Hermes.Tests\Hermes.Tests.fsproj -c Release` reproduced the same two
errors locally (exit 1, 5 m 42 s). Replacing the tuple pattern with a single
loop variable did not help (same errors), so the cause was the loop with `let!`
itself, not the pattern. Commit `0a4c565` removes both loops. The mismatch
body is now `expectMismatch` and the correction body is `applyCorrection`; each
is called once per case, in the same order. No case, value or assertion changed
and production code is untouched.

| Command | Exit | Result |
| --- | --- | --- |
| `dotnet build tests\Hermes.Tests\Hermes.Tests.fsproj -c Release -v q` (before) | 1 | 2 errors FS3511 |
| same (after) | 0 | 0 warnings, 0 errors, 2 m 48 s |
| `dotnet test ... --no-build -c Release --filter "FullyQualifiedName~EvidenceResolutionHttpTests"` | 0 | 29 passed of 29 |
| mutation: expected mismatch field changed, and `Ok ()` check inverted | 1 | exactly the 2 using tests failed; 27 passed |
| same mutation reverted, then `dotnet test ... --no-build -c Release -v q --filter "Platform!=Unix"` | 0 | 2171 passed of 2171, 2 m 23 s |

**Second hosted run: passed.** Run 47056690806 at `0a4c565` (probe PR #36):

| Job | Result |
| --- | --- |
| `build-and-test (windows-latest)` | passed; 2171 of 2171 tests; line coverage 85.8% (gate 75%), branch 54.5%; Playwright 61 passed; `CanonicalUiStartupTests` mixed-module cases passed |
| `build-and-test (macos-latest)` | passed; 2175 of 2175 tests (all cases); Playwright 61 passed |
| `build-tray` | passed; 254 Tray tests |
| `build-shell-windows`, `build-shell-macos` | passed |
| `publish` | skipped (runs only on pushes to `main`) |

**What this proves and does not.** It proves the H1 delta builds in Release and
passes the full hosted workflow, merged with `main` at the time of the run. It
does not run on #35's own head: the later docs commit on #35 changes no code.
When #34 merges and #35 is retargeted to `main`, the workflow will run on #35
directly. Osprey's pin `4e979e1` is still an ancestor of the head; nothing in
production code changed after it.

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
