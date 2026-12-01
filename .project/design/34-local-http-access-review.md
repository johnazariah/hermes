# 34 — Independent Review: Local HTTP Access (Design 32, PR #31)

> **Subject:** [Design 32](32-local-http-access.md) and its implementation as merged on `main` at `15cfa6e` (PR #31)
> **Issue:** #28, acceptance criterion "The authentication/bootstrap design receives explicit independent review and records its trust limits and operational recovery path."
> **Reviewed:** 2026-12-01, on Windows, by a review session that did not write the code
> **Placement:** GOVERNANCE defines no review-record directory, so this follows the precedent of [27-knowledge-plunder-review.md](27-knowledge-plunder-review.md) (`design/{NN}-{topic}.md`). Number 33 is already used on another branch (`33-windows-servicing.md`).

## Verdict

The core mechanism holds. I attacked the REST gate, the Host/Origin boundary, pairing, exchange, session use, restart and the owner pipe, and every attack failed:

- 21 protected routes × 9 bad-credential forms;
- path-normalisation tricks;
- DNS-rebinding Host forms and odd Origins;
- a 20-way exchange race, and replay;
- a pipe squat.

No secret reached logs, stdout or the database, and the published bundle carries no source maps.

One design defect is real; I exploited it end-to-end. **Pairing trusts `http://localhost:<port>` and `http://[::1]:<port>`, but the Service listens only on `127.0.0.1:<port>`.**

1. Another process, and on a shared machine that can be another local account, can listen on `[::1]:<port>`.
2. Browsers send `http://localhost:<port>` to that impostor.
3. The impostor requests a full-capability pairing. The owner's approval prompt looks exactly like a normal unlock.
4. After one `YES`, the impostor holds a bearer with `config.read`, `mutate` and `model.invoke` (finding **M1**).

The installer tells users to open `http://localhost:21741`.

**Recommendation:** fix M1, or have the owner accept it explicitly, before closing #28. Everything else is Low or Info.

The wave journal entry "2026-10-20 - Owner access contract approved" (`.project/waves/wave-v5-stabilization.md:160-162`) says independent review approved the contract. I could not confirm this, because no review record for it exists in the repository. This review reached its conclusions independently. It disagrees with that contract on the pairing origin set.

## Scope and method

**Read:**

- design 32, GOVERNANCE, `.github/workflows/ci.yml` and the Testing section of PR #31;
- the production paths that PR #31 changed in `src/Hermes.Service`, `src/Hermes.Core`, `src/Hermes.Web` and `src/Hermes.Tray`. `git diff --name-only e7758a3 15cfa6e` lists 139 paths in total, including tests.
- the MCP policy and tool code, which PR #31 did not change, because criterion 4 depends on it.

A separate security-review agent hunted for exploitable vulnerabilities in the same tree and reported nothing above Info. I relied only on what I re-checked in the code or saw in live runs.

**Built and tested, following CI:**

| Command | Result |
|---------|--------|
| `npm ci`, `npm run lint`, `npm run test:unit`, `npm run build`, `npm run test:reproducible` (in `src/Hermes.Web`) | Pass. 102/102 unit tests; the rebuild was byte-reproducible. |
| `dotnet build` of `Hermes.Core`, `Hermes.Service` and `Hermes.Tests` (`--no-restore -c Release`) | 0 warnings, 0 errors |
| `dotnet test tests/Hermes.Tests/Hermes.Tests.fsproj --no-build -c Release --filter "Platform!=Unix"` | 2,131 total: 2,128 passed, 3 failed (`CanonicalUiHostTests` ×1, `CanonicalUiStartupTests` ×2) |
| The same command, filtered to `CanonicalUiHostTests` and `CanonicalUiStartupTests` | 7/7 passed. The three failures did not reproduce in isolation; I treat them as load-dependent startup flakes (another session shared the machine), not auth defects. The 2026-12-01 journal records similar startup-test deadline failures. |

**Not run by me:**

- the Playwright suite (the authors record 61/61);
- the Tray build and its 254 unit tests (the authors record 254/254);
- the Tray native smoke;
- macOS;
- coverage.

**Live attack environment.** I ran a Release `Hermes.Service` built from this worktree:

- `HERMES_CONFIG_DIR` pointed at a disposable temp fixture, and `HERMES_PORT` was ephemeral (52225).
- `HERMES_MCP_*` and `HERMES_ALLOWED_ORIGINS` were unset.
- The config was synthetic, with Ollama off. It held a synthetic Azure key that served as a leak canary.

Probes used raw-socket Python (so headers could be duplicated or malformed), PowerShell .NET pipes and sockets, `curl` and headless Microsoft Edge. I re-ran the HTTP, MCP, pairing, restart and pipe-squat probes against a fresh instance to capture the exact results quoted here. Fixtures, processes and probe scripts were removed afterwards, and no probe script is committed.

**Confinement.** Every Service and `pair-ui` run used the fixture configuration directory. Its `config.yaml` sets an explicit `archive_dir` inside the fixture and `watch_folders: []`. The Service logs name no data path outside the fixture; the only other path, the content root, is this worktree, and nothing was written there. The owner's real archive and configuration were never opened. After a coordinator instruction late in the review, I ran no further live probes; everything after that point is static review of code and saved evidence.

**Not possible here:** a second Windows account. Every cross-account statement rests on code reading and Windows semantics. I did not try elevation or macOS.

## Acceptance criteria

### 1. Protected REST paths refuse bad credentials without state change; nothing is unprotected or misclassified — **Confirmed (REST)**

- **Startup classification.** Every endpoint, including health, DAG, MCP and static routes, must carry exactly one classification, or startup fails (`HttpAccessPolicy.fs:562-597`, registered at `ServiceAccessHost.fs:477`). The pipeline is `LocalBoundary → nosniff → routing → HTTP authority → request lifetime` (`ServiceAccessHost.fs:491-501`). Kestrel inherits no external listeners (`ServiceAccessHost.fs:479-482`).
- **Credential refusal, live.** For each of 21 `mutate` and `config.read` routes, including sync, settings, preferences, the document mutations, batch, dead letters and suggestions, nine credential forms were refused:

  | Credential form | Result |
  |-----------------|--------|
  | Absent | 401 `authentication_required` |
  | `Bearer not-a-token` | 401 `invalid_credential` |
  | Non-canonical instance segment | 401 `invalid_credential` |
  | Unknown secret on the right instance | 401 `invalid_credential` |
  | Lowercase `bearer` with an unknown secret | 401 `invalid_credential` |
  | `Basic` | 401 `invalid_authorization` |
  | Empty `Bearer` | 401 `invalid_authorization` |
  | A 2,000-character value | 401 `invalid_authorization` |
  | Duplicate `Authorization` headers | 401 `invalid_authorization` |

  401 replies carry `WWW-Authenticate: Bearer realm="Hermes"`, and credentialed 401s also carry `Cache-Control: no-store`. A canonical token for another instance gets 401 `wrong_instance`. The SHA-256 of `config.yaml` was unchanged afterwards.
- **Expired credentials** were not exercised live, because that takes 30 minutes. The domain uses monotonic deadlines, and unit tests cover expiry.
- **Path tricks, live, with no credential:**

  | Request | Result |
  |---------|--------|
  | `/API/SETTINGS`, `/api/settings/`, `/api/./settings`, `/api/x/../settings`, `/api/%73ettings`, `/api/access/../settings`, `?x=1`, absolute-form request URI | 401 |
  | `PUT /API/Settings`, `POST /api/SYNC`, `POST /api/sync/`, `/API/DOCUMENTS/1/STAR`, `/api/documents/01/star`, `/api/documents/+1/star` | 401 |
  | `//api/settings`, `/api%2Fsettings`, `/api/settings%2F`, `/api/settings;x`, `/api/settings.json` | 404 |
  | `HEAD`, `PATCH` and `TRACE /api/settings`; `POST /api/documents/1%2Fstar` | 405 |
  | `/api/settings%00` | 400 |

  None reached a handler without authority.
- **Capability split, live.** A `mutate`-only session gets 403 `insufficient_capability` on `GET /api/settings`.
- **MCP, live.**
  - Anonymous `tools/list` returns 14 read tools and no mutating tool.
  - `hermes_update_reminder` and `hermes_reclassify` are refused with "Tool is not available under this MCP capability policy", including when an HTTP-style `Bearer h1.…` header is sent.
  - A foreign Origin on `/mcp` gets 403.
- **Caveats.** Two MCP read behaviours fall outside the REST model: I2 (anonymous encoder use) and L2 (link-following reads, which predate PR #31).

### 2. No secret in persisted URLs, logs, source or published artifacts — **Confirmed server-side; browser-side by code reading only**

- **Live scan.** After pairing, exchange, session use, revocation, restart and the M1 run, I scanned every fixture file outside `bin\` (23 files):
  - the Serilog log;
  - the Service's stdout and stderr from every run;
  - `db.sqlite` with its WAL and SHM;
  - `config.yaml` and probe outputs.

  The scan looked for every verifier and bearer issued in the run and for the `h1.<22>.<43>` token shape. Zero hits.
- **Request logging.** ASP.NET's hosting diagnostics write each request's method, URL, status and content type to stdout (for example `Request starting HTTP/1.1 POST http://127.0.0.1:P/api/access/pairings - application/json 182`). URLs carry only the nonsecret `pairingId`; no headers or bodies are logged.
- **Bundle.** The published `wwwroot` has no `.map` files.
  - In `src/Hermes.Web/src`, `localStorage` holds only `hermes-theme` and `hermes-onboarded` (`useTheme.tsx:5,17`, `OnboardingPage.tsx:120-179`, `AppShell.tsx:86-94`).
  - No production code touches `sessionStorage`, IndexedDB, `history.pushState` or `innerHTML`.
  - The session and verifier live in memory in `src/api/access.ts` (`src/Hermes.Web/README.md:6-8`).
  - Playwright traces are disabled because they would persist headers (`README.md:49-50`). The browser test `tests/access.spec.ts:83` asserts that storage, cookie and URL hold no secrets; I did not run it.
- **Tray.** No verifier or bearer crosses the WebView bridge (design 32:370). Bridge messages are top-level only and limited to 8 KiB (`NativeAccessHost.cs:125-130`).
- **Not done:** inspecting a real browser profile after a real UI pairing, and inducing crash output.

### 3. Restart revokes prior access; a local read cannot mint mutation authority — **Confirmed, with M1 as a material caveat**

- **Restart, live.** I issued a bearer, stopped the Service by PID and restarted it on the same port and config. Under the new instance:
  - `GET /api/settings` with the old bearer → 401 `wrong_instance`;
  - `DELETE /api/access/session` with the old bearer → 401 `wrong_instance`;
  - anonymous `GET /api/stats` → 200.
- **Minting.** Authority is minted only by `POST …/exchange`, after an owner-validated pipe approval. That approval comes from the CLI `YES` or the Tray's owned-navigation handshake. Anonymous requests can create a pending pairing, but cannot add authority.
  - Exchange is single-use: 20 concurrent valid exchanges produced one 201 and 19 × 409 `pairing_consumed`, and replay returns 409.
  - Before approval, exchange returns 202 `pending`.
  - A wrong verifier, or the challenge sent as the verifier, gets 401 `invalid_pairing_proof`.
- **Caveat.** Mutation authority cannot be minted *without* approval. But M1 lets another local account receive the authority that the owner's ordinary approval creates.

### 4. Anonymous read-only and MCP behaviour is deliberate and documented; MCP read-only default unchanged — **Confirmed**

- **Anonymous reads.** Design 32 says anonymous reads are deliberate: lines 19-24, and the route table at 276-284. The Web README says the same: "Archive browsing, keyword search, and search-only chat remain anonymous" (`src/Hermes.Web/README.md:11`). The owner has accepted this, according to the review assignment.
- **MCP default.** `git diff --stat e7758a3 15cfa6e` shows no change to `McpAccess.fs`, `McpServer.fs` or `McpTools.fs`. `ServicePolicy.fs:25-37` keeps `HERMES_MCP_MUTATIONS` false unless it is set. Live, with no MCP variables set, mutating tools are hidden and refused, and the HTTP bearer is not MCP authority.
- **Caveat.** HTTP gates encoder calls behind `model.invoke`, but anonymous MCP semantic and hybrid search still use the encoder (I2). This matches design 32's "independent policy" for MCP (line 284), but the owner should accept it knowingly.

### 5. Trust limits and operational recovery path are recorded and true — **Partly refuted**

- **Trust limits.** They are recorded (design 32:19-24 and 85-92). One is not true in practice: design 32:21 says other OS accounts are not trusted, but the `localhost` and `[::1]` pairing origins let one receive owner authority (M1).
- **Recovery.** Before this review, recovery guidance was scattered across design 32 (lines 212-213, 309 and 376) and the Web README. Nothing covered squats, floods or a suspected bearer leak. The pipe-squat failure message names no cause (I7). The [Operational recovery path](#operational-recovery-path) section below records it; it should be linked from design 32 or the README.

## Findings

| ID | Severity | File:line | Finding | Confidence |
|----|----------|-----------|---------|------------|
| M1 | Medium | `src/Hermes.Core/LocalAccessModel.fs:236-241`; `src/Hermes.Core/LocalAccessDomain.fs:555`; `src/Hermes.Service/ServiceAccessHost.fs:482` | Pairing admits `localhost`/`[::1]` origins the Service does not own. Another local account can squat `[::1]:P` and get full owner authority from one ordinary approval. | 8/10 |
| L1 | Low | `src/Hermes.Core/LocalAccessDomain.fs:229-230` | One global budget of 30 creations per minute and 32 live pairings, shared by all callers. Any local process can keep pairing unavailable. | 9/10 |
| L2 | Low (pre-existing) | `src/Hermes.Core/McpTools.fs:120-148`; `src/Hermes.Core/Database.fs:505-529` | Anonymous MCP `hermes_read_file` follows junctions and symlinks inside the archive; the containment check is lexical. | 8/10 |
| I1 | Info | `src/Hermes.Service/ServiceAccessHost.fs:487-489` | No CSP, `frame-ancestors` or `X-Frame-Options` on the canonical UI. | 9/10 |
| I2 | Info | `src/Hermes.Service/Program.fs:96`; `src/Hermes.Core/McpServer.fs:38,507` | Anonymous MCP semantic and hybrid search use the query encoder, which HTTP gates behind `model.invoke`. | 9/10 |
| I3 | Info | `src/Hermes.Service/LocalBoundary.fs:41-45` | Boundary CORS admits ports 21741/21742 whatever port is selected. | 10/10 |
| I4 | Info | `src/Hermes.Service/HttpAccessPolicy.fs:115-123` | Pairing accepts an empty capability list; the prompt then shows a blank `Permissions:` line. | 10/10 |
| I5 | Info | `src/Hermes.Service/OwnerUiCommand.fs:466-468` | The prompt says "Type YES", but any case is accepted. | 10/10 |
| I6 | Info | `src/Hermes.Service/OwnerUiCommand.fs:450-457` | A code created by a non-browser local process with a forged Origin cannot be told apart at approval. | 9/10 |
| I7 | Info | `src/Hermes.Service/ServiceAccessHost.fs:175-196` | A pipe squat fails closed, but the only message is `OwnerControlFailed ListenerFailed`. | 9/10 |
| I8 | Info | `src/Hermes.Web/vite.config.ts:13` | The dev proxy targets `localhost:21742`, so a `[::1]` squatter would receive proxied `Authorization` headers. Dev only; not tested. | 5/10 |
| I9 | Info | `src/Hermes.Service/OwnerUiCommand.fs:459-475` | Declining at the prompt only cancels the command. The pairing stays pending and can still be approved later; the owner cannot actively deny it. | 10/10 |

No Critical or High findings.

### M1 — `localhost` and `[::1]` pairing origins are not owned by the Service

**What.** `ApiAudience.browserOrigins` admits `http://127.0.0.1:P`, `http://localhost:P` and `http://[::1]:P` as pairing origins (`LocalAccessModel.fs:236-241`, unioned into `AllowedOrigins` at `LocalAccessDomain.fs:555`). Kestrel listens only on `IPAddress.Loopback`, which is IPv4 (`ServiceAccessHost.fs:482`). So:

- Nothing stops another socket from binding `[::1]:P`.
- On this machine, `localhost` resolves to `['::1', '127.0.0.1']`, and both curl and Edge used `::1`.
- The approval prompt shows `Browser origin: http://localhost:P`, which looks legitimate.

Design 32:44-46 specifies these origins, and design 32:91-92 relies on an "exclusively bound numeric HTTP listener". But only the IPv4 address is bound.

**Who is exposed.** Users who follow the docs: `scripts/install.ps1:164` prints `Web UI: http://localhost:21741`, and the excluded MAUI shell uses `http://localhost:21741` (`src/Hermes.Shell/Services/ServiceManager.cs:19`). Not affected:

- the Tray, whose `MatchesNotice` requires `BrowserOrigin == http://127.0.0.1:P` (`OwnedNavigationAccess.cs:352-357`);
- `open-ui`, which opens the numeric audience.

**Repro (performed live, same account):**

1. Start the Service on port P.
2. From another process, bind TCP `[::1]:P` and serve an HTML page. The bind succeeds while the Service is running.
3. `curl http://localhost:P/` returns the impostor page; `curl http://127.0.0.1:P/` returns Hermes.
4. Open `http://localhost:P/` in Edge (run headless here). The impostor's script:
   - calls `GET http://127.0.0.1:P/api/access` to read `instanceId`. CORS allows this because the Origin is `http://localhost:P`.
   - calls `POST http://127.0.0.1:P/api/access/pairings` with `{version:1, instanceId, challenge: base64url(SHA-256(verifier)), requestedCapabilities:["config.read","model.invoke","mutate"]}`. Result: 201, `browserOrigin: "http://localhost:P"`.
5. The owner runs `Hermes.Service pair-ui CODE --config-dir ABS --port P` and sees:
   - `Browser origin: http://localhost:P`
   - `API audience: http://127.0.0.1:P`
   - the config key and the code
   - `Permissions: config.read, model.invoke, mutate`

   The owner types `YES` and gets `Pairing approved. Complete unlocking in the browser.`
6. The impostor's polling `POST …/pairings/{id}/exchange` (the browser sends Origin `http://localhost:P`) returns 201 with the bearer. `GET /api/settings` with that bearer returns 200 and contains the synthetic canary key from `config.yaml`. The script then revoked the token (204).

**Impact.** The attacker gets every owner capability: configuration secrets, archive and configuration mutation, and model invocation. Preconditions:

- the attacker can bind a loopback port (another local account, or any process outside a sandbox);
- the owner browses via `localhost` or `[::1]`;
- the owner approves the code shown in that tab, which is the normal unlock flow.

The bind ran as my own account, because a second account was not available. Windows does not restrict loopback port binding by account.

**Fix.** Choose one:

- Admit only `http://127.0.0.1:P` plus explicit `ExtraOrigins` as pairing and session origins (drop `localhost` and `[::1]` from `browserOrigins`).
- Or bind both `127.0.0.1:P` and `[::1]:P` exclusively, and fail closed if either bind fails.

Either way, print `http://127.0.0.1:21741` in `install.ps1`, and have `pair-ui` flag any browser origin that differs from the API audience.

### L1 — Global pairing budget allows local denial of service

**What.** `create` refuses new pairings once 30 have been created in the last minute, or once 32 are live (`LocalAccessDomain.fs:229-230`). Every caller shares both limits. Only browsers enforce Origin, so any local process can send an allowed Origin.

**Repro (live).** Four pairings had already been created in the same minute. A script then sent 40 `POST /api/access/pairings` requests with `Origin: http://127.0.0.1:P`. 26 returned 201, which reached the limit of 30, and 14 returned 429 `access_rate_limited`. The next legitimate creation also returned 429.

The separate invalid-exchange budget did not block a valid exchange:

- 125 wrong verifiers returned 93 × 401 `invalid_pairing_proof`, then 32 × 429. Earlier failures in the same minute are counted too, which is consistent with the limit of 120 per minute.
- The correct verifier then returned 201.

The 32-pairing cap is covered by unit tests, not tested live.

**Fix.** Accept it as local denial of service, or give the Tray's owned-navigation pairings their own budget and log floods. No authority is at risk.

### L2 — Anonymous MCP `hermes_read_file` follows reparse points (pre-existing)

**What.** `isPathSafe` rejects `..`, rooted paths and paths outside the lexical archive root (`McpTools.fs:120-148`). `Database.canonicalArchivePath` (`Database.fs:505-529`) is lexical as well. Neither resolves junctions or symlinks, so a reparse point inside the archive exposes its whole target to anonymous MCP callers. PR #31 did not touch this code.

**Repro (live).** I created the junction `archive\jlink → <fixture root>`, then made anonymous `tools/call hermes_read_file` calls:

| Path | Result |
|------|--------|
| `jlink/outside-canary.txt` | A file outside the archive was returned |
| `jlink\config\config.yaml` | The synthetic `config.yaml` (which is `config.read` material) was returned |
| `../…`, `..\…` | "Path traversal (..) is not allowed" |
| `C:\…`, `/…`, `\\?\C:\…`, `\\localhost\c$\…` | "Absolute paths are not allowed" |
| `%2e%2e/…`, full-width `．．/…`, `inside.txt:$DATA` | "File not found" |

**Precondition.** Someone must be able to create a reparse point inside the archive. Other accounts normally cannot write there, and ingestion writes regular files.

**Fix.** Resolve the final path and re-check containment: open a handle and use `GetFinalPathNameByHandle`, or walk `ResolveLinkTarget`. Alternatively, refuse any path that contains a reparse point.

### I1 — No framing or content policy

`GET /` sends `Cache-Control: no-store` and `X-Content-Type-Options: nosniff`, and no other security headers. A foreign page can therefore frame `http://127.0.0.1:P/`: an iframe navigation sends no Origin header, and the Host check passes.

The impact is low. A framed tab has no bearer, because sessions live in each tab's memory, and the Tray accepts only top-level messages. But nothing enforces the assumption that no hostile script runs at the canonical origin.

**Fix:** add `Content-Security-Policy: default-src 'self'; object-src 'none'; base-uri 'none'; frame-ancestors 'none'` and `X-Frame-Options: DENY`.

### I2 — Anonymous MCP uses the encoder

**Repro (live).** Anonymous `tools/call hermes_search {query:"x", mode:"semantic"}` returned `query_encoder_not_configured`. That means the call went down the encoder path without any capability check. The cause: `Program.fs:96` passes `components.Embedder` to MCP, and `McpServer.fs:507` hands it to search.

So any local caller can make the configured encoder (Ollama or Azure) do work, which HTTP prevents. This matches design 32:284.

**Fix, if wanted:** put semantic and hybrid MCP search behind an MCP capability, or record this as an accepted limit.

### I3 — Fixed 21741/21742 boundary origins

`serviceOrigins` is built from `[21741; 21742; port]` (`LocalBoundary.fs:41-45`). With the Service on 52225, `GET /api/stats` with `Origin: http://127.0.0.1:21742` or `http://localhost:21741` returned 200 and echoed `Access-Control-Allow-Origin`.

Pairing correctly refuses those origins (400 `invalid_request`). Anonymous data is already open to local callers, so nothing new is exposed.

**Fix:** build the boundary origins from the selected port only.

### I4 — Empty capability request accepted

`HttpAccessValues.capabilities` rejects more than three entries, duplicates and unsorted lists, but accepts an empty list. Live, `requestedCapabilities: []` returned 201, and the approval prompt would then show a blank `Permissions:` line. Approval grants nothing beyond anonymous access, so this is confusing rather than dangerous.

**Fix:** require at least one capability.

### I5 — Case-insensitive `YES`

`String.Equals(value, "YES", StringComparison.OrdinalIgnoreCase)` accepts `yes`.

**Fix:** use `Ordinal`, or reword the prompt.

### I6 — Approval cannot tell who created the code

A local process outside a browser can send `Origin: http://127.0.0.1:P`, create a pairing and give the owner the code. The prompt looks the same as a legitimate one. This is inherent to device-code flows.

**Mitigation:** tell owners in the UI and docs to approve only a code shown in a tab they opened themselves.

### I7 — Pipe squat fails closed with an opaque message

**Repro (live, same account):**

1. Compute the pipe name: `hmop1-` plus the first 32 hex characters of `SHA-256("hermes-owner-control-v1\n<UPPERCASED absolute config dir>\n<port>\n")` (design 32:60-68; `OwnerControlTarget.fs:45,83`).
2. Hold that name with a `NamedPipeServerStream` that allows 10 instances.
3. Start the Service.

The Service logs `Now listening on: http://127.0.0.1:P`, then `[ERR] Service host failed: OwnerControlFailed ListenerFailed`, and exits with code 1.

No authority is created and nothing falls back to an unauthenticated mode, which is correct. But the operator gets no pipe name and no hint of the cause.

**Fix:** log the pipe name and that it is already in use.

### I8 — Dev proxy targets `localhost`

`vite.config.ts:13` proxies `/api` to `http://localhost:21742`. Node may connect to `::1` first, so a `[::1]:21742` squatter would receive proxied requests, including the `Authorization` header. This affects development only and was not tested.

**Fix:** use `http://127.0.0.1:21742`.

### I9 — Declining does not deny

**Repro (live):**

1. Run `pair-ui CODE` and answer `no`. The command exits 1 with "Owner UI command failed."
2. The pairing is still pending.
3. A second `pair-ui` run with `YES` approves the same code.

This matches design 32:317 ("explicitly confirm before approving"), which promises no denial. The effect is that a suspicious pairing stays approvable for up to 180 s, and only a restart removes it.

**Fix:** make a negative answer reject the pairing over the pipe, and print "Cancelled" instead of a failure.

## Design claims vs code

| Design 32 claim | Code / live result |
|-----------------|--------------------|
| Other OS accounts are untrusted (21) | Not delivered for the `localhost`/`[::1]` pairing origins (M1) |
| Pairing admits numeric, localhost and IPv6 loopback origins (44-46) | True. This is the root of M1, because only IPv4 is bound. |
| Reject missing, null, duplicate and unlisted pairing Origins (47) | True, live. No Origin, or the other-port origins `:21741`/`:21742`, get 400 `invalid_request`. |
| Session requests permit absent Origin or exactly U (51-52) | True, live. No Origin returns 200; `localhost:P` or `:21742` against a numeric session returns 403 `session_origin_mismatch`. Exchange without the recorded Origin also returns 403. |
| Windows keeps first-instance behaviour for the one-instance pipe (89-90) | True for the same account, live: the squatted name makes the Service exit 1. The comment at `OwnerControlPipe.fs:74` ("No FirstPipeInstance") refers to the explicit option. Cross-account squatting was not tested. |
| An exclusively bound numeric HTTP listener (91-92) | True for `127.0.0.1:P`: a plain bind gets WSAEADDRINUSE (10048), `SO_REUSEADDR` gets access denied, and `SO_EXCLUSIVEADDRUSE` gets 10048. A `0.0.0.0:P` bind with `SO_REUSEADDR` succeeds; I did not test whether it receives any `127.0.0.1` traffic. `[::1]:P` is free (M1). |
| Lifetimes and caps (225-233) | The pending pairing `expiresAt` is 180 s after creation and the session `expiresAt` is 30 min after exchange; I did not wait out either expiry. A poll inside 2 s gets 429. Creations are limited to 30 per minute, live. The invalid-exchange results are consistent with 120 per minute. The 128-session cap (`LocalAccessBoundaryTests.fs:258-269`) and pairing capacity (`LocalAccessHttpTests.fs:467-476`, `access_capacity_reached`) are covered by tests that passed in my run, not live. |
| Authorization grammar (241-244) | True, live (table under criterion 1). A lowercase scheme gets as far as credential validation, as designed. |
| Never log credentials, verifiers, challenges or bodies (265-267) | True (live scan) |
| Order and framework 404/405 (292-294) | True, live |
| Before ready, return 503 `access_unavailable` (301-302) | Not observable live (the window is about 1 s). Covered by `LocalAccessHttpTests.fs:320-325`, which passed. |
| Restart revokes all authority (309) | True, live |
| MCP keeps its independent policy (284) | True; see I2 |
| A 2026-10-20 independent review approved the contract (wave journal) | No review record found in the repository; cannot confirm |

## Attacks that held

**Host header** (`GET /api/stats`):

| Result | Host values |
|--------|-------------|
| Accepted (200) | `localhost:P`, `LOCALHOST:P`, `[::1]:P`, `127.0.0.1:052225` (the leading zero is harmless) |
| 403 | a foreign host, `localhost.:P`, `127.0.0.1.:P`, no port, wrong port, `0x7f000001`, `2130706433`, `127.1`, `127.0.0.2`, `0177.0.0.1`, `[::ffff:127.0.0.1]`, missing Host (HTTP/1.0) |
| 400 | userinfo (`user@…`), duplicate Host |

**Origin header:**

- Refused with 403: `null`, a foreign origin, a trailing `/`, an uppercase scheme, `https`, a path, a missing port, `file://`, `127.0.0.2`, hex forms, duplicate headers and comma-joined values.
- Preflight from a foreign or `null` origin, or for `TRACE`, gets 403.

**Pairing creation:**

- 400 `invalid_request`: no Origin, another port's origin, `archive.read` or unknown capabilities, duplicate capabilities, an extra JSON field.
- 415: a `text/plain` body.
- 401 `wrong_instance`: a wrong instance.

**Exchange:**

- 202 while pending.
- 403 `session_origin_mismatch`: a wrong or absent Origin.
- 401 `invalid_pairing_proof`: a wrong verifier, or the challenge sent as the verifier.
- 401 `wrong_instance`: a wrong instance.
- 404 `pairing_not_found`: an unknown pairing.
- Race and replay are covered under criterion 3.

**Approval:** a wrong code exits 1 with "Owner UI command failed."

**Sessions:**

- A token used from another origin gets 403.
- Revocation returns 204. The token then gets 401 `invalid_credential`, and a repeat revocation also gets 401.

**Restart:** old bearers get 401 `wrong_instance`.

**MCP:** every traversal form is refused (L2 is the one gap), and a foreign Origin gets 403.

**Code read and confirmed:**

- Fixed-time comparison of secrets (`LocalAccessModel.fs:148,373`; `McpAccess.fs:39`).
- Secrets come from `RandomNumberGenerator` (`LocalAccessRuntime.fs:303`). Tokens carry a 43-character, 256-bit secret.
- One authority actor reads from a bounded single-reader channel (`LocalAccessRuntime.fs:91-97`), so creation, approval and exchange cannot race.
- `/api/documents/{id}/file` serves HTML, SVG and unknown types as `application/octet-stream`, with `nosniff` (`ApiServer.fs:527-536`).
- **Tray:**
  - Bridge messages must be top-level, from the current navigation and at most 8 KiB (`NativeAccessHost.cs:125-130`; `OwnedNavigationAccess.cs:359-364`).
  - Approval requires the exact notice, the canonical origin and exactly the UI capabilities (`OwnedNavigationAccess.cs:352-357`).
  - Navigation away from `http://127.0.0.1:P` is cancelled and handed to an opener that allows only `http` and `https` without userinfo (`ExternalBrowser.cs:33-34,60-74`).

## Residual risk the owner must accept explicitly

1. **Anonymous archive reads.** Any local process or account can read the whole archive over HTTP and MCP. Already accepted.
2. **Bearers can be replayed** for up to 30 minutes, with no proof of possession. They also work without an Origin header, so any process that obtains one can use it (design 32:236).
3. **Code phishing.** A local process can present a legitimate-looking code (I6). The defence is the owner's habit of approving only codes shown in a tab they opened.
4. **Software running as the owner is out of scope.** It can approve pairings over the pipe and read browser memory (design 32:22-23).
5. **Local denial of service.** Port squats, pipe squats and creation floods (L1, I7) can block access but cannot grant it. Cross-account pipe squatting was not tested.
6. **`HERMES_ALLOWED_ORIGINS` entries become pairing origins.** Any configured origin on a port Hermes does not own can be squatted the same way as M1.
7. **Anonymous MCP encoder work** (I2).
8. **`config.read` returns configuration secrets in plaintext** to any approved session.
9. **Revocation stops new work only.** It does not roll back accepted sync or reflow work (design 32:308).
10. **Until M1 is fixed,** browsing Hermes via `localhost` or `[::1]` on a machine shared with other accounts can hand full authority to another account.

## Operational recovery path

| Situation | Action |
|-----------|--------|
| Suspected leaked bearer or unwanted approval | Lock the tab (`DELETE /api/access/session` with that bearer), or restart the Service. A restart revokes every session and pending pairing (verified live). Then re-pair with **Unlock Hermes** and `pair-ui`, or let the Tray re-pair. |
| You declined a code you did not recognise | Restart the Service, because declining does not deny the pairing (I9). |
| Session expired (30 min), or a successful exchange reply was lost | Start a new pairing; a consumed grant cannot be resurrected (design 32:212-213). |
| Creating a pairing returns 429 `access_rate_limited` or `access_capacity_reached` | Wait 60 s for the rate window, or up to 180 s for pending pairings to expire, or restart the Service. If it keeps happening, find the flooding process (`Get-NetTCPConnection -RemotePort <port>`) and stop it. |
| The Service exits with `OwnerControlFailed ListenerFailed` | Another process holds the owner pipe for this config directory and port. List `[System.IO.Directory]::GetFiles('\\.\pipe\')`, look for `hmop1-…`, and stop the holder or choose another port. Hermes never falls back to unauthenticated control. |
| The Service cannot bind its port | `Get-NetTCPConnection -LocalPort <port> -State Listen` shows the owner. Stop it, or change `HERMES_PORT`. |
| `http://localhost:<port>` shows something unexpected | Use only `http://127.0.0.1:<port>`. `Get-NetTCPConnection -LocalAddress ::1 -LocalPort <port> -State Listen` shows any squatter. If you approved anything from that tab, restart the Service. |
| The Tray shows unpaired or expired | Choose **Reconnect** (design 32:376). A restart the Tray supervises creates a new instance, which re-pairs through the owned handshake. |

## Not proven by this review

- Cross-account behaviour under a real second Windows account: the M1 bind, pipe squatting, and the pipe's refusal of foreign SIDs.
- macOS; elevated versus unelevated contexts.
- Live checks of the pre-ready 503 window, real 180-second and 30-minute expiry, pairing capacity and the 128-session cap. HTTP and unit tests cover these and passed.
- Real browser storage and history after a real UI pairing; crash-dump contents.
- The Playwright suite, the Tray tests and the native smoke. I did not re-run these; they rest on the authors' recorded runs.
