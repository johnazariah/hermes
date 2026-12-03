# S1 freshness and TOCTOU contract (2026-12-03)

Bounded contract investigation. Osprey's final S1 report lists "a Hermes lease or
other contract change to close the window" between a Hermes check and the ledger
commit as an owner blocker. This note says what Hermes actually guarantees, shows
it with synthetic tests, and says what Osprey must do. No lease, tool or
architecture change was made. S2 was not started. All data is synthetic.

Branch `johnazariah-hermes-h1-producer-fixture-harness`. The contract text is in
[design 13, "Freshness and race contract"](../design/13-document-feed-and-consumers.md#freshness-and-race-contract).

## Answer

**S1 can truthfully ship check-time freshness plus frozen evidence with a documented
race.** On Osprey's own WS3.4, WS3.8 and WS2 text, no existing S1 MUST needs a lease.
That holds only if Osprey does follow-up items 1 to 4 and 6 below. The race itself is
not solved; it is documented. Whether the owner accepts it is the owner's decision
and stays open.

## What a successful resolve guarantees, and for how long

At one instant inside the call (under the same per-document publication fence as
`hermes_get_comprehension`): the archive id matched, the document had a current
verified publication, its generation and both digests were the supplied ones, the
source bytes on disk hashed to the stored digest, and source, publication and
effective metadata did not change during the read. After the reply: nothing.
There is no token, lease, expiry or snapshot, and the tool is read-only. The reply
carries no timestamp. The consumer's `checkedAt` is its own clock at check completion:
an observation time, not a Hermes-issued validity instant (the verified instant is
inside the call, so at or before it). "Fresh at last check" is not "current at
ledger commit".

## How changes show up

Pinned by tests in `EvidenceResolutionHttpTests` (15 cases, all passing).

| Change after the check | Next resolve of the same tuple | Ready feed |
| --- | --- | --- |
| Republication, even byte-identical | `mismatch`, permanent. Identical content differs on `publication_generation` alone | New row, later sequence |
| Metadata-only correction | **`resolved`**, same tuple, **different `effectiveMetadata`** | Nothing |
| Withdrawal (recomprehend) | `not_available` / `comprehension_outputs_not_current`, then `mismatch` after replacement | Row vanishes on replay from zero; no event on an advanced cursor |
| Source deleted or altered | `not_available` / `source_or_publication_unavailable`; recovers if the same bytes return | Nothing |
| Embedding-only reflow | `resolved`, tuple and feed unchanged | Unchanged |

The ready feed is not a change stream. A superseded tuple does not come back, provided
the archive was not restored or rebound: a publication is write-once per
`(document, generation)` (`stage_publications` primary key with `ON CONFLICT DO
NOTHING`) and the only generation writers add one. A restore from an older database
backup voids that (design 13, open question 7).

## What a second resolve can and cannot do

Two resolves of the same tuple, one before and one after the ledger commit, are two
check-time observations. Each is true only inside its own call. The order of any
mutation relative to the commit is unknown.

- **They disagree** (`mismatch`, different `effectiveMetadata`, or `not_available`):
  something changed between the two checks. It may have changed before the commit or
  after it and before the second check. This does **not** show the ledger committed
  against stale evidence.
- **They agree** (both `resolved`, same metadata): that is all it shows. It does not
  show uninterrupted source availability or unchanged metadata. The source can vanish
  and return, and metadata can change and revert, between two matching observations.
- A post-check detects a changed observation. It never proves atomic freshness and
  never prevents the race. It is an optional diagnostic, not an S1 requirement. A
  failed second call is "post-check incomplete".
- One narrower inference, publication identity only, and only if the archive was not
  restored or rebound: a superseded tuple does not come back, so two `resolved` replies
  mean that publication was not superseded and replaced in between. It says nothing
  about source or metadata continuity.

A lease would not close the race either: it can expire between check and commit, a
user can still edit the source, and a real close needs a fencing token that the ledger
enforces, which is a distributed transaction outside Osprey's WS2.

## Osprey follow-up (read-only review; nothing was edited in Osprey)

1. **Compare `effectiveMetadata`.** `HermesEvidence.interpretResolve` returns bare
   `Resolved` and ignores the reply's `effectiveMetadata`, although staging already
   stores `effectiveMetadataSnapshot` and `metadataSnapshotHash`
   (`collector/core_staging.py`). A metadata-only correction therefore passes every
   check. Carry the metadata through `Resolved`, hash it the way staging does, and
   treat a difference as changed evidence: hold as needs-attention (WS3.4).
2. **Label checks "verified current as of `checkedAt`".** Never "current". Hermes
   returns no timestamp; `checkedAt` is Osprey's clock at check completion, an
   observation time and not a Hermes-issued validity instant.
3. **Record the evidence of each check**: tuple, method, `checkedAt`, outcome with
   status and code, and returned metadata, for approval, post and export.
4. **Separate transient from verdict.** `not_available` is all one `Unverifiable`
   today. Only `comprehension_changed_during_read` is a retry. Other codes are a
   hold, never a pass.
5. **Optional diagnostic, not an S1 contract:** a post-commit re-resolve, recorded
   as `observations-agree`, `observations-differ` (hold and reconcile; ordering
   against the commit unknown) or `post-check-incomplete`. Never call it atomic or
   proof of staleness or freshness.
6. **Revalidate at export** (WS3.4) and on recovery (WS2.2). Never read ready-feed
   silence as "unchanged" (WS3.8).
7. **Reword the final report.** The blocker becomes "owner accepts the documented
   race for S1; H3 observability stays for S2". The race stays unresolved.

## Decisions left open

- **Owner**: accept the race for S1 (recommended), or require change observability
  first (design 13, open question 8).
- **S2 (H3)**: option 1 (`evidenceVersion`) or option 2 (change journal). Option 3 (lease)
  is not recommended. Options and their crash, restart and expiry behaviour are in
  design 13.
- Historical resolution of superseded references, and archive clone or restore
  detection (open questions 6 and 7).

## Evidence

All commands run from the worktree root on Windows x64.

```powershell
dotnet test tests\Hermes.Tests\Hermes.Tests.fsproj --filter "FullyQualifiedName~EvidenceResolutionHttpTests"
# exit 0, Passed 15, Failed 0 (11 existing + 4 new)

dotnet test tests\Hermes.Tests\Hermes.Tests.fsproj --no-build --filter "FullyQualifiedName~EvidenceResolutionHttpTests|FullyQualifiedName~ReadyDocumentsHttpTests|FullyQualifiedName~McpTests|FullyQualifiedName~PersistedReadRaceHttpTests|FullyQualifiedName~ComprehensionProvenanceTests|FullyQualifiedName~ReembedReadHttpTests"
# exit 0, Passed 144, Failed 0, Skipped 0
```

No Hermes source changed; only tests and docs. The first run failed in two of the new
cases on test setup (the seed helper completes stages before it publishes, so the
document is not in the feed until its completion is re-recorded); fixed in the test,
not in Hermes.
