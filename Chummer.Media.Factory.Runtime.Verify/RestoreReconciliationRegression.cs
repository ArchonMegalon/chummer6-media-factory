using System.Text.Json;
using Chummer.Media.Contracts;
using Chummer.Run.AI.Services.Assets;
using Chummer.Run.Contracts.Observability;

internal static class RestoreReconciliationRegression
{
    private const string RecoveryRequired = "media-render-asset-recovery-required";
    private const string CompletionRecoveryRequired = "media-render-completion-recovery-required";
    private const string LocallyClosedUnknownOutcome = "media-render-locally-closed-outcome-and-billing-unknown";
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(10);

    public static async Task RunAsync()
    {
        await ValidAssetAndRepeatedRestoreAsync();
        await ExpiryUsesReusedAssetAgeAsync();
        await MissingAssetRequiresRecoveryAsync();
        await PersistentRetentionAndReleaseAsync();
        await UncertaintySurvivesAgeAndRestoreAsync();
        await UnfinishedCompletionRecoveryAsync();
        await UnknownOutcomeClosureSurvivesRestoresAsync();
        await UnknownOutcomeClosureRejectsMismatchesAsync();
        await CompletionRecoveryRejectsMismatchesAsync();
        await CompletionRecoveryPreservesLifecycleAsync();
        await OldExpiryCannotEvictReplacementAsync();
        Console.WriteLine("restore reconciliation regressions ok (11 groups; synthetic assets and clock only)");
    }

    private static async Task ValidAssetAndRepeatedRestoreAsync()
    {
        var clock = new Clock();
        var lane = new Lane(clock);
        var first = await SucceedAsync(lane);
        var originalAsset = lane.Assets.Inspect(first.AssetId!)!;
        for (var restore = 0; restore < 3; restore++)
        {
            clock.Advance(TimeSpan.FromMinutes(2));
            lane = Restore(Backup(lane), clock);
            var status = lane.Jobs.Get(first.JobId)!;
            var replay = await lane.Jobs.EnqueueAsync(Request());
            Check(status.State == MediaRenderJobState.Succeeded && status.AssetUrl == first.AssetUrl &&
                replay.JobId == first.JobId && replay.State == MediaRenderJobState.Succeeded,
                "A present, nonexpired restored asset must support query and same-job replay.");
            Check(lane.Assets.Inspect(first.AssetId!)!.ExpiresAtUtc == originalAsset.ExpiresAtUtc &&
                lane.Jobs.ExportBackup().Jobs.Single().CompletedAtUtc == first.CompletedAtUtc &&
                lane.Store.Dispatches == 0, "Repeated restore must preserve expiry/completion anchors without dispatch.");
        }

        clock.Advance(TimeSpan.FromMinutes(4)); // Original asset TTL, not last restore + TTL.
        Check(lane.Jobs.List().Single().State == MediaRenderJobState.Expired &&
            lane.Jobs.Get(first.JobId)!.AssetUrl is null, "Time passing must expire a restored asset and job at the original deadline.");
        Check(lane.Jobs.GetMediaPipelineProjection().Idempotency.TrackedKeys == 0,
            "Confirmed expiry must release its reservation.");
    }

    private static async Task ExpiryUsesReusedAssetAgeAsync()
    {
        var clock = new Clock();
        var lane = new Lane(clock);
        var oldAsset = await lane.Assets.StoreAsync("test", "payload", "synthetic-restore",
            new AssetLifecyclePolicy(Ttl, false, 4096));
        clock.Advance(TimeSpan.FromMinutes(9));
        var first = await SucceedAsync(lane);
        Check(first.AssetId == oldAsset.AssetId, "Fixture must reuse an asset older than the job.");
        var backup = Backup(lane);
        clock.Advance(TimeSpan.FromMinutes(2));
        lane = Restore(backup, clock);
        var status = lane.Jobs.Get(first.JobId)!;
        Check(status.State == MediaRenderJobState.Expired && status.AssetUrl is null &&
            status.RetentionState == AssetRetentionState.Expired && lane.Assets.Resolve(oldAsset.AssetId) is null,
            "An aged backup must not renew a reused asset from job completion or restore time.");
        Check(lane.Store.Dispatches == 0 && lane.Jobs.ExportBackup().Jobs.Single().State == MediaRenderJobState.Expired,
            "Restore and export must reconcile expiry without dispatch.");

        var replacement = await SucceedAsync(lane);
        Check(replacement.JobId != first.JobId && replacement.AssetId != first.AssetId && lane.Store.Dispatches == 1,
            "An explicit enqueue after confirmed expiry may allocate one replacement.");
        Check((await lane.Jobs.EnqueueAsync(Request())).JobId == replacement.JobId && lane.Store.Dispatches == 1,
            "The replacement must deduplicate normally.");
        Check(lane.Jobs.Get(first.JobId)!.State == MediaRenderJobState.Expired,
            "Old expiry must remain inspectable after replacement.");
    }

    private static async Task MissingAssetRequiresRecoveryAsync()
    {
        var clock = new Clock();
        var original = new Lane(clock);
        var first = await SucceedAsync(original);
        var backup = Backup(original);
        var missing = backup with { Assets = backup.Assets with { Assets = Array.Empty<AssetLifecycleBackupAsset>() } };
        var lane = Restore(missing, clock);
        await CheckRecoveryAsync(lane, first.JobId);
        Check(lane.Jobs.List().Single().State == MediaRenderJobState.Failed &&
            lane.Jobs.GetMediaPipelineProjection().Observability.SucceededCount == 0,
            "List and pipeline projection must not report phantom success.");
        await ExpectConflictAsync(() => lane.Jobs.EnqueueAsync(Request() with { Payload = "different" }));

        lane = Restore(Backup(lane), clock);
        await CheckRecoveryAsync(lane, first.JobId);
        lane.Assets.RestoreBackup(backup.Assets);
        var recovered = await lane.Jobs.EnqueueAsync(Request());
        Check(recovered.JobId == first.JobId && recovered.State == MediaRenderJobState.Succeeded &&
            recovered.AssetUrl == first.AssetUrl && recovered.Error is null && lane.Store.Dispatches == 0,
            "Restoring the original usable asset must recover the same job without dispatch.");

        lane = Restore(missing, clock);
        clock.Advance(TimeSpan.FromDays(2));
        lane = Restore(Backup(lane), clock);
        await CheckRecoveryAsync(lane, first.JobId);
        // Missing metadata cannot prove expiry: retention may have changed. Only
        // restoring the actual aged asset supplies a confirmed expiry tombstone.
        lane.Assets.RestoreBackup(backup.Assets);
        Check(lane.Jobs.Get(first.JobId)!.State == MediaRenderJobState.Expired && lane.Store.Dispatches == 0,
            "Recovering an expired asset must expire, never resurrect, its job.");

        foreach (var legacyFlag in new bool?[] { null, false })
        {
            var noId = missing with { Jobs = missing.Jobs with
            {
                Jobs = missing.Jobs.Jobs.Select(row => row with { AssetId = null, DispatchStarted = legacyFlag }).ToArray()
            } };
            lane = Restore(noId, clock);
            await CheckRecoveryAsync(lane, first.JobId);
        }
    }

    private static async Task PersistentRetentionAndReleaseAsync()
    {
        foreach (var retention in new[] { "persist", "pin", "approval", "long-term" })
        {
            var clock = new Clock();
            var lane = new Lane(clock);
            var request = Request() with { RequiresApproval = retention == "approval", PersistOnApproval = retention == "approval" };
            var first = await SucceedAsync(lane, request);
            if (retention == "persist") await lane.Assets.ApplyLifecycleAsync(first.AssetId!, new(Persist: true));
            if (retention == "pin") await lane.Assets.ApplyLifecycleAsync(first.AssetId!, new(Pin: true));
            if (retention == "approval") await lane.Assets.ApplyLifecycleAsync(first.AssetId!, new(ApprovalState: AssetApprovalState.Approved));
            var backup = Backup(lane);
            if (retention == "long-term")
            {
                backup = backup with
                {
                    Assets = backup.Assets with { Assets = backup.Assets.Assets.Select(row => row with
                    {
                        Policy = row.Policy with { LongTermCache = true },
                        RetentionState = AssetRetentionState.Persisted, StorageClass = AssetStorageClass.LongTermObjectStorage
                    }).ToArray() },
                    Jobs = backup.Jobs with { Jobs = backup.Jobs.Jobs.Select(row => row with
                        { Policy = row.Policy with { LongTermCache = true } }).ToArray() }
                };
            }
            clock.Advance(TimeSpan.FromDays(1));
            lane = Restore(backup, clock);
            Check(lane.Jobs.Get(first.JobId)!.State == MediaRenderJobState.Succeeded && lane.Store.Dispatches == 0,
                $"Actual {retention} retention must outlive the job's cache TTL.");
            lane = Restore(Backup(lane), clock);
            Check(lane.Jobs.Get(first.JobId)!.State == MediaRenderJobState.Succeeded,
                $"Repeated restore must preserve {retention} retention.");

            // A missing durable asset is still recoverable after the cache TTL.
            lane.Assets.RestoreBackup(backup.Assets with { Assets = Array.Empty<AssetLifecycleBackupAsset>() });
            Check(lane.Jobs.Get(first.JobId) is { State: MediaRenderJobState.Failed, Error: RecoveryRequired },
                "Durable-retention metadata in a job is no substitute for its actual asset.");
            lane.Assets.RestoreBackup(backup.Assets);
            Check(lane.Jobs.Get(first.JobId)!.State == MediaRenderJobState.Succeeded && lane.Store.Dispatches == 0,
                "Recovering durable assets must clear only the asset-recovery failure.");

            if (retention == "long-term") continue; // Policy persistence has no manual release.
            await lane.Assets.ApplyLifecycleAsync(first.AssetId!, retention switch
            {
                "persist" => new(Persist: false),
                "pin" => new(Pin: false),
                _ => new AssetLifecycleMutationRequest(ApprovalState: AssetApprovalState.Rejected)
            });
            Check(lane.Jobs.Get(first.JobId)!.State == MediaRenderJobState.Expired &&
                lane.Jobs.GetMediaPipelineProjection().Idempotency.TrackedKeys == 0,
                "Releasing persistence/pinning must use original asset age and release known-expired keys.");
        }
    }

    private static async Task UncertaintySurvivesAgeAndRestoreAsync()
    {
        var clock = new Clock();
        var original = new Lane(clock);
        var first = await SucceedAsync(original);
        var backup = Backup(original);
        clock.Advance(TimeSpan.FromDays(2));
        foreach (var state in new[] { MediaRenderJobState.Failed, MediaRenderJobState.Running, MediaRenderJobState.Queued })
        foreach (var dispatchFlag in new bool?[] { true, null })
        {
            var uncertain = backup with { Jobs = backup.Jobs with
            {
                Jobs = backup.Jobs.Jobs.Select(row => row with
                    { State = state, Error = "synthetic uncertain dispatch", DispatchStarted = dispatchFlag }).ToArray()
            } };
            var lane = Restore(uncertain, clock);
            lane = Restore(Backup(lane), clock);
            var replay = await lane.Jobs.EnqueueAsync(Request());
            Check(replay.JobId == first.JobId && replay.State == state &&
                replay.Error == "synthetic uncertain dispatch" && lane.Store.Dispatches == 0,
                "Asset age/expiry and restore must not clear an unresolved dispatch fence or restart restored intake.");
            await ExpectConflictAsync(() => lane.Jobs.EnqueueAsync(Request() with { Payload = "different" }));
        }
    }

    private static async Task UnfinishedCompletionRecoveryAsync()
    {
        foreach (var state in new[] { MediaRenderJobState.Queued, MediaRenderJobState.Running })
        foreach (var dispatch in new bool?[] { false, null, true })
        {
            var clock = new Clock();
            var original = new Lane(clock);
            var first = await SucceedAsync(original);
            var completion = Backup(original);
            // A stale pre-dispatch snapshot is compatible with a later real completion.
            // Its false flag must never be treated as permission to dispatch again.
            var snapshot = Unfinished(completion, state, dispatch);
            if (dispatch is null)
            {
                var legacy = JsonSerializer.SerializeToNode(snapshot)!;
                legacy["Jobs"]!["Jobs"]![0]!.AsObject().Remove("DispatchStarted");
                legacy["Jobs"]!["Jobs"]![0]!.AsObject().Remove("UnknownOutcomeClosure");
                snapshot = legacy.Deserialize<MediaFactoryRuntimeBackupPackage>()!;
            }
            var lane = Restore(snapshot, clock);
            for (var round = 0; round < 3; round++)
            {
                var status = lane.Jobs.Get(first.JobId)!;
                var replay = await lane.Jobs.EnqueueAsync(Request());
                Check(status.State == state && status.Error == CompletionRecoveryRequired &&
                    status.AssetUrl is null && replay.JobId == first.JobId && replay.State == state &&
                    lane.Jobs.List().Single().Error == CompletionRecoveryRequired &&
                    lane.Jobs.GetMediaPipelineProjection().Idempotency.TrackedKeys == 1,
                    "Restored unfinished rows must expose recovery need and freeze the original reservation.");
                await ExpectConflictAsync(() => lane.Jobs.EnqueueAsync(Request() with { Payload = "different" }));
                var exported = Backup(lane);
                Check(exported.Jobs.Jobs.Single().DispatchStarted == dispatch &&
                    exported.Jobs.Jobs.Single().CompletedAtUtc is null && lane.Store.Dispatches == 0,
                    "False, missing and true evidence must round-trip distinctly without completion or dispatch.");
                lane = Restore(exported, clock);
            }

            ExpectRecoveryRejected(lane, () => lane.Jobs.ReconcileRestoredCompletion(first.JobId, Request().OwnerId, snapshot));
            ExpectRecoveryRejected(lane, () => lane.Jobs.ReconcileRestoredCompletion(first.JobId, Request().OwnerId, completion));
            lane.Assets.RestoreBackup(completion.Assets);
            clock.Advance(TimeSpan.FromMinutes(2));
            // Reads and enqueue cannot use a matching asset alone as completion authority.
            Check(lane.Jobs.Get(first.JobId)!.State == state &&
                (await lane.Jobs.EnqueueAsync(Request())).State == state && lane.Store.Dispatches == 0,
                "Only explicit completion reconciliation may resolve an unfinished snapshot.");
            var before = lane.Jobs.ExportBackup();
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var recovered = lane.Jobs.ReconcileRestoredCompletion(first.JobId, Request().OwnerId, completion);
                var exported = lane.Jobs.ExportBackup();
                Check(recovered.State == MediaRenderJobState.Succeeded && recovered.Error is null &&
                    recovered.JobId == first.JobId && recovered.AssetId == first.AssetId && recovered.AssetUrl == first.AssetUrl &&
                    recovered.CompletedAtUtc == first.CompletedAtUtc && recovered.StartedAtUtc == first.StartedAtUtc &&
                    exported.Jobs.Single().DispatchStarted == true && exported.EnqueueCount == before.EnqueueCount &&
                    exported.DedupeReuseCount == before.DedupeReuseCount &&
                    lane.Jobs.GetMediaPipelineProjection().Idempotency.TrackedKeys == 1 && lane.Store.Dispatches == 0,
                    "Repeated explicit recovery must accept only original completion, without accounting or key changes.");
                Check(lane.Assets.Inspect(first.AssetId!)!.ExpiresAtUtc == first.CreatedAtUtc + Ttl,
                    "Completion reconciliation must preserve the original expiry deadline.");
                lane = Restore(Backup(lane), clock);
            }
            Check((await lane.Jobs.EnqueueAsync(Request())).JobId == first.JobId && lane.Store.Dispatches == 0,
                "A reconciled completion must retain ordinary same-job deduplication.");
            clock.Advance(Ttl);
            var expired = lane.Jobs.ReconcileRestoredCompletion(first.JobId, Request().OwnerId, completion);
            Check(expired.State == MediaRenderJobState.Expired && expired.AssetUrl is null && lane.Store.Dispatches == 0 &&
                lane.Jobs.GetMediaPipelineProjection().Idempotency.TrackedKeys == 0,
                "Repeated recovery cannot resurrect an asset beyond its original expiry.");
        }
    }

    private static async Task UnknownOutcomeClosureSurvivesRestoresAsync()
    {
        foreach (var state in new[] { MediaRenderJobState.Queued, MediaRenderJobState.Running })
        foreach (var dispatch in new bool?[] { false, null, true })
        {
            var clock = new Clock();
            // Model a charge outside the snapshot: later storage completed once,
            // even though the only recovered job evidence may say dispatch=false.
            var syntheticCharges = 0;
            Action charge = () => syntheticCharges++;
            var original = new Lane(clock, charge);
            var first = await SucceedAsync(original);
            var completion = Backup(original);
            var lane = Restore(Unfinished(completion, state, dispatch), clock, charge);
            var evidence = lane.Jobs.ExportBackup().Jobs.Single();
            var assetsBefore = JsonSerializer.Serialize(lane.Assets.ExportBackup());
            var closed = lane.Jobs.CloseRestoredUnknownOutcome(first.JobId, Request().OwnerId,
                "synthetic-operator/case-1", "Completion evidence unavailable; possible charge remains unresolved.");
            var receipt = lane.Jobs.ExportBackup().Jobs.Single().UnknownOutcomeClosure;
            Check(closed.State == MediaRenderJobState.Failed && closed.Error == LocallyClosedUnknownOutcome &&
                closed.CompletedAtUtc is null && closed.AssetId is null && closed.AssetUrl is null &&
                receipt is not null && receipt.ClosedAtUtc == clock.GetUtcNow(),
                "Local closure must be explicit, auditable and separate from any provider or billing outcome.");

            // Two serial restorations of the closure, including JSON round trips.
            for (var round = 0; round < 2; round++)
            {
                clock.Advance(TimeSpan.FromDays(2));
                lane = Restore(Backup(lane), clock, charge);
                var beforeRepeat = JsonSerializer.Serialize(Backup(lane));
                var repeated = lane.Jobs.CloseRestoredUnknownOutcome(first.JobId, Request().OwnerId,
                    "synthetic-operator/case-1", "Completion evidence unavailable; possible charge remains unresolved.");
                Check(repeated == closed && JsonSerializer.Serialize(Backup(lane)) == beforeRepeat,
                    "Repeating local closure must retain the original audit receipt and all accounting.");
                var replay = await lane.Jobs.EnqueueAsync(Request());
                var row = lane.Jobs.ExportBackup().Jobs.Single();
                var projection = lane.Jobs.GetMediaPipelineProjection();
                Check(replay == closed && lane.Jobs.Get(first.JobId) == closed && lane.Jobs.List().Single() == closed &&
                    row.UnknownOutcomeClosure == receipt && (row with { UnknownOutcomeClosure = null }) == evidence &&
                    projection.Observability.ActiveCount == 0 && projection.Observability.FailedCount == 1 &&
                    projection.Idempotency.TrackedKeys == 1 && lane.Jobs.ExportBackup().EnqueueCount == 1 &&
                    lane.Store.Dispatches == 0 && syntheticCharges == 1 &&
                    JsonSerializer.Serialize(lane.Assets.ExportBackup()) == assetsBefore,
                    "Closure, age, replay and two restores must preserve identity/evidence and prevent a duplicate charge.");
                await ExpectConflictAsync(() => lane.Jobs.EnqueueAsync(Request() with { Payload = "different" }));
            }

            // Local closure cannot replace completion evidence or original bytes.
            ExpectRecoveryRejected(lane, () => lane.Jobs.ReconcileRestoredCompletion(first.JobId, Request().OwnerId, completion));
            lane.Assets.RestoreBackup(completion.Assets);
            var recovered = lane.Jobs.ReconcileRestoredCompletion(first.JobId, Request().OwnerId, completion);
            Check(recovered.State == MediaRenderJobState.Expired && recovered.AssetId == first.AssetId &&
                recovered.CompletedAtUtc == first.CompletedAtUtc && recovered.AssetUrl is null &&
                lane.Jobs.ExportBackup().Jobs.Single().UnknownOutcomeClosure == receipt &&
                syntheticCharges == 1 && lane.Store.Dispatches == 0,
                "Later authoritative recovery must retain closure history and original expiry without charging again.");
        }
    }

    private static async Task UnknownOutcomeClosureRejectsMismatchesAsync()
    {
        var clock = new Clock();
        var original = new Lane(clock);
        var first = await SucceedAsync(original);
        var completion = Backup(original);
        ExpectRecoveryRejected(original, () => original.Jobs.CloseRestoredUnknownOutcome(first.JobId, Request().OwnerId, "operator", "reason"));
        var lane = Restore(Unfinished(completion, MediaRenderJobState.Queued, false), clock);
        foreach (var owner in new string?[] { null, "SYNTHETIC-OWNER", "another-owner" })
            ExpectRecoveryRejected(lane, () => lane.Jobs.CloseRestoredUnknownOutcome(first.JobId, owner, "operator", "reason"));
        foreach (var id in new[] { "missing-job", first.JobId.ToUpperInvariant() })
            ExpectRecoveryRejected(lane, () => lane.Jobs.CloseRestoredUnknownOutcome(id, Request().OwnerId, "operator", "reason"));
        foreach (var (operatorReference, reason) in new[]
        {
            (" ", "reason"), ("operator", " "), (new string('x', 129), "reason"), ("operator", new string('x', 513))
        })
            ExpectRecoveryRejected(lane, () => lane.Jobs.CloseRestoredUnknownOutcome(first.JobId, Request().OwnerId, operatorReference, reason));
        lane.Jobs.CloseRestoredUnknownOutcome(first.JobId, Request().OwnerId, "operator", "reason");
        var closed = lane.Jobs.ExportBackup();
        var originalJob = closed.Jobs.Single();
        var receipt = originalJob.UnknownOutcomeClosure!;
        foreach (var invalid in new[]
        {
            receipt with { JobId = "other" }, receipt with { OwnerId = "other" },
            receipt with { DeduplicationKey = "other" }, receipt with { RequestFingerprint = "other" },
            receipt with { OperatorReference = "" }, receipt with { Reason = " " }, receipt with { ClosedAtUtc = default }
        })
        {
            ExpectRecoveryRejected(lane, () => lane.Jobs.RestoreBackup(closed with
                { Jobs = new[] { originalJob with { UnknownOutcomeClosure = invalid } } }));
        }
        ExpectRecoveryRejected(lane, () => lane.Jobs.CloseRestoredUnknownOutcome(first.JobId, Request().OwnerId, "another-operator", "reason"));
        ExpectRecoveryRejected(lane, () => lane.Jobs.CloseRestoredUnknownOutcome(first.JobId, Request().OwnerId, "operator", "replacement-reason"));
        foreach (var state in new[] { MediaRenderJobState.Succeeded, MediaRenderJobState.Failed, MediaRenderJobState.Expired })
        {
            lane = Restore(completion with { Jobs = completion.Jobs with
                { Jobs = completion.Jobs.Jobs.Select(job => job with { State = state }).ToArray() } }, clock);
            ExpectRecoveryRejected(lane, () => lane.Jobs.CloseRestoredUnknownOutcome(first.JobId, Request().OwnerId, "operator", "reason"));
        }
    }

    private static async Task CompletionRecoveryRejectsMismatchesAsync()
    {
        var clock = new Clock();
        var original = new Lane(clock);
        var first = await SucceedAsync(original);
        var completion = Backup(original);
        ExpectRecoveryRejected(original, () => original.Jobs.ReconcileRestoredCompletion(first.JobId, Request().OwnerId, completion));
        var lane = Restore(Unfinished(completion, MediaRenderJobState.Running, false), clock);
        lane.Jobs.CloseRestoredUnknownOutcome(first.JobId, Request().OwnerId, "operator", "No completion evidence yet.");
        lane.Assets.RestoreBackup(completion.Assets);
        ExpectRecoveryRejected(lane, () => lane.Jobs.ReconcileRestoredCompletion(first.JobId, "SYNTHETIC-OWNER", completion));
        ExpectRecoveryRejected(lane, () => lane.Jobs.ReconcileRestoredCompletion(first.JobId, null, completion));
        ExpectRecoveryRejected(lane, () => lane.Jobs.ReconcileRestoredCompletion(first.JobId.ToUpperInvariant(), Request().OwnerId, completion));
        var finished = completion.Jobs.Jobs.Single();
        foreach (var mismatch in new[]
        {
            finished with { OwnerId = "SYNTHETIC-OWNER" },
            finished with { JobId = "another-job" },
            finished with { DeduplicationKey = "another-key" },
            finished with { Payload = "different" },
            finished with { Category = "different" },
            finished with { Source = "different" },
            finished with { Policy = finished.Policy with { CacheTtl = Ttl + Ttl } },
            finished with { JobType = MediaRenderJobType.DocumentPdf },
            finished with { CreatedAtUtc = finished.CreatedAtUtc.AddTicks(-1) },
            finished with { StartedAtUtc = null },
            finished with { CompletedAtUtc = null },
            finished with { State = MediaRenderJobState.Running },
            finished with { DispatchStarted = false },
            finished with { AssetId = "another-asset" }
        })
        {
            var proof = completion with { Jobs = completion.Jobs with { Jobs = new[] { mismatch } } };
            ExpectRecoveryRejected(lane, () => lane.Jobs.ReconcileRestoredCompletion(first.JobId, Request().OwnerId, proof));
        }
        var wrongContract = completion with { ContractFamily = "unsupported" };
        ExpectRecoveryRejected(lane, () => lane.Jobs.ReconcileRestoredCompletion(first.JobId, Request().OwnerId, wrongContract));
        var asset = completion.Assets.Assets.Single();
        var wrongContent = completion with { Assets = completion.Assets with { Assets = new[] { asset with { Content = "different" } } } };
        ExpectRecoveryRejected(lane, () => lane.Jobs.ReconcileRestoredCompletion(first.JobId, Request().OwnerId, wrongContent));
        foreach (var mismatch in new[]
        {
            asset with { Content = "different" },
            asset with { AssetId = "replacement-asset" },
            asset with { CreatedAtUtc = asset.CreatedAtUtc.AddMinutes(1) },
            asset with { Version = "replacement-version" },
            asset with { Policy = asset.Policy with { CacheTtl = Ttl + Ttl } },
            asset with { Url = "" },
            asset with { Url = "/asset-store/unrelated" },
            asset with { StorageKey = asset.StorageKey + "-unrelated" },
            asset with { StorageKey = "" }
        })
        {
            lane.Assets.RestoreBackup(completion.Assets with { Assets = new[] { mismatch } });
            ExpectRecoveryRejected(lane, () => lane.Jobs.ReconcileRestoredCompletion(first.JobId, Request().OwnerId, completion));
        }
        lane.Assets.RestoreBackup(completion.Assets);
        var knownAssetSnapshot = Unfinished(completion, MediaRenderJobState.Running, true);
        lane.Jobs.RestoreBackup(knownAssetSnapshot.Jobs with
        {
            Jobs = knownAssetSnapshot.Jobs.Jobs.Select(job => job with { AssetId = "another-original-asset" }).ToArray()
        });
        ExpectRecoveryRejected(lane, () => lane.Jobs.ReconcileRestoredCompletion(first.JobId, Request().OwnerId, completion));
        Check(lane.Store.Dispatches == 0, "Rejected recovery must never dispatch.");
    }

    private static async Task CompletionRecoveryPreservesLifecycleAsync()
    {
        foreach (var lifecycle in new[] { "pending", "approve", "reject", "pin", "persist", "expired" })
        {
            var clock = new Clock();
            var original = new Lane(clock);
            var request = Request() with { RequiresApproval = true, PersistOnApproval = true };
            var first = await SucceedAsync(original, request);
            var completion = Backup(original);
            var lane = Restore(Unfinished(completion, MediaRenderJobState.Running, null), clock);
            lane.Jobs.CloseRestoredUnknownOutcome(first.JobId, request.OwnerId, "operator", "No completion evidence yet.");
            lane.Assets.RestoreBackup(completion.Assets);
            if (lifecycle == "approve") await lane.Assets.ApplyLifecycleAsync(first.AssetId!, new(ApprovalState: AssetApprovalState.Approved));
            if (lifecycle == "reject") await lane.Assets.ApplyLifecycleAsync(first.AssetId!, new(ApprovalState: AssetApprovalState.Rejected));
            if (lifecycle == "pin") await lane.Assets.ApplyLifecycleAsync(first.AssetId!, new(Pin: true, ApprovalState: AssetApprovalState.Approved));
            if (lifecycle == "persist") await lane.Assets.ApplyLifecycleAsync(first.AssetId!, new(Persist: true, ApprovalState: AssetApprovalState.Approved));
            if (lifecycle is "approve" or "pin" or "persist" or "expired") clock.Advance(TimeSpan.FromDays(2));
            var current = lane.Assets.Inspect(first.AssetId!)!;
            var assetsBefore = JsonSerializer.Serialize(lane.Assets.ExportBackup());
            var recovered = lane.Jobs.ReconcileRestoredCompletion(first.JobId, request.OwnerId, completion);
            Check(recovered.State == (lifecycle == "expired" ? MediaRenderJobState.Expired : MediaRenderJobState.Succeeded) &&
                recovered.ApprovalState == current.ApprovalState && recovered.RetentionState == current.RetentionState &&
                recovered.StorageClass == current.StorageClass && recovered.CompletedAtUtc == first.CompletedAtUtc &&
                JsonSerializer.Serialize(lane.Assets.ExportBackup()) == assetsBefore && lane.Store.Dispatches == 0,
                "Recovery must preserve current approval, persistence, rejection, pinning and original expiry without asset writes.");
            var again = lane.Jobs.ReconcileRestoredCompletion(first.JobId, request.OwnerId, completion);
            Check(again == recovered && lane.Store.Dispatches == 0, "Lifecycle-aware completion recovery must be idempotent.");
        }
    }

    private static MediaFactoryRuntimeBackupPackage Unfinished(MediaFactoryRuntimeBackupPackage completion,
        MediaRenderJobState state, bool? dispatch) => completion with
    {
        Assets = completion.Assets with { Assets = Array.Empty<AssetLifecycleBackupAsset>() },
        Jobs = completion.Jobs with
        {
            Jobs = completion.Jobs.Jobs.Select(job => job with
            {
                State = state, DispatchStarted = dispatch, AssetId = null, Error = null, CompletedAtUtc = null,
                StartedAtUtc = state == MediaRenderJobState.Queued ? null : job.StartedAtUtc
            }).ToArray()
        }
    };

    private static void ExpectRecoveryRejected(Lane lane, Action recover)
    {
        var before = JsonSerializer.Serialize(Backup(lane));
        var dispatches = lane.Store.Dispatches;
        try { recover(); }
        catch (InvalidOperationException)
        {
            Check(JsonSerializer.Serialize(Backup(lane)) == before && lane.Store.Dispatches == dispatches,
                "Invalid completion authority must leave all backup state and reservations unchanged.");
            return;
        }
        throw new InvalidOperationException("Mismatched or incomplete recovery authority must be rejected.");
    }

    private static async Task OldExpiryCannotEvictReplacementAsync()
    {
        var clock = new Clock();
        var assets = new AssetLifecycleService(clock);
        var policy = new AssetLifecyclePolicy(Ttl, false, 4096);
        var old = await assets.StoreAsync("test", "payload", policy: policy);
        var oldBackup = assets.ExportBackup().Assets.Single();
        clock.Advance(Ttl);
        var fresh = await assets.StoreAsync("test", "payload", policy: policy);
        var backup = assets.ExportBackup();
        var freshBackup = backup.Assets.Single(row => row.AssetId == fresh.AssetId);
        // Order deliberately puts an unswept old row after its current replacement.
        assets.RestoreBackup(backup with { Assets = new[] { freshBackup, oldBackup } });
        Check(assets.Inspect(old.AssetId) is { RetentionState: AssetRetentionState.Expired } &&
            (await assets.StoreAsync("test", "payload", policy: policy)).AssetId == fresh.AssetId,
            "Reconciling an older expired row must not evict a current cache reservation.");
    }

    private static async Task CheckRecoveryAsync(Lane lane, string jobId)
    {
        var status = lane.Jobs.Get(jobId)!;
        var replay = await lane.Jobs.EnqueueAsync(Request());
        Check(status is { State: MediaRenderJobState.Failed, Error: RecoveryRequired, AssetUrl: null } &&
            replay.JobId == jobId && replay.State == MediaRenderJobState.Failed && replay.AssetUrl is null &&
            lane.Store.Dispatches == 0 && lane.Jobs.GetMediaPipelineProjection().Idempotency.TrackedKeys == 1 &&
            lane.Jobs.ExportBackup().Jobs.Single().DispatchStarted == true,
            "Missing assets must report recovery-required, retaining the same fenced job without dispatch.");
    }

    private static async Task<MediaRenderJobStatus> SucceedAsync(Lane lane, MediaRenderJobEnqueueRequest? request = null)
    {
        var result = await lane.Jobs.EnqueueAsync(request ?? Request());
        Check(result.State == MediaRenderJobState.Succeeded && !string.IsNullOrWhiteSpace(result.AssetUrl),
            "Synthetic setup must finish storage synchronously with a usable asset.");
        return result;
    }

    private static MediaRenderJobEnqueueRequest Request() => new(MediaRenderJobType.DocumentPreviewImage,
        "restore:key", "test", "payload", "synthetic-restore", Ttl, 4096, OwnerId: "synthetic-owner");
    private static MediaFactoryRuntimeBackupPackage Backup(Lane lane) =>
        JsonSerializer.Deserialize<MediaFactoryRuntimeBackupPackage>(JsonSerializer.Serialize(
            MediaFactoryRuntimeBackup.Export(lane.Store, lane.Jobs)))!;
    private static Lane Restore(MediaFactoryRuntimeBackupPackage backup, Clock clock, Action? onDispatch = null)
    {
        var lane = new Lane(clock, onDispatch);
        MediaFactoryRuntimeBackup.Restore(lane.Store, lane.Jobs, backup);
        return lane;
    }
    private static async Task ExpectConflictAsync(Func<Task<MediaRenderJobStatus>> action)
    {
        try { await action(); }
        catch (MediaRenderJobConflictException) { return; }
        throw new InvalidOperationException("A retained reservation must reject a conflicting request.");
    }
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan duration) => _now += duration;
    }
    private sealed class Lane
    {
        public AssetLifecycleService Assets { get; }
        public CountingAssets Store { get; }
        public MediaRenderJobService Jobs { get; }
        public Lane(Clock clock, Action? onDispatch = null)
        {
            Assets = new AssetLifecycleService(clock);
            Store = new CountingAssets(Assets, onDispatch);
            Jobs = new MediaRenderJobService(Store, clock);
        }
    }
    private sealed class CountingAssets(AssetLifecycleService inner, Action? onDispatch = null) : IAssetLifecycleService
    {
        public int Dispatches { get; private set; }
        public Task<AssetRenderResult> StoreAsync(string category, string content, string? source = null,
            AssetLifecyclePolicy? policy = null, CancellationToken cancellationToken = default)
        {
            Dispatches++;
            onDispatch?.Invoke();
            return inner.StoreAsync(category, content, source, policy, cancellationToken);
        }
        public AssetCatalogItem? Resolve(string assetId) => inner.Resolve(assetId);
        public AssetCatalogItem? Inspect(string assetId) => inner.Inspect(assetId);
        public IReadOnlyList<AssetCatalogItem> List() => inner.List();
        public Task<AssetCatalogItem?> ApplyLifecycleAsync(string assetId, AssetLifecycleMutationRequest request,
            CancellationToken cancellationToken = default) => inner.ApplyLifecycleAsync(assetId, request, cancellationToken);
        public AssetLifecycleSweepResult SweepExpired(DateTimeOffset? utcNow = null) => inner.SweepExpired(utcNow);
        public PipelineProjection GetApprovalPipelineProjection() => inner.GetApprovalPipelineProjection();
        public AssetLifecycleBackupPackage ExportBackup() => inner.ExportBackup();
        public void RestoreBackup(AssetLifecycleBackupPackage backup) => inner.RestoreBackup(backup);
    }
}
