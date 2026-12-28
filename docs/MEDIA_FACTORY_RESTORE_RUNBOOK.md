# Media Factory Restore Runbook

Purpose: keep the media-factory share of `F1` explicit and runnable.

This runbook is the operator-facing proof path for asset storage state, retention behavior, replay-safe render dedupe, and restore continuity after media execution left `chummer6-hub`.

## Scope

This drill covers:

- asset-lifecycle backup and restore continuity
- render-job backup and restore continuity
- replay-safe lifecycle mutation counters
- replay-safe render-job dedupe counters
- retention sweep behavior after restore
- pinned long-term asset continuity after restore

It does not claim ownership of:

- session/campaign truth
- narrative generation policy
- cross-provider routing policy outside render execution

## Canonical backup contract

- backup contract family: `media_factory_state_backup_v1`
- owner runtime: `Chummer.Media.Factory.Runtime`
- verification runner: `Chummer.Media.Factory.Runtime.Verify`

## Drill commands

Run from the repo root:

```bash
bash scripts/ai/verify.sh
dotnet run --project /docker/fleet/repos/chummer-media-factory/Chummer.Media.Factory.Runtime.Verify/Chummer.Media.Factory.Runtime.Verify.csproj
```

The verification runner must prove:

- pinned approval assets survive backup and restore
- long-term storage posture survives backup and restore
- replay-safe lifecycle mutation counts survive backup and restore
- replay-safe render dedupe counts survive backup and restore
- retention sweep still expires cache-only assets after restore
- expired jobs remain inspectable and age out correctly after restore
- repeated restores retain original asset expiry; pinned/persisted assets use their actual retention state
- a missing asset reports `Failed` with `media-render-asset-recovery-required` and retains its deduplication reservation
- restoring that original nonexpired asset recovers the same job without dispatch; confirmed expiry releases the key for an explicit new enqueue
- the backup package still reports `media_factory_state_backup_v1`

`RestoreReconciliationRegression` runs these cases with synthetic asset backups and an advancing local clock, including older reused assets, release of persistence/pins and uncertain-dispatch fences. It makes no provider calls and does not establish remote blob durability or production disaster-recovery acceptance.

## Restored jobs without completion evidence

An unfinished restored job retains its exact job ID, owner, request and deduplication reservation. Even `DispatchStarted=false` only describes the snapshot: rendering and charging may have happened after export. Time passing, matching asset bytes alone, or an operator assertion cannot prove completion, non-dispatch or non-billing.

Use the trusted recovery-operator host, with intake quiesced and the existing backup/restore authorization. These runtime methods are not public intake endpoints; the host must authorize the operator and bind the audit reference to that operator's case. Do not edit backup evidence, clear reservations, change owner/key to bypass a fence, or repeat uncertain work.

1. Retain the original backup and job/owner identity. If independently recovered authoritative completion evidence exists, restore its original asset through the existing asset recovery lane, then call `ReconcileRestoredCompletion(jobId, ownerId, authoritativeCompletion)`. Existing request, timestamps, asset identity/content/location and lifecycle checks still apply. The method does not render or charge.
2. If completion evidence is unavailable, an operator may call `CloseRestoredUnknownOutcome(jobId, ownerId, operatorReference, reason)` for a restored queued/running job. Use a nonsecret audit reference (1–128 characters) and reason (1–512 characters), both nonblank. This records a single immutable local closure receipt. Exact repeats are idempotent; another reference or reason cannot overwrite it.
3. Confirm `Get`, `List` and same-request enqueue return the original job as `Failed` with `media-render-locally-closed-outcome-and-billing-unknown`, no invented completion time and no success URL. The pipeline no longer counts it as active; its reservation remains held. This is local administrative closure only. The provider outcome remains unknown; billing remains unknown and may include a charge. It supplies no basis for a refund, redispatch or new job under another key.
4. Export and retain the updated backup. `UnknownOutcomeClosure` holds the reference, reason and closure timestamp separately from the original execution evidence. The backup row deliberately retains its original unfinished state, dispatch flag, completion/asset fields and error. In particular, changing it to `Failed` with a false dispatch flag would wrongly permit replay. Check the operator status through the service, not by interpreting the raw backup state as active work. Verify the closure and fence after two serial restores before accepting the procedure in the controlled verification lane.
5. If authoritative completion evidence later becomes available, use step 1 on the same job. Local closure does not weaken any completion or asset check. Original retention and expiry still apply, and the historical closure receipt stays in backups. Billing reconciliation remains separate and requires authoritative billing evidence through its existing owner; this runtime performs no charge, refund or billing settlement during closure or recovery.

Keep the latest backup for rollback. Older readers can omit the additive closure field and fall back to a frozen unfinished job; they cannot interpret that omission as permission to resend. Rolling back to a snapshot before closure may lose the local receipt, but must retain the unfinished dispatch fence. This in-memory service still has no cross-process or crash-durable execution fence.

The focused regressions cover queued/running jobs with false, absent and true dispatch evidence, local closure followed by two JSON backup/restores, duplicate intake, conflicting requests, identity/audit rejection and later evidence recovery. A shared synthetic charge counter models one charge after a stale snapshot and asserts that closure, restore and replay add none. It is not a provider billing test.

## Restore acceptance

The media-factory side of `F1` is healthy when:

- the restore drill preserves at least one pinned long-term asset without source-local fallback
- approval and media pipeline projections still show replay counters after restore
- cache-only assets still expire under retention sweep after restore
- render-job dedupe does not forget prior replay-safe reuse after restore
- the restore runner completes through `Chummer.Media.Factory.Runtime.Verify`

If any of these conditions fail, the media-factory share of `F1` is not closed.
