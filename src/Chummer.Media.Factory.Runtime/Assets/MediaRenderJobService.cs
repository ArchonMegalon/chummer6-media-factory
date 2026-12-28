using Chummer.Media.Contracts;
using Chummer.Run.Contracts.Observability;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;

namespace Chummer.Run.AI.Services.Assets;

public interface IMediaRenderJobService
{
    Task<MediaRenderJobStatus> EnqueueAsync(
        MediaRenderJobEnqueueRequest request,
        CancellationToken cancellationToken = default);

    MediaRenderJobStatus? Get(string jobId);
    IReadOnlyList<MediaRenderJobStatus> List();
    PipelineProjection GetMediaPipelineProjection();
    MediaRenderJobBackupPackage ExportBackup();
    void RestoreBackup(MediaRenderJobBackupPackage backup);
    MediaRenderJobStatus ReconcileRestoredCompletion(string jobId, string? ownerId,
        MediaFactoryRuntimeBackupPackage authoritativeCompletion);
    MediaRenderJobStatus CloseRestoredUnknownOutcome(string jobId, string? ownerId,
        string operatorReference, string reason);
}

/// <summary>
/// Instance-local job reservations. Hosts must share one instance per intake lane.
/// This store has no cross-process uniqueness or crash-durable dispatch fence; it
/// must not be used to claim multi-process exactly-once provider execution.
/// </summary>
public sealed class MediaRenderJobService : IMediaRenderJobService
{
    // Failed remains a terminal state for existing consumers. This specific error
    // distinguishes asset recovery from an uncertain provider failure; neither may
    // redispatch. Only recovering the original asset can clear this failure.
    private const string AssetRecoveryRequired = "media-render-asset-recovery-required";
    private const string CompletionRecoveryRequired = "media-render-completion-recovery-required";
    private const string LocallyClosedUnknownOutcome = "media-render-locally-closed-outcome-and-billing-unknown";

    private sealed class MediaRenderJobRow
    {
        public required string JobId { get; init; }
        public required MediaRenderJobType JobType { get; init; }
        public required string DeduplicationKey { get; init; }
        public string? OwnerId { get; init; }
        public required string RequestFingerprint { get; init; }
        public bool? DispatchStarted { get; set; } = false;
        public bool Restored { get; init; }
        public MediaRenderJobUnknownOutcomeClosure? UnknownOutcomeClosure { get; set; }
        public required string Category { get; init; }
        public required string Payload { get; init; }
        public required string Source { get; init; }
        public required AssetLifecyclePolicy Policy { get; init; }
        public required DateTimeOffset CreatedAtUtc { get; init; }
        public DateTimeOffset? StartedAtUtc { get; set; }
        public DateTimeOffset? CompletedAtUtc { get; set; }
        public string? AssetId { get; set; }
        public string? Error { get; set; }
        public MediaRenderJobState State { get; set; }
    }

    private readonly ConcurrentDictionary<string, MediaRenderJobRow> _jobs = new(StringComparer.OrdinalIgnoreCase);
    private readonly record struct ReservationKey(string? OwnerId, string Key);

    // Only accessed under _sync. A row reference is the reservation ownership token,
    // including when a backup reuses a job ID while an old continuation is in flight.
    private readonly Dictionary<ReservationKey, MediaRenderJobRow> _reservations = new();
    private readonly ConcurrentQueue<PipelineDeadLetterEntry> _deadLetters = new();
    private readonly IAssetLifecycleService _assetLifecycle;
    private readonly TimeProvider _timeProvider;
    private readonly object _sync = new();
    private long _enqueueCount;
    private long _dedupeReuseCount;

    public MediaRenderJobService(IAssetLifecycleService assetLifecycle) : this(assetLifecycle, TimeProvider.System)
    {
    }

    public MediaRenderJobService(IAssetLifecycleService assetLifecycle, TimeProvider timeProvider)
    {
        _assetLifecycle = assetLifecycle;
        _timeProvider = timeProvider;
    }

    public Task<MediaRenderJobStatus> EnqueueAsync(
        MediaRenderJobEnqueueRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalizedRequest = Normalize(request);

        var policy = BuildPolicy(normalizedRequest);
        var fingerprint = BuildRequestFingerprint(normalizedRequest.JobType, normalizedRequest.Category,
            normalizedRequest.Payload, normalizedRequest.Source, policy);
        MediaRenderJobRow row;
        lock (_sync)
        {
            var key = BuildReservationKey(normalizedRequest.OwnerId, normalizedRequest.DeduplicationKey);
            if (TryGetReusableJob(key, out var existing))
            {
                if (!string.Equals(existing.RequestFingerprint, fingerprint, StringComparison.Ordinal))
                {
                    EnqueueDeadLetter(existing.JobId, "deduplication-request-conflict", fingerprint);
                    throw new MediaRenderJobConflictException(existing.JobId);
                }

                Interlocked.Increment(ref _dedupeReuseCount);
                return Task.FromResult(ToStatus(existing));
            }

            row = new MediaRenderJobRow
            {
                JobId = $"job_{Guid.NewGuid():N}",
                JobType = normalizedRequest.JobType,
                DeduplicationKey = normalizedRequest.DeduplicationKey,
                OwnerId = normalizedRequest.OwnerId,
                RequestFingerprint = fingerprint,
                Category = normalizedRequest.Category,
                Payload = normalizedRequest.Payload,
                Source = normalizedRequest.Source,
                Policy = policy,
                CreatedAtUtc = _timeProvider.GetUtcNow(),
                State = MediaRenderJobState.Queued
            };

            _jobs[row.JobId] = row;
            _reservations.Add(key, row);
            Interlocked.Increment(ref _enqueueCount);
        }

        _ = ProcessAsync(row);

        return Task.FromResult(ToStatus(row));
    }

    public MediaRenderJobStatus? Get(string jobId)
    {
        if (string.IsNullOrWhiteSpace(jobId) || !_jobs.TryGetValue(jobId, out var row))
        {
            return null;
        }

        return ToStatus(row);
    }

    public IReadOnlyList<MediaRenderJobStatus> List() =>
        _jobs.Values
            .OrderByDescending(static row => row.CreatedAtUtc)
            .Select(ToStatus)
            .ToArray();

    public PipelineProjection GetMediaPipelineProjection()
    {
        lock (_sync)
        {
            var queued = 0;
            var running = 0;
            var succeeded = 0;
            var failed = 0;
            var expired = 0;
            foreach (var row in _jobs.Values)
            {
                ReconcileAsset(row);
                switch (VisibleState(row))
                {
                    case MediaRenderJobState.Queued:
                        queued++;
                        break;
                    case MediaRenderJobState.Running:
                        running++;
                        break;
                    case MediaRenderJobState.Succeeded:
                        succeeded++;
                        break;
                    case MediaRenderJobState.Failed:
                        failed++;
                        break;
                    case MediaRenderJobState.Expired:
                        expired++;
                        break;
                }
            }

            return new PipelineProjection(
                Pipeline: "media",
                Observability: new PipelineObservabilityProjection(
                    ProcessedCount: ToInt(_enqueueCount),
                    ActiveCount: queued + running,
                    SucceededCount: succeeded,
                    FailedCount: failed,
                    DuplicateCount: ToInt(_dedupeReuseCount),
                    IgnoredCount: expired),
                Idempotency: new PipelineIdempotencyProjection(
                    TrackedKeys: _reservations.Count,
                    ReplayCount: ToInt(_dedupeReuseCount),
                    LastReplayAtUtc: null),
                Cost: new PipelineCostProjection(
                    EstimatedUsd: 0,
                    BudgetUnitsConsumed: 0),
                DeadLetter: new PipelineDeadLetterProjection(
                    Count: _deadLetters.Count,
                    Recent: _deadLetters.Take(25).ToArray()));
        }
    }

    public MediaRenderJobBackupPackage ExportBackup()
    {
        lock (_sync)
        {
            foreach (var row in _jobs.Values)
            {
                ReconcileAsset(row);
            }

            return new MediaRenderJobBackupPackage(
                ContractFamily: MediaFactoryRuntimeBackup.ContractFamily,
                Jobs: _jobs.Values
                    .OrderBy(static row => row.JobId, StringComparer.OrdinalIgnoreCase)
                    .Select(static row => new MediaRenderJobBackupRow(
                        JobId: row.JobId,
                        JobType: row.JobType,
                        DeduplicationKey: row.DeduplicationKey,
                        Category: row.Category,
                        Payload: row.Payload,
                        Source: row.Source,
                        Policy: row.Policy,
                        CreatedAtUtc: row.CreatedAtUtc,
                        StartedAtUtc: row.StartedAtUtc,
                        CompletedAtUtc: row.CompletedAtUtc,
                        AssetId: row.AssetId,
                        Error: row.Error,
                        State: row.State,
                        OwnerId: row.OwnerId,
                        DispatchStarted: row.DispatchStarted,
                        UnknownOutcomeClosure: row.UnknownOutcomeClosure))
                    .ToArray(),
                EnqueueCount: _enqueueCount,
                DedupeReuseCount: _dedupeReuseCount,
                DeadLetters: _deadLetters.ToArray());
        }
    }

    public void RestoreBackup(MediaRenderJobBackupPackage backup)
    {
        ArgumentNullException.ThrowIfNull(backup);
        if (!string.Equals(backup.ContractFamily, MediaFactoryRuntimeBackup.ContractFamily, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Unsupported media-job backup contract family '{backup.ContractFamily}'.");
        }

        lock (_sync)
        {
            var restoredJobs = new Dictionary<string, MediaRenderJobRow>(StringComparer.OrdinalIgnoreCase);
            var restoredReservations = new Dictionary<ReservationKey, MediaRenderJobRow>();
            foreach (var job in backup.Jobs)
            {
                var restored = new MediaRenderJobRow
                {
                    JobId = job.JobId,
                    JobType = job.JobType,
                    DeduplicationKey = job.DeduplicationKey,
                    OwnerId = NormalizeOwner(job.OwnerId),
                    RequestFingerprint = BuildRequestFingerprint(job.JobType, job.Category, job.Payload, job.Source, job.Policy),
                    // Preserve absent, false and true evidence. Even explicit false in
                    // an unfinished snapshot cannot rule out dispatch after its export.
                    DispatchStarted = job.State == MediaRenderJobState.Succeeded ||
                        (job.State == MediaRenderJobState.Failed && job.Error == AssetRecoveryRequired)
                        ? true : job.DispatchStarted,
                    Restored = true,
                    UnknownOutcomeClosure = job.UnknownOutcomeClosure,
                    Category = job.Category,
                    Payload = job.Payload,
                    Source = job.Source,
                    Policy = job.Policy,
                    CreatedAtUtc = job.CreatedAtUtc,
                    StartedAtUtc = job.StartedAtUtc,
                    CompletedAtUtc = job.CompletedAtUtc,
                    AssetId = job.AssetId,
                    // Keep any recorded failure detail; otherwise expose the frozen
                    // intake through the existing status error without inventing a state.
                    Error = (job.State is MediaRenderJobState.Queued or MediaRenderJobState.Running) &&
                        string.IsNullOrWhiteSpace(job.Error) ? CompletionRecoveryRequired : job.Error,
                    State = job.State
                };
                if (restored.UnknownOutcomeClosure is { } closure &&
                    (closure.JobId != restored.JobId || closure.OwnerId != restored.OwnerId ||
                     closure.DeduplicationKey != restored.DeduplicationKey || closure.RequestFingerprint != restored.RequestFingerprint ||
                     closure.ClosedAtUtc == default || !ValidClosureDetails(closure.OperatorReference, closure.Reason)))
                {
                    throw new InvalidOperationException("The local closure receipt does not match the restored job.");
                }
                restoredJobs.Add(restored.JobId, restored);
                if (restored.State != MediaRenderJobState.Expired &&
                    (restored.State != MediaRenderJobState.Failed || restored.DispatchStarted != false))
                {
                    if (!restoredReservations.TryAdd(BuildReservationKey(restored.OwnerId, restored.DeduplicationKey), restored))
                    {
                        throw new InvalidOperationException("Backup contains duplicate active owner-scoped reservations.");
                    }
                }
            }

            // Validate all reservations before replacing live state.
            _jobs.Clear();
            _reservations.Clear();
            foreach (var (id, row) in restoredJobs)
            {
                _jobs[id] = row;
            }
            foreach (var (key, row) in restoredReservations)
            {
                _reservations.Add(key, row);
            }
            foreach (var row in restoredJobs.Values)
            {
                ReconcileAsset(row);
            }
            while (_deadLetters.TryDequeue(out _))
            {
            }

            foreach (var deadLetter in backup.DeadLetters)
            {
                _deadLetters.Enqueue(deadLetter);
            }

            Interlocked.Exchange(ref _enqueueCount, backup.EnqueueCount);
            Interlocked.Exchange(ref _dedupeReuseCount, backup.DedupeReuseCount);
        }
    }

    /// <summary>
    /// Trusted recovery-operator seam, like RestoreBackup. Close local waiting only;
    /// provider outcome and billing remain unknown, including a possible charge.
    /// The host must authorize the operator and bind the audit reference. No request
    /// evidence, reservation, asset, completion timestamp or accounting is changed.
    /// </summary>
    public MediaRenderJobStatus CloseRestoredUnknownOutcome(string jobId, string? ownerId,
        string operatorReference, string reason)
    {
        if (!ValidClosureDetails(operatorReference, reason))
        {
            throw new InvalidOperationException("Local closure requires a bounded operator reference and reason.");
        }

        lock (_sync)
        {
            if (!_jobs.TryGetValue(jobId, out var row) || !row.Restored ||
                !string.Equals(row.JobId, jobId, StringComparison.Ordinal) ||
                !string.Equals(row.OwnerId, ownerId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Local closure requires the exact restored job and owner.");
            }

            if (row.UnknownOutcomeClosure is { } closure)
            {
                if (closure.OperatorReference != operatorReference || closure.Reason != reason)
                {
                    throw new InvalidOperationException("The original local closure receipt cannot be replaced.");
                }
                return ToStatus(row);
            }

            if (row.State is not (MediaRenderJobState.Queued or MediaRenderJobState.Running) || !OwnsReservation(row))
            {
                throw new InvalidOperationException("Only a reserved restored unfinished job can be closed locally.");
            }

            row.UnknownOutcomeClosure = new(row.JobId, row.OwnerId, row.DeduplicationKey,
                row.RequestFingerprint, operatorReference, reason, _timeProvider.GetUtcNow());
            return ToStatus(row);
        }
    }

    /// <summary>
    /// Recovery-operator seam, with the same trusted-backup boundary as RestoreBackup.
    /// Supply an independently recovered authoritative completion backup, never a
    /// caller-authored success assertion. Restore its original asset through the asset
    /// recovery lane first. This only reconciles metadata; it never authorizes dispatch.
    /// </summary>
    public MediaRenderJobStatus ReconcileRestoredCompletion(string jobId, string? ownerId,
        MediaFactoryRuntimeBackupPackage authoritativeCompletion)
    {
        ArgumentNullException.ThrowIfNull(authoritativeCompletion);
        if (authoritativeCompletion.ContractFamily != MediaFactoryRuntimeBackup.ContractFamily ||
            authoritativeCompletion.Jobs.ContractFamily != MediaFactoryRuntimeBackup.ContractFamily ||
            authoritativeCompletion.Assets.ContractFamily != MediaFactoryRuntimeBackup.ContractFamily)
        {
            throw new InvalidOperationException("Unsupported completion backup contract family.");
        }

        lock (_sync)
        {
            if (!_jobs.TryGetValue(jobId, out var row) || !row.Restored ||
                !string.Equals(row.JobId, jobId, StringComparison.Ordinal) ||
                !string.Equals(row.OwnerId, ownerId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Completion recovery requires the exact restored job and owner.");
            }

            var completed = authoritativeCompletion.Jobs.Jobs.SingleOrDefault(job =>
                string.Equals(job.JobId, row.JobId, StringComparison.Ordinal));
            if (completed is null || completed.State != MediaRenderJobState.Succeeded ||
                completed.DispatchStarted is false || completed.Error is not null || completed.CompletedAtUtc is null ||
                completed.StartedAtUtc is null || completed.StartedAtUtc < completed.CreatedAtUtc ||
                completed.CompletedAtUtc < completed.StartedAtUtc ||
                !string.Equals(completed.OwnerId, row.OwnerId, StringComparison.Ordinal) ||
                !string.Equals(completed.DeduplicationKey, row.DeduplicationKey, StringComparison.Ordinal) ||
                completed.CreatedAtUtc != row.CreatedAtUtc ||
                (row.StartedAtUtc is not null && completed.StartedAtUtc != row.StartedAtUtc) ||
                BuildRequestFingerprint(completed.JobType, completed.Category, completed.Payload,
                    completed.Source, completed.Policy) != row.RequestFingerprint ||
                string.IsNullOrWhiteSpace(completed.AssetId) ||
                (row.AssetId is not null && row.AssetId != completed.AssetId))
            {
                throw new InvalidOperationException("Completion backup does not match the reserved render request.");
            }

            var unfinished = row.State is MediaRenderJobState.Queued or MediaRenderJobState.Running;
            var sameCompletion = row.AssetId == completed.AssetId && row.CompletedAtUtc == completed.CompletedAtUtc &&
                (row.State is MediaRenderJobState.Succeeded or MediaRenderJobState.Expired ||
                    (row.State == MediaRenderJobState.Failed && row.Error == AssetRecoveryRequired));
            if (unfinished ? !OwnsReservation(row) : !sameCompletion)
            {
                throw new InvalidOperationException("The restored job is not awaiting this completion.");
            }

            var original = authoritativeCompletion.Assets.Assets.SingleOrDefault(asset => asset.AssetId == completed.AssetId);
            var recovered = _assetLifecycle.ExportBackup().Assets.SingleOrDefault(asset => asset.AssetId == completed.AssetId);
            if (original is null || recovered is null ||
                original.Category != row.Category.Trim() || original.Source != row.Source.Trim() ||
                original.Content != row.Payload || original.Policy != row.Policy ||
                recovered.Category != original.Category || recovered.Source != original.Source ||
                recovered.Content != original.Content || recovered.Policy != original.Policy ||
                recovered.CreatedAtUtc != original.CreatedAtUtc || recovered.Version != original.Version ||
                recovered.CacheKey != original.CacheKey ||
                !AssetLifecycleService.HasExpectedLocation(original) || !AssetLifecycleService.HasExpectedLocation(recovered))
            {
                throw new InvalidOperationException("Completion recovery requires the matching original asset to be restored.");
            }

            if (unfinished)
            {
                row.StartedAtUtc = completed.StartedAtUtc;
                row.CompletedAtUtc = completed.CompletedAtUtc;
                row.AssetId = completed.AssetId;
                row.DispatchStarted = true;
                row.State = completed.State;
                row.Error = null;
            }

            // Current asset lifecycle and original expiry remain authoritative. Do not
            // restore stale lifecycle metadata or reset any accounting/reservation here.
            return ToStatus(row);
        }
    }

    private async Task ProcessAsync(MediaRenderJobRow row)
    {
        try
        {
            lock (_sync)
            {
                if (row.State != MediaRenderJobState.Queued || !OwnsReservation(row))
                {
                    return;
                }

                row.State = MediaRenderJobState.Running;
                row.StartedAtUtc = _timeProvider.GetUtcNow();
            }

            var payloadBytes = Encoding.UTF8.GetByteCount(row.Payload);
            if (row.Policy.MaxBytes > 0 && payloadBytes > row.Policy.MaxBytes)
            {
                throw new InvalidOperationException($"Payload exceeds MaxBytes policy ({row.Policy.MaxBytes}).");
            }

            lock (_sync)
            {
                if (!OwnsReservation(row))
                {
                    return;
                }
                // Once dispatch begins, a thrown exception has an uncertain outcome.
                // Keep its reservation so enqueue cannot automatically replay it.
                row.DispatchStarted = true;
            }

            var asset = await _assetLifecycle.StoreAsync(
                category: row.Category,
                content: row.Payload,
                source: row.Source,
                policy: row.Policy,
                cancellationToken: CancellationToken.None);

            lock (_sync)
            {
                row.AssetId = asset.AssetId;
                row.State = MediaRenderJobState.Succeeded;
                row.CompletedAtUtc = _timeProvider.GetUtcNow();
                row.Error = null;
            }
        }
        catch (Exception exception)
        {
            lock (_sync)
            {
                row.Error = exception.Message;
                row.State = MediaRenderJobState.Failed;
                row.CompletedAtUtc = _timeProvider.GetUtcNow();
                EnqueueDeadLetter(row.JobId, exception.Message, row.RequestFingerprint);
                if (row.DispatchStarted == false)
                {
                    ReleaseReservation(row);
                }
            }
        }
    }

    // Caller holds _sync for the complete lookup/create/reserve operation.
    private bool TryGetReusableJob(ReservationKey key, out MediaRenderJobRow row)
    {
        if (!_reservations.TryGetValue(key, out var existing))
        {
            row = null!;
            return false;
        }

        ReconcileAsset(existing);
        if (existing.State == MediaRenderJobState.Expired ||
            (existing.State == MediaRenderJobState.Failed && existing.DispatchStarted == false))
        {
            ReleaseReservation(existing);
            row = null!;
            return false;
        }

        row = existing;
        return true;
    }

    private bool OwnsReservation(MediaRenderJobRow row) =>
        _reservations.TryGetValue(BuildReservationKey(row.OwnerId, row.DeduplicationKey), out var owner)
        && ReferenceEquals(owner, row);

    private void ReleaseReservation(MediaRenderJobRow row)
    {
        if (OwnsReservation(row))
        {
            _reservations.Remove(BuildReservationKey(row.OwnerId, row.DeduplicationKey));
        }
    }

    private void EnqueueDeadLetter(string jobId, string reason, string fingerprint)
    {
        _deadLetters.Enqueue(new PipelineDeadLetterEntry(jobId, reason, _timeProvider.GetUtcNow(), fingerprint));
        while (_deadLetters.Count > 200 && _deadLetters.TryDequeue(out _))
        {
        }
    }

    private static ReservationKey BuildReservationKey(string? ownerId, string key) =>
        new(ownerId, key.Trim().ToUpperInvariant());

    private static string? NormalizeOwner(string? ownerId)
    {
        if (ownerId is not null && string.IsNullOrWhiteSpace(ownerId))
        {
            throw new ArgumentException("OwnerId must be nonempty when supplied.", nameof(ownerId));
        }
        return ownerId?.Trim();
    }

    private static string BuildRequestFingerprint(MediaRenderJobType jobType, string category,
        string payload, string source, AssetLifecyclePolicy policy) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Version = 1,
            JobType = (int)jobType,
            Category = category,
            Payload = payload,
            Source = source,
            CacheTtlTicks = policy.CacheTtl.Ticks,
            policy.LongTermCache,
            policy.MaxBytes,
            policy.RequiresApproval,
            policy.PersistOnApproval,
            StorageClass = (int)policy.StorageClass,
            policy.AllowPersistentPinning
        })));

    // Caller holds _sync. The asset's original expiry and current retention are
    // authoritative, including cache reuse, pinning and explicit persistence.
    private AssetCatalogItem? ReconcileAsset(MediaRenderJobRow row)
    {
        var asset = row.AssetId is null ? null : _assetLifecycle.Inspect(row.AssetId);
        if (row.State != MediaRenderJobState.Succeeded &&
            !(row.State == MediaRenderJobState.Failed && row.Error == AssetRecoveryRequired))
        {
            return asset;
        }

        // A recorded success proves dispatch, even if an older backup omitted or
        // incorrectly cleared the flag. Missing bytes never prove a safe retry.
        row.DispatchStarted = true;
        if (asset is not null && (asset.RetentionState == AssetRetentionState.Expired ||
            (asset.RetentionState is not (AssetRetentionState.Persisted or AssetRetentionState.Pinned) &&
             asset.ExpiresAtUtc is { } expiresAtUtc && expiresAtUtc <= _timeProvider.GetUtcNow())))
        {
            row.State = MediaRenderJobState.Expired;
            row.Error = null;
            ReleaseReservation(row);
        }
        else if (asset is null || string.IsNullOrWhiteSpace(asset.Url) || string.IsNullOrWhiteSpace(asset.StorageKey))
        {
            // Keep the reservation across reads, replay and further backups. A
            // later asset restore can reconcile this same job without paid work.
            row.State = MediaRenderJobState.Failed;
            row.Error = AssetRecoveryRequired;
        }
        else
        {
            row.State = MediaRenderJobState.Succeeded;
            row.Error = null;
        }

        return asset;
    }

    private static MediaRenderJobEnqueueRequest Normalize(MediaRenderJobEnqueueRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.DeduplicationKey))
        {
            throw new ArgumentException("DeduplicationKey is required.", nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.Category))
        {
            throw new ArgumentException("Category is required.", nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.Payload))
        {
            throw new ArgumentException("Payload is required.", nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.Source))
        {
            throw new ArgumentException("Source is required.", nameof(request));
        }

        return request with
        {
            OwnerId = NormalizeOwner(request.OwnerId),
            DeduplicationKey = request.DeduplicationKey.Trim(),
            Category = request.Category.Trim(),
            Payload = request.Payload.Trim(),
            Source = request.Source.Trim()
        };
    }

    private static AssetLifecyclePolicy BuildPolicy(MediaRenderJobEnqueueRequest request)
    {
        var cacheTtl = request.CacheTtl is { } ttl && ttl > TimeSpan.Zero
            ? ttl
            : TimeSpan.FromDays(7);
        var maxBytes = request.MaxBytes > 0
            ? request.MaxBytes
            : Math.Max(4096, Encoding.UTF8.GetByteCount(request.Payload) * 2);

        return new AssetLifecyclePolicy(
            CacheTtl: cacheTtl,
            LongTermCache: false,
            MaxBytes: maxBytes,
            RequiresApproval: request.RequiresApproval,
            PersistOnApproval: request.PersistOnApproval,
            StorageClass: AssetStorageClass.ObjectStorage,
            AllowPersistentPinning: request.AllowPersistentPinning);
    }

    private static bool ValidClosureDetails(string operatorReference, string reason) =>
        !string.IsNullOrWhiteSpace(operatorReference) && operatorReference.Length <= 128 &&
        !string.IsNullOrWhiteSpace(reason) && reason.Length <= 512;

    // Keep the original unfinished state in backups. A failed state with
    // DispatchStarted=false would release the reservation on the next restore.
    private static bool IsLocallyClosed(MediaRenderJobRow row) =>
        row.UnknownOutcomeClosure is not null &&
        row.State is MediaRenderJobState.Queued or MediaRenderJobState.Running;

    private static MediaRenderJobState VisibleState(MediaRenderJobRow row) =>
        IsLocallyClosed(row) ? MediaRenderJobState.Failed : row.State;

    private MediaRenderJobStatus ToStatus(MediaRenderJobRow row)
    {
        lock (_sync)
        {
            var asset = ReconcileAsset(row);
            return new MediaRenderJobStatus(
                JobId: row.JobId,
                JobType: row.JobType,
                State: VisibleState(row),
                CreatedAtUtc: row.CreatedAtUtc,
                StartedAtUtc: row.StartedAtUtc,
                CompletedAtUtc: row.CompletedAtUtc,
                AssetId: row.AssetId,
                AssetUrl: row.State == MediaRenderJobState.Succeeded ? asset?.Url : null,
                CacheTtl: row.Policy.CacheTtl,
                Error: IsLocallyClosed(row) ? LocallyClosedUnknownOutcome : row.Error,
                ApprovalState: asset?.ApprovalState,
                RetentionState: asset?.RetentionState,
                StorageClass: asset?.StorageClass);
        }
    }

    private static int ToInt(long value) => value > int.MaxValue ? int.MaxValue : (int)value;
}

/// <summary>A reserved owner/key cannot be reused for a different canonical render request.</summary>
public sealed class MediaRenderJobConflictException(string existingJobId)
    : InvalidOperationException("The deduplication key is already reserved for a different render request.")
{
    public string Code => "media-render-idempotency-conflict";
    public string ExistingJobId { get; } = existingJobId;
}
