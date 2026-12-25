namespace S3Explorer.Core;

public enum TransferDirection
{
    Upload,
    Download,
    Copy,
    Move,
    DeleteRemote,
    DeleteLocal
}

public enum TransferTaskKind
{
    File,
    FolderBatchItem,
    MultipartCopy,
    ObjectTransfer
}

public enum TransferTaskState
{
    Queued,
    Running,
    Paused,
    RetryPending,
    Interrupted,
    Completed,
    Failed,
    Cancelled,
    CleanupPending
}

public enum TransferFailureCategory
{
    None,
    Network,
    Timeout,
    Authentication,
    Authorization,
    NotFound,
    Conflict,
    LocalIo,
    Validation,
    Service,
    Cancelled,
    Unknown
}

public sealed record TransferFailureInfo(
    string Message,
    TransferFailureCategory Category = TransferFailureCategory.Unknown,
    int? HttpStatusCode = null,
    string? ServiceCode = null,
    string? RequestId = null,
    bool Retryable = false)
{
    public bool RequiresReview { get; init; }
    public string SafeMessage => SensitiveDataRedactor.Redact(Message);
}

public sealed record DownloadCheckpoint(
    string TemporaryPath,
    long CompletedBytes,
    long RemoteLength,
    string? ETag = null,
    string? VersionId = null)
{
    // Zero denotes the legacy contiguous-prefix checkpoint. Segment numbers are zero based.
    public string? IntegritySummary { get; init; }
    public long SegmentSizeBytes { get; init; }
    public IReadOnlyList<int> CompletedSegments { get; init; } = [];

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(TemporaryPath))
            throw new ArgumentException("临时下载路径不能为空。", nameof(TemporaryPath));
        if (CompletedBytes < 0 || RemoteLength < 0 || CompletedBytes > RemoteLength)
            throw new ArgumentOutOfRangeException(nameof(CompletedBytes), "下载检查点字节范围无效。");
        if (SegmentSizeBytes < 0 || CompletedSegments is null)
            throw new ArgumentException("下载分段检查点无效。");
        if (SegmentSizeBytes == 0)
        {
            if (CompletedSegments.Count != 0)
                throw new ArgumentException("连续下载检查点不能包含分段。");
            return;
        }
        var seen = new HashSet<int>();
        long confirmed = 0;
        foreach (var segment in CompletedSegments)
        {
            if (segment < 0 || segment > long.MaxValue / SegmentSizeBytes ||
                segment * SegmentSizeBytes >= RemoteLength || !seen.Add(segment))
                throw new ArgumentException("下载检查点包含无效或重复的分段。");
            confirmed = checked(confirmed + Math.Min(SegmentSizeBytes, RemoteLength - segment * SegmentSizeBytes));
        }
        if (confirmed != CompletedBytes)
            throw new ArgumentException("下载检查点分段与已完成字节数不一致。");
    }
}

public sealed record MultipartPartCheckpoint(int PartNumber, string ETag, long Size)
{
    // Present only for locally uploaded parts. Legacy checkpoints have no content proof.
    public string? SourceSha256 { get; init; }

    public void Validate()
    {
        if (PartNumber is < 1 or > 10_000)
            throw new ArgumentOutOfRangeException(nameof(PartNumber));
        if (string.IsNullOrWhiteSpace(ETag))
            throw new ArgumentException("分片 ETag 不能为空。", nameof(ETag));
        if (Size <= 0)
            throw new ArgumentOutOfRangeException(nameof(Size));
    }
}

public sealed record MultipartUploadCheckpoint(
    string UploadId,
    long PartSize,
    IReadOnlyList<MultipartPartCheckpoint> CompletedParts,
    bool CleanupPending = false,
    string Bucket = "",
    string ObjectKey = "",
    long SourceLength = 0,
    DateTimeOffset SourceLastWriteTimeUtc = default,
    DateTimeOffset InitiatedAt = default)
{
    // Optional server-side / cross-connection copy identity; absent on local-upload checkpoints.
    public Guid? CopySourceProfileId { get; init; }
    public Guid? CopyDestinationProfileId { get; init; }
    public string? CopySourceBucket { get; init; }
    public string? CopySourceKey { get; init; }
    public string? CopySourceETag { get; init; }
    public string? CopySourceVersionId { get; init; }
    public bool CopyCompleted { get; init; }
    public string? CopyDestinationETag { get; init; }
    public string? CopyDestinationVersionId { get; init; }

    public bool HasSourceIdentity =>
        !string.IsNullOrWhiteSpace(Bucket) &&
        !string.IsNullOrEmpty(ObjectKey) &&
        SourceLength >= 0 &&
        SourceLastWriteTimeUtc != default;

    public bool Matches(string bucket, string objectKey, long sourceLength, DateTimeOffset sourceLastWriteTimeUtc, long partSize) =>
        string.Equals(Bucket, bucket, StringComparison.Ordinal) &&
        string.Equals(ObjectKey, objectKey, StringComparison.Ordinal) &&
        SourceLength == sourceLength &&
        SourceLastWriteTimeUtc == sourceLastWriteTimeUtc &&
        PartSize == partSize &&
        !CleanupPending;

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(UploadId))
            throw new ArgumentException("UploadId 不能为空。", nameof(UploadId));
        if (PartSize < 5L * 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(PartSize), "分片大小不能小于 5 MiB。");
        if (SourceLength < 0)
            throw new ArgumentOutOfRangeException(nameof(SourceLength));
        if (string.IsNullOrWhiteSpace(Bucket) != string.IsNullOrEmpty(ObjectKey))
            throw new ArgumentException("Bucket 和 ObjectKey 必须同时提供。");

        var seen = new HashSet<int>();
        foreach (var part in CompletedParts ?? Array.Empty<MultipartPartCheckpoint>())
        {
            part.Validate();
            if (!seen.Add(part.PartNumber))
                throw new ArgumentException($"分片编号重复：{part.PartNumber}", nameof(CompletedParts));
        }
    }
}

public sealed record TransferTaskRecord
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid? BatchId { get; init; }
    public Guid ProfileId { get; init; }
    public string ProfileName { get; init; } = string.Empty;
    public TransferDirection Direction { get; init; }
    public TransferTaskKind Kind { get; init; } = TransferTaskKind.File;
    public TransferTaskState State { get; init; } = TransferTaskState.Queued;
    public string Bucket { get; init; } = string.Empty;
    public string ObjectKey { get; init; } = string.Empty;
    public string? VersionId { get; init; }
    /// <summary>Null preserves the original same-connection copy/move behavior.</summary>
    public Guid? DestinationProfileId { get; init; }
    public string? DestinationProfileName { get; init; }
    public string DestinationBucket { get; init; } = string.Empty;
    public string DestinationObjectKey { get; init; } = string.Empty;
    public ObjectConflictPolicy ConflictPolicy { get; init; } = ObjectConflictPolicy.Overwrite;
    public string LocalPath { get; init; } = string.Empty;
    public string RelativePath { get; init; } = string.Empty;
    public string StorageClass { get; init; } = "STANDARD";
    public long TotalBytes { get; init; }
    public long TransferredBytes { get; init; }
    public int AttemptCount { get; init; }
    public int MaxAttempts { get; init; } = 3;
    public int RetryBaseDelaySeconds { get; init; } = 2;
    public DateTimeOffset? NextAttemptAt { get; init; }
    public DateTimeOffset? RetryStartedAt { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    public bool? DestinationExistedBeforeTransfer { get; init; }
    public TransferFailureInfo? Failure { get; init; }
    public DownloadCheckpoint? DownloadCheckpoint { get; init; }
    public MultipartUploadCheckpoint? MultipartCheckpoint { get; init; }
    public string? IntegritySummary { get; init; }

    public bool IsCrossConnectionCopy => Direction == TransferDirection.Copy &&
        DestinationProfileId is { } destination && destination != ProfileId;
    public Guid EffectiveDestinationProfileId =>
        Direction is TransferDirection.Copy or TransferDirection.Move ? DestinationProfileId ?? ProfileId : ProfileId;

    public bool IsTerminal => State is TransferTaskState.Completed or TransferTaskState.Cancelled;
    public bool CanResume => State is TransferTaskState.Paused or TransferTaskState.Interrupted or TransferTaskState.Failed or TransferTaskState.RetryPending;

    public void Validate()
    {
        if (Id == Guid.Empty) throw new ArgumentException("任务 ID 不能为空。", nameof(Id));
        if (ProfileId == Guid.Empty) throw new ArgumentException("连接 ID 不能为空。", nameof(ProfileId));
        if (string.IsNullOrWhiteSpace(ProfileName)) throw new ArgumentException("连接名称不能为空。", nameof(ProfileName));
        if (string.IsNullOrWhiteSpace(Bucket)) throw new ArgumentException("Bucket 不能为空。", nameof(Bucket));
        if (string.IsNullOrEmpty(ObjectKey)) throw new ArgumentException("对象 Key 不能为空。", nameof(ObjectKey));
        if (Direction is TransferDirection.Upload or TransferDirection.Download or TransferDirection.DeleteLocal)
        {
            if (string.IsNullOrWhiteSpace(LocalPath))
                throw new ArgumentException("上传、下载或本地删除任务的本地路径不能为空。", nameof(LocalPath));
        }
        else if (Direction is TransferDirection.Copy or TransferDirection.Move)
        {
            if (string.IsNullOrWhiteSpace(DestinationBucket))
                throw new ArgumentException("目标 Bucket 不能为空。", nameof(DestinationBucket));
            if (string.IsNullOrEmpty(DestinationObjectKey))
                throw new ArgumentException("目标对象 Key 不能为空。", nameof(DestinationObjectKey));
            if (DestinationProfileId == Guid.Empty)
                throw new ArgumentException("目标连接 ID 不能为空。", nameof(DestinationProfileId));
            if (Direction == TransferDirection.Move && EffectiveDestinationProfileId != ProfileId)
                throw new ArgumentException("跨连接请使用复制，核对后再删除源对象。", nameof(DestinationProfileId));
            if (EffectiveDestinationProfileId == ProfileId)
                ObjectTransferPlanner.ValidateDestination(
                    Bucket, ObjectKey, isDirectory: false, DestinationBucket, DestinationObjectKey);
        }
        if (TotalBytes < 0 || TransferredBytes < 0 || TransferredBytes > TotalBytes)
            throw new ArgumentOutOfRangeException(nameof(TransferredBytes));
        if (AttemptCount < 0 || MaxAttempts < 1 || AttemptCount > MaxAttempts)
            throw new ArgumentOutOfRangeException(nameof(AttemptCount));
        if (RetryBaseDelaySeconds is < 0 or > 3600)
            throw new ArgumentOutOfRangeException(nameof(RetryBaseDelaySeconds));
        DownloadCheckpoint?.Validate();
        MultipartCheckpoint?.Validate();
    }
}

public sealed record TransferBatchRecord
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid ProfileId { get; init; }
    public string ProfileName { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Bucket { get; init; } = string.Empty;
    public string RootPath { get; init; } = string.Empty;
    public TransferDirection Direction { get; init; }
    public Guid? FolderSyncJobId { get; init; }
    public Guid? FolderSyncExecutionId { get; init; }
    public IReadOnlyList<Guid> TaskIds { get; init; } = Array.Empty<Guid>();
    public bool DiscoveryCompleted { get; init; }
    public int SkippedCount { get; init; }
    public bool CancellationRequested { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;

    public void Validate()
    {
        if (Id == Guid.Empty) throw new ArgumentException("批次 ID 不能为空。", nameof(Id));
        if (ProfileId == Guid.Empty) throw new ArgumentException("连接 ID 不能为空。", nameof(ProfileId));
        if (string.IsNullOrWhiteSpace(ProfileName)) throw new ArgumentException("连接名称不能为空。", nameof(ProfileName));
        if (string.IsNullOrWhiteSpace(Name)) throw new ArgumentException("批次名称不能为空。", nameof(Name));
        if (string.IsNullOrWhiteSpace(Bucket)) throw new ArgumentException("Bucket 不能为空。", nameof(Bucket));
        if (string.IsNullOrWhiteSpace(RootPath)) throw new ArgumentException("批次根路径不能为空。", nameof(RootPath));
        if (FolderSyncJobId.HasValue != FolderSyncExecutionId.HasValue)
            throw new ArgumentException("文件夹同步批次必须同时记录任务 ID 和执行 ID。");
        if (FolderSyncJobId == Guid.Empty || FolderSyncExecutionId == Guid.Empty)
            throw new ArgumentException("文件夹同步任务 ID 和执行 ID 不能为空。");
        if (SkippedCount < 0) throw new ArgumentOutOfRangeException(nameof(SkippedCount));
        var seen = new HashSet<Guid>(TaskIds.Count);
        foreach (var id in TaskIds)
            if (id == Guid.Empty || !seen.Add(id))
                throw new ArgumentException("批次任务 ID 必须有效且唯一。", nameof(TaskIds));
    }
}

public sealed record TransferStoreSnapshot
{
    public int SchemaVersion { get; init; } = 1;
    public IReadOnlyList<TransferTaskRecord> Tasks { get; init; } = Array.Empty<TransferTaskRecord>();
    public IReadOnlyList<TransferBatchRecord> Batches { get; init; } = Array.Empty<TransferBatchRecord>();

    internal void ValidateSchemaVersion()
    {
        if (SchemaVersion is not (1 or 2)) throw new InvalidOperationException($"不支持的任务存储版本：{SchemaVersion}");
    }

    public void Validate()
    {
        ValidateSchemaVersion();
        var batchIds = new HashSet<Guid>(Batches.Count);
        foreach (var batch in Batches)
        {
            batch.Validate();
            if (!batchIds.Add(batch.Id)) throw new InvalidOperationException("批次 ID 重复。");
        }
        var taskIds = new HashSet<Guid>(Tasks.Count);
        foreach (var task in Tasks)
        {
            task.Validate();
            if (!taskIds.Add(task.Id)) throw new InvalidOperationException("任务 ID 重复。");
            if (task.BatchId is not { } batchId) continue;
            if (!batchIds.Contains(batchId))
                throw new InvalidOperationException($"任务引用了不存在的批次：{task.BatchId}");
            if (task.Kind is not (TransferTaskKind.FolderBatchItem or TransferTaskKind.ObjectTransfer))
                throw new InvalidOperationException("批次子任务必须标记为 FolderBatchItem 或 ObjectTransfer。");
        }

        foreach (var batch in Batches)
        {
            if (batch.TaskIds.Any(id => !taskIds.Contains(id)))
                throw new InvalidOperationException($"批次 {batch.Id} 引用了不存在的任务。");
        }
    }
}

public interface ITransferTaskStore
{
    Task<TransferStoreSnapshot> LoadAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(TransferStoreSnapshot snapshot, CancellationToken cancellationToken = default);
}

public static class TransferTaskStateMachine
{
    private static readonly IReadOnlyDictionary<TransferTaskState, HashSet<TransferTaskState>> Allowed =
        new Dictionary<TransferTaskState, HashSet<TransferTaskState>>
        {
            [TransferTaskState.Queued] = [TransferTaskState.Running, TransferTaskState.Paused, TransferTaskState.Cancelled, TransferTaskState.CleanupPending],
            [TransferTaskState.Running] = [TransferTaskState.Paused, TransferTaskState.RetryPending, TransferTaskState.Completed, TransferTaskState.Failed, TransferTaskState.Cancelled, TransferTaskState.Interrupted, TransferTaskState.CleanupPending],
            [TransferTaskState.Paused] = [TransferTaskState.Queued, TransferTaskState.Cancelled, TransferTaskState.CleanupPending],
            [TransferTaskState.RetryPending] = [TransferTaskState.Failed, TransferTaskState.Queued, TransferTaskState.Running, TransferTaskState.Paused, TransferTaskState.Cancelled, TransferTaskState.CleanupPending],
            [TransferTaskState.Interrupted] = [TransferTaskState.Queued, TransferTaskState.Paused, TransferTaskState.Cancelled, TransferTaskState.CleanupPending],
            [TransferTaskState.Failed] = [TransferTaskState.RetryPending, TransferTaskState.Queued, TransferTaskState.Cancelled, TransferTaskState.CleanupPending],
            [TransferTaskState.CleanupPending] = [TransferTaskState.Queued, TransferTaskState.Failed, TransferTaskState.Cancelled],
            [TransferTaskState.Completed] = [],
            [TransferTaskState.Cancelled] = [TransferTaskState.CleanupPending]
        };

    public static bool CanTransition(TransferTaskState from, TransferTaskState to) =>
        from == to || Allowed[from].Contains(to);

    public static TransferTaskRecord Transition(
        TransferTaskRecord task,
        TransferTaskState target,
        DateTimeOffset now,
        TransferFailureInfo? failure = null)
    {
        if (task.State == target) return task;
        if (!CanTransition(task.State, target))
            throw new InvalidOperationException($"非法传输状态转换：{task.State} -> {target}");

        var updated = task with
        {
            State = target,
            UpdatedAt = now,
            Failure = target is TransferTaskState.Queued or TransferTaskState.Running or TransferTaskState.Completed
                ? null
                : failure ?? task.Failure
        };

        if (target == TransferTaskState.Running)
            updated = updated with
            {
                StartedAt = task.StartedAt ?? now,
                AttemptCount = Math.Min(task.MaxAttempts, task.AttemptCount + 1),
                CompletedAt = null,
                NextAttemptAt = null
            };
        if (target is TransferTaskState.Queued or TransferTaskState.Paused)
            updated = updated with { NextAttemptAt = null };
        if (target == TransferTaskState.Completed)
            updated = updated with
            {
                CompletedAt = now,
                TransferredBytes = task.TotalBytes,
                NextAttemptAt = null,
                DownloadCheckpoint = null,
                MultipartCheckpoint = null
            };
        if (target == TransferTaskState.Cancelled)
            updated = updated with { CompletedAt = now };
        return updated;
    }

    public static TransferFailureInfo CheckRemoteWriteRetry(TransferTaskRecord task, TransferFailureInfo failure)
    {
        if (!failure.Retryable)
            return task.Direction is TransferDirection.Move or TransferDirection.DeleteRemote
                ? failure with { RequiresReview = true }
                : failure;
        if (failure.HttpStatusCode == 429 ||
            string.Equals(failure.ServiceCode, "SlowDown", StringComparison.OrdinalIgnoreCase))
            return failure;

        var unsafeReplay = task.Direction is TransferDirection.DeleteRemote or TransferDirection.Move ||
            (task.Direction is TransferDirection.Upload or TransferDirection.Copy &&
             task.ConflictPolicy == ObjectConflictPolicy.Overwrite);
        if (!unsafeReplay) return failure;

        // A partial upload has not reached CompleteMultipartUpload. A lost final
        // response, however, is not evidence that a write or delete did not run.
        if (task.MultipartCheckpoint is { CopyCompleted: false, CleanupPending: false, SourceLength: > 0 } part &&
            part.CompletedParts is { } parts && parts.Sum(item => item.Size) < part.SourceLength)
            return failure;
        return failure with
        {
            Message = "远端写入结果未确认，请刷新核对源和目标后单独重试。" + failure.SafeMessage,
            Retryable = false,
            RequiresReview = true
        };
    }

    public static TransferStoreSnapshot RecoverInterrupted(TransferStoreSnapshot snapshot, DateTimeOffset now)
    {
        snapshot.Validate();
        return snapshot with
        {
            Tasks = snapshot.Tasks.Select(task =>
            {
                if (task.State == TransferTaskState.Running)
                    return Transition(task, TransferTaskState.Interrupted, now, new TransferFailureInfo(
                        task.Direction == TransferDirection.Download
                            ? "上次下载意外中断。继续时将重新核对远端对象和本地断点。"
                            : "上次操作意外中断，结果未确认。请核对源和目标后再继续。"));
                // Only an active automatic retry episode may be stopped here.
                // Explicitly requested retries and legacy pending states retain their schedule.
                if (task.State == TransferTaskState.RetryPending && task.RetryStartedAt is not null &&
                    task.Failure is { } failure)
                {
                    var decision = CheckRemoteWriteRetry(task, failure);
                    if (!decision.Retryable || decision.Category == TransferFailureCategory.Unknown)
                        return Transition(task, TransferTaskState.Failed, now, decision with { Retryable = false })
                            with { NextAttemptAt = null };
                }
                if (task.State == TransferTaskState.Cancelled && task.MultipartCheckpoint is { } checkpoint)
                    return Transition(task, TransferTaskState.CleanupPending, now) with
                    {
                        MultipartCheckpoint = checkpoint with { CleanupPending = true }
                    };
                return task;
            }).ToArray()
        };
    }
}
