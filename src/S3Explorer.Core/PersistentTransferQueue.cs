using System.Net;
using System.Net.Sockets;

namespace S3Explorer.Core;

public interface ITransferTaskExecutionContext
{
    TransferTaskRecord Task { get; }
    void ReportProgress(TransferProgress progress);
    Task UpdateCheckpointAsync(
        long transferredBytes,
        DownloadCheckpoint? downloadCheckpoint,
        MultipartUploadCheckpoint? multipartCheckpoint,
        CancellationToken cancellationToken = default);
    Task UpdateDestinationSnapshotAsync(
        bool destinationExistedBeforeTransfer,
        CancellationToken cancellationToken = default);
}

public interface ITransferTaskExecutor
{
    Task ExecuteAsync(ITransferTaskExecutionContext context, CancellationToken cancellationToken);

    Task AbortMultipartAsync(ITransferTaskExecutionContext context, CancellationToken cancellationToken) =>
        Task.CompletedTask;
}

public sealed class TransferQueueChangedEventArgs(TransferStoreSnapshot snapshot, Guid? changedTaskId = null) : EventArgs
{
    public TransferStoreSnapshot Snapshot { get; } = snapshot;
    public Guid? ChangedTaskId { get; } = changedTaskId;
}

public sealed class TransferTaskProgressEventArgs(Guid taskId, TransferProgress progress) : EventArgs
{
    public Guid TaskId { get; } = taskId;
    public TransferProgress Progress { get; } = progress;
}

public sealed class PersistentTransferQueue : IAsyncDisposable
{
    private sealed class RuntimeTransfer
    {
        public required CancellationTokenSource Cancellation { get; init; }
        public TransferTaskState RequestedStop { get; set; } = TransferTaskState.Cancelled;
    }

    private sealed class ExecutionContext(PersistentTransferQueue owner, Guid taskId) : ITransferTaskExecutionContext
    {
        public TransferTaskRecord Task => FindTask(owner._snapshot, taskId);

        public void ReportProgress(TransferProgress progress) =>
            owner.ProgressChanged?.Invoke(owner, new TransferTaskProgressEventArgs(taskId, progress));

        public Task UpdateCheckpointAsync(
            long transferredBytes,
            DownloadCheckpoint? downloadCheckpoint,
            MultipartUploadCheckpoint? multipartCheckpoint,
            CancellationToken cancellationToken = default) =>
            owner.UpdateCheckpointAsync(
                taskId, transferredBytes, downloadCheckpoint, multipartCheckpoint, cancellationToken);

        public Task UpdateDestinationSnapshotAsync(
            bool destinationExistedBeforeTransfer,
            CancellationToken cancellationToken = default) =>
            owner.UpdateDestinationSnapshotAsync(
                taskId, destinationExistedBeforeTransfer, cancellationToken);
    }

    private readonly ITransferTaskStore _store;
    private readonly ITransferTaskExecutor _executor;
    private readonly Func<DateTimeOffset> _clock;
    private readonly SemaphoreSlim _mutex = new(1, 1);
    private readonly SemaphoreSlim _removalMutex = new(1, 1);
    private bool _removingAll;
    private readonly Dictionary<Guid, RuntimeTransfer> _running = [];
    private readonly HashSet<Guid> _cleaningMultipart = [];
    private int _cleanupOperations;
    private static readonly TimeSpan CheckpointSaveInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan AutomaticRetryBudget = TimeSpan.FromMinutes(15);
    private const long CheckpointSaveBytes = 64L * 1024 * 1024;
    private DateTimeOffset _lastCheckpointSaveAt;
    private long _pendingCheckpointBytes;
    private readonly CancellationTokenSource _lifetime = new();
    private TransferStoreSnapshot _snapshot = new();
    private int _maxConcurrency;
    private bool _initialized;
    private bool _disposed;
    private bool _persistenceFailed;

    public PersistentTransferQueue(
        ITransferTaskStore store,
        ITransferTaskExecutor executor,
        int maxConcurrency = 4,
        Func<DateTimeOffset>? clock = null)
    {
        _store = store;
        _executor = executor;
        _maxConcurrency = Math.Clamp(maxConcurrency, 1, 32);
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public event EventHandler<TransferQueueChangedEventArgs>? Changed;
    public event EventHandler<TransferTaskProgressEventArgs>? ProgressChanged;

    public TransferStoreSnapshot Snapshot => _snapshot;
    public bool HasPersistenceFailure => _persistenceFailed;
    public int ActiveCount => _snapshot.Tasks.Count(IsActive);
    public int RunningCount => _snapshot.Tasks.Count(task => task.State == TransferTaskState.Running);

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _mutex.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            if (_initialized) return;
            var loaded = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
            var recovered = TransferTaskStateMachine.RecoverInterrupted(loaded, _clock());
            if (!loaded.Tasks.SequenceEqual(recovered.Tasks))
                await _store.SaveAsync(recovered, cancellationToken).ConfigureAwait(false);
            _snapshot = recovered;
            _lastCheckpointSaveAt = _clock();
            _initialized = true;
        }
        finally
        {
            _mutex.Release();
        }
        Publish();
        await PumpAsync().ConfigureAwait(false);
    }

    public async Task SetConcurrencyAsync(int value, CancellationToken cancellationToken = default)
    {
        await _mutex.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureInitialized();
            _maxConcurrency = Math.Clamp(value, 1, 32);
        }
        finally
        {
            _mutex.Release();
        }
        await PumpAsync().ConfigureAwait(false);
    }

    public async Task EnqueueAsync(TransferTaskRecord task, CancellationToken cancellationToken = default)
    {
        task = task with
        {
            State = TransferTaskState.Queued,
            AttemptCount = 0, RetryStartedAt = null,
            Failure = null,
            NextAttemptAt = null,
            CreatedAt = task.CreatedAt == default ? _clock() : task.CreatedAt,
            UpdatedAt = _clock(),
            StartedAt = null,
            CompletedAt = null
        };
        task.Validate();
        await MutateAsync(snapshot =>
        {
            if (snapshot.Tasks.Any(item => item.Id == task.Id))
                throw new InvalidOperationException($"传输任务 ID 已存在：{task.Id}");
            task = TransferDestinationReservation.Reserve(task, snapshot.Tasks);
            return snapshot with { Tasks = snapshot.Tasks.Append(task).ToArray() };
        }, task.Id, cancellationToken).ConfigureAwait(false);
        await PumpAsync().ConfigureAwait(false);
    }

    public async Task<TransferBatchRecord> CreateBatchAsync(
        TransferBatchRecord batch,
        CancellationToken cancellationToken = default)
    {
        var now = _clock();
        batch = batch with
        {
            TaskIds = Array.Empty<Guid>(),
            DiscoveryCompleted = false,
            SkippedCount = 0,
            CancellationRequested = false,
            CreatedAt = batch.CreatedAt == default ? now : batch.CreatedAt,
            UpdatedAt = now
        };
        batch.Validate();
        await MutateAsync(snapshot =>
        {
            if (snapshot.Batches.Any(item => item.Id == batch.Id))
                throw new InvalidOperationException($"传输批次 ID 已存在：{batch.Id}");
            return snapshot with { Batches = snapshot.Batches.Append(batch).ToArray() };
        }, null, cancellationToken).ConfigureAwait(false);
        return batch;
    }

    public async Task AddBatchTasksAsync(
        Guid batchId,
        IReadOnlyCollection<TransferTaskRecord> tasks,
        CancellationToken cancellationToken = default)
    {
        if (tasks.Count == 0) return;
        var now = _clock();
        var prepared = tasks.Select(task => task with
        {
            BatchId = batchId,
            Kind = TransferTaskKind.FolderBatchItem,
            State = TransferTaskState.Queued,
            AttemptCount = 0, RetryStartedAt = null,
            Failure = null,
            NextAttemptAt = null,
            TransferredBytes = 0,
            CreatedAt = task.CreatedAt == default ? now : task.CreatedAt,
            UpdatedAt = now,
            StartedAt = null,
            CompletedAt = null
        }).ToArray();
        if (prepared.Select(task => task.Id).Distinct().Count() != prepared.Length)
            throw new InvalidOperationException("批次子任务 ID 重复。");
        foreach (var task in prepared) task.Validate();

        await MutateAsync(snapshot =>
        {
            var batch = FindBatch(snapshot, batchId);
            if (batch.CancellationRequested)
                throw new InvalidOperationException("批次已请求取消，不能继续加入任务。");
            if (batch.DiscoveryCompleted)
                throw new InvalidOperationException("批次发现已完成，不能继续加入任务。");
            if (prepared.Any(task =>
                task.ProfileId != batch.ProfileId ||
                task.Direction != batch.Direction ||
                !string.Equals(task.Bucket, batch.Bucket, StringComparison.Ordinal)))
            {
                throw new InvalidOperationException("批次子任务的连接、方向或 Bucket 与父批次不一致。");
            }
            var existingIds = snapshot.Tasks.Select(item => item.Id).ToHashSet();
            if (prepared.Any(task => existingIds.Contains(task.Id)))
                throw new InvalidOperationException("批次子任务 ID 已存在。");

            TransferDestinationReservation.ReserveBatch(prepared, snapshot.Tasks, batchId);

            var updatedBatch = batch with
            {
                TaskIds = batch.TaskIds.Concat(prepared.Select(task => task.Id)).ToArray(),
                UpdatedAt = now
            };
            var next = snapshot with { Tasks = snapshot.Tasks.Concat(prepared).ToArray() };
            return ReplaceBatch(next, batchId, _ => updatedBatch);
        }, null, cancellationToken).ConfigureAwait(false);
        await PumpAsync().ConfigureAwait(false);
    }

    public Task CompleteBatchDiscoveryAsync(
        Guid batchId,
        int skippedCount = 0,
        CancellationToken cancellationToken = default)
    {
        if (skippedCount < 0) throw new ArgumentOutOfRangeException(nameof(skippedCount));
        return MutateAsync(snapshot => ReplaceBatch(snapshot, batchId, batch => batch with
        {
            DiscoveryCompleted = true,
            SkippedCount = checked(batch.SkippedCount + skippedCount),
            UpdatedAt = _clock()
        }), null, cancellationToken);
    }

    public async Task<int> RetryBatchFailuresAsync(
        Guid batchId,
        IReadOnlyCollection<Guid>? selectedTaskIds = null,
        CancellationToken cancellationToken = default)
    {
        var selected = selectedTaskIds?.ToHashSet();
        var retried = 0;
        var now = _clock();
        await MutateAsync(snapshot =>
        {
            var batch = FindBatch(snapshot, batchId);
            var childIds = batch.TaskIds.ToHashSet();
            if (selected is not null && selected.Any(id => !childIds.Contains(id)))
                throw new InvalidOperationException("选中的任务不属于该批次。");

            var reservations = new TransferDestinationReservation.ReservationIndex(
                snapshot.Tasks.Where(TransferDestinationReservation.IsReserved));
            var tasks = snapshot.Tasks.Select(task =>
            {
                if (task.BatchId != batchId ||
                    task.State != TransferTaskState.Failed ||
                    task.Failure?.Retryable != true ||
                    (selected is not null && !selected.Contains(task.Id)) ||
                    reservations.Contains(task))
                {
                    return task;
                }

                retried++;
                var retry = TransferTaskStateMachine.Transition(task, TransferTaskState.RetryPending, now);
                retry = retry with
                {
                    AttemptCount = 0, RetryStartedAt = null,
                    Failure = null,
                    NextAttemptAt = now,
                    CompletedAt = null
                };
                reservations.Add(retry);
                return retry;
            }).ToArray();
            var updated = snapshot with { Tasks = tasks };
            return ReplaceBatch(updated, batchId, current => current with
            {
                CancellationRequested = false,
                UpdatedAt = now
            });
        }, null, cancellationToken).ConfigureAwait(false);
        await PumpAsync().ConfigureAwait(false);
        return retried;
    }

    public async Task CancelBatchAsync(Guid batchId, CancellationToken cancellationToken = default)
    {
        var cleanupIds = new List<Guid>();
        await _mutex.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureInitialized();
            var batch = FindBatch(_snapshot, batchId);
            var childIds = batch.TaskIds.ToHashSet();
            foreach (var pair in _running.Where(pair => childIds.Contains(pair.Key)).ToArray())
            {
                pair.Value.RequestedStop = TransferTaskState.Cancelled;
                pair.Value.Cancellation.Cancel();
            }

            var now = _clock();
            var tasks = _snapshot.Tasks.Select(task =>
            {
                if (task.BatchId != batchId ||
                    !(task.State is TransferTaskState.Queued or TransferTaskState.Paused or
                        TransferTaskState.RetryPending or TransferTaskState.Interrupted ||
                      task.State == TransferTaskState.Failed && task.MultipartCheckpoint is not null))
                {
                    return task;
                }
                return PrepareCancelledTask(task, now, cleanupIds);
            }).ToArray();
            var next = ReplaceBatch(_snapshot with { Tasks = tasks }, batchId, current => current with
            {
                CancellationRequested = true,
                DiscoveryCompleted = true,
                UpdatedAt = now
            });
            await CommitLockedAsync(next, cancellationToken).ConfigureAwait(false);
            ReserveMultipartCleanupLocked(cleanupIds);
        }
        finally
        {
            _mutex.Release();
        }
        Publish();
        await CleanupCancelledMultipartBatchAsync(cleanupIds, cancellationToken).ConfigureAwait(false);
        await PumpAsync().ConfigureAwait(false);
    }

    public Task PauseAsync(Guid taskId, CancellationToken cancellationToken = default) =>
        StopOrTransitionAsync(taskId, TransferTaskState.Paused, cancellationToken);

    public Task CancelAsync(Guid taskId, CancellationToken cancellationToken = default) =>
        StopOrTransitionAsync(taskId, TransferTaskState.Cancelled, cancellationToken);

    public async Task ResumeAsync(Guid taskId, CancellationToken cancellationToken = default)
    {
        await MutateAsync(snapshot => ReplaceTask(snapshot, taskId, task =>
        {
            if (task.State == TransferTaskState.Queued) return task;
            if (task.State is not (TransferTaskState.Paused or TransferTaskState.Interrupted or TransferTaskState.Failed or TransferTaskState.RetryPending))
                throw new InvalidOperationException($"任务状态 {task.State} 不允许继续。");
            RequireResumeDestination(task, snapshot.Tasks);
            return TransferTaskStateMachine.Transition(task, TransferTaskState.Queued, _clock()) with
            {
                Failure = null,
                NextAttemptAt = null,
                RetryStartedAt = null,
                CompletedAt = null
            };
        }), taskId, cancellationToken).ConfigureAwait(false);
        await PumpAsync().ConfigureAwait(false);
    }

    public async Task RetryAsync(Guid taskId, CancellationToken cancellationToken = default)
    {
        await MutateAsync(snapshot => ReplaceTask(snapshot, taskId, task =>
        {
            if (task.State != TransferTaskState.Failed)
                throw new InvalidOperationException("只有失败任务可以重试。");
            RequireResumeDestination(task, snapshot.Tasks);
            var retry = TransferTaskStateMachine.Transition(task, TransferTaskState.RetryPending, _clock());
            return retry with
            {
                AttemptCount = 0, RetryStartedAt = null,
                Failure = null,
                NextAttemptAt = _clock(),
                CompletedAt = null
            };
        }), taskId, cancellationToken).ConfigureAwait(false);
        await PumpAsync().ConfigureAwait(false);
    }

    public async Task RetryAllFailedAsync(CancellationToken cancellationToken = default)
    {
        var now = _clock();
        await MutateAsync(snapshot =>
        {
            var reservations = new TransferDestinationReservation.ReservationIndex(
                snapshot.Tasks.Where(TransferDestinationReservation.IsReserved));
            var tasks = snapshot.Tasks.Select(task =>
            {
                if (task.State != TransferTaskState.Failed ||
                    task.Failure?.RequiresReview == true ||
                    reservations.Contains(task)) return task;
                var retry = TransferTaskStateMachine.Transition(task, TransferTaskState.RetryPending, now);
                retry = retry with { AttemptCount = 0, RetryStartedAt = null, Failure = null, NextAttemptAt = now, CompletedAt = null };
                reservations.Add(retry);
                return retry;
            }).ToArray();
            return snapshot with { Tasks = tasks };
        }, null, cancellationToken).ConfigureAwait(false);
        await PumpAsync().ConfigureAwait(false);
    }

    private static void RequireResumeDestination(TransferTaskRecord task, IEnumerable<TransferTaskRecord> tasks)
    {
        if (!TransferDestinationReservation.CanResume(task, tasks))
            throw new InvalidOperationException("目标路径已被其他传输任务占用；请等待该任务完成，或取消该任务后再重试。");
    }

    public async Task PauseAllAsync(CancellationToken cancellationToken = default)
    {
        await _mutex.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureInitialized();
            foreach (var runtime in _running.Values)
            {
                runtime.RequestedStop = TransferTaskState.Paused;
                runtime.Cancellation.Cancel();
            }
            var now = _clock();
            var next = _snapshot with
            {
                Tasks = _snapshot.Tasks.Select(task =>
                    task.State is TransferTaskState.Queued or TransferTaskState.RetryPending
                        ? TransferTaskStateMachine.Transition(task, TransferTaskState.Paused, now)
                        : task).ToArray()
            };
            await CommitLockedAsync(next, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _mutex.Release();
        }
        Publish();
    }

    public async Task CancelAllAsync(CancellationToken cancellationToken = default) =>
        await CancelAllCoreAsync(false, cancellationToken).ConfigureAwait(false);

    private async Task<TransferStoreSnapshot> CancelAllCoreAsync(bool removingAll, CancellationToken cancellationToken)
    {
        TransferStoreSnapshot original;
        var cleanupIds = new List<Guid>();
        await _mutex.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureInitialized();
            original = _snapshot;
            if (removingAll) _removingAll = true;
            foreach (var runtime in _running.Values)
            {
                runtime.RequestedStop = TransferTaskState.Cancelled;
                runtime.Cancellation.Cancel();
            }
            var now = _clock();
            var cancelledBatchIds = _snapshot.Tasks.Where(task =>
                    IsActive(task) || task.State is TransferTaskState.Paused or TransferTaskState.Interrupted ||
                    task.State == TransferTaskState.Failed && task.MultipartCheckpoint is not null)
                .Select(task => task.BatchId).ToHashSet();
            var next = _snapshot with
            {
                Tasks = _snapshot.Tasks.Select(task =>
                    task.State is TransferTaskState.Queued or TransferTaskState.Paused or TransferTaskState.RetryPending or
                        TransferTaskState.Interrupted ||
                    (task.State == TransferTaskState.Failed ||
                     removingAll && (task.State is TransferTaskState.Cancelled or TransferTaskState.CleanupPending)) &&
                    task.MultipartCheckpoint is not null
                        ? PrepareCancelledTask(task, now, cleanupIds)
                        : task).ToArray(),
                Batches = _snapshot.Batches.Select(batch =>
                    removingAll || !batch.DiscoveryCompleted || cancelledBatchIds.Contains(batch.Id) ? batch with
                {
                    CancellationRequested = true,
                    DiscoveryCompleted = true,
                    UpdatedAt = now
                } : batch).ToArray()
            };
            await CommitLockedAsync(next, cancellationToken).ConfigureAwait(false);
            ReserveMultipartCleanupLocked(cleanupIds);
        }
        finally
        {
            _mutex.Release();
        }
        Publish();
        await CleanupCancelledMultipartBatchAsync(cleanupIds, cancellationToken).ConfigureAwait(false);
        return original;
    }

    public Task RemoveCompletedAsync(CancellationToken cancellationToken = default) => MutateAsync(snapshot =>
    {
        bool CanRemove(TransferTaskRecord task) =>
            (task.State is TransferTaskState.Completed or TransferTaskState.Cancelled) &&
            task.MultipartCheckpoint is null && !_running.ContainsKey(task.Id) && !_cleaningMultipart.Contains(task.Id);
        var children = snapshot.Tasks.Where(task => task.BatchId is not null).ToLookup(task => task.BatchId!.Value);
        var removableBatches = snapshot.Batches
            .Where(batch => batch.DiscoveryCompleted && children[batch.Id].All(CanRemove))
            .Select(batch => batch.Id).ToHashSet();
        return snapshot with
        {
            Tasks = snapshot.Tasks.Where(task => task.BatchId is { } batchId
                ? !removableBatches.Contains(batchId) : !CanRemove(task)).ToArray(),
            Batches = snapshot.Batches.Where(batch => !removableBatches.Contains(batch.Id)).ToArray()
        };
    }, null, cancellationToken);

    /// <summary>
    /// Cancels and removes the current queue, retaining any unresolved remote multipart cleanup.
    /// Tasks added after cancellation begins are left in the queue.
    /// </summary>
    public async Task RemoveAllAsync(CancellationToken cancellationToken = default)
    {
        await _removalMutex.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var original = await CancelAllCoreAsync(true, cancellationToken).ConfigureAwait(false);
            var taskIds = original.Tasks.Select(task => task.Id).ToHashSet();
            var batchIds = original.Batches.Select(batch => batch.Id).ToHashSet();
            // Terminal states alone are insufficient: an executor or abort callback can still
            // reference its task. Hold the scheduler until those callbacks have finished.
            while (true)
            {
                await _mutex.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    if (!_running.Keys.Any(taskIds.Contains) && !_cleaningMultipart.Any(taskIds.Contains))
                    {
                        var tasks = _snapshot.Tasks.Where(task =>
                            !taskIds.Contains(task.Id) || task.MultipartCheckpoint is not null).ToArray();
                        var retainedIds = tasks.Select(task => task.Id).ToHashSet();
                        var retainedBatchIds = tasks.Where(task => task.BatchId is not null)
                            .Select(task => task.BatchId!.Value).ToHashSet();
                        var next = _snapshot with
                        {
                            Tasks = tasks,
                            Batches = _snapshot.Batches
                                .Where(batch => !batchIds.Contains(batch.Id) || retainedBatchIds.Contains(batch.Id))
                                .Select(batch => batch with
                                {
                                    TaskIds = batch.TaskIds.Where(retainedIds.Contains).ToArray()
                                }).ToArray()
                        };
                        await CommitLockedAsync(next, cancellationToken).ConfigureAwait(false);
                        break;
                    }
                }
                finally { _mutex.Release(); }
                await Task.Delay(25, cancellationToken).ConfigureAwait(false);
            }
            Publish();
        }
        finally
        {
            await _mutex.WaitAsync().ConfigureAwait(false);
            try { _removingAll = false; }
            finally { _mutex.Release(); }
            _removalMutex.Release();
            await PumpAsync().ConfigureAwait(false);
        }
    }

    public Task MarkMultipartCleanedAsync(
        Guid profileId,
        string bucket,
        string objectKey,
        string uploadId,
        CancellationToken cancellationToken = default) =>
        MutateAsync(snapshot => snapshot with
        {
            Tasks = snapshot.Tasks.Select(task =>
            {
                var checkpoint = task.MultipartCheckpoint;
                if (task.EffectiveDestinationProfileId != profileId ||
                    checkpoint is null ||
                    !string.Equals(checkpoint.UploadId, uploadId, StringComparison.Ordinal) ||
                    !string.Equals(string.IsNullOrWhiteSpace(checkpoint.Bucket) ? task.Bucket : checkpoint.Bucket,
                        bucket, StringComparison.Ordinal) ||
                    !string.Equals(string.IsNullOrEmpty(checkpoint.ObjectKey) ? task.ObjectKey : checkpoint.ObjectKey,
                        objectKey, StringComparison.Ordinal))
                {
                    return task;
                }

                if (task.State == TransferTaskState.CleanupPending)
                {
                    return TransferTaskStateMachine.Transition(task, TransferTaskState.Cancelled, _clock()) with
                    {
                        MultipartCheckpoint = null,
                        Failure = null
                    };
                }

                return task with
                {
                    MultipartCheckpoint = null,
                    UpdatedAt = _clock()
                };
            }).ToArray()
        }, null, cancellationToken);

    public async Task WaitForIdleAsync(CancellationToken cancellationToken = default)
    {
        while (ActiveCount > 0 || Volatile.Read(ref _cleanupOperations) > 0)
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
    }

    private async Task StopOrTransitionAsync(Guid taskId, TransferTaskState target, CancellationToken cancellationToken)
    {
        var publish = false;
        var cleanupIds = new List<Guid>();
        await _mutex.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureInitialized();
            if (_running.TryGetValue(taskId, out var runtime))
            {
                runtime.RequestedStop = target;
                runtime.Cancellation.Cancel();
                return;
            }
            var task = FindTask(_snapshot, taskId);
            if (task.State == target && !(target == TransferTaskState.Cancelled && task.MultipartCheckpoint is not null)) return;
            if (!TransferTaskStateMachine.CanTransition(task.State, target))
                throw new InvalidOperationException($"任务状态 {task.State} 不允许切换到 {target}。");
            var next = ReplaceTask(_snapshot, taskId, current =>
                target == TransferTaskState.Cancelled
                    ? PrepareCancelledTask(current, _clock(), cleanupIds)
                    : TransferTaskStateMachine.Transition(current, target, _clock()));
            await CommitLockedAsync(next, cancellationToken).ConfigureAwait(false);
            ReserveMultipartCleanupLocked(cleanupIds);
            publish = true;
        }
        finally
        {
            _mutex.Release();
        }
        if (publish) Publish(taskId);
        await CleanupCancelledMultipartBatchAsync(cleanupIds, cancellationToken).ConfigureAwait(false);
    }

    private static TransferTaskRecord PrepareCancelledTask(
        TransferTaskRecord task, DateTimeOffset now, ICollection<Guid> cleanupIds)
    {
        if (task.MultipartCheckpoint is not { } checkpoint)
            return TransferTaskStateMachine.Transition(task, TransferTaskState.Cancelled, now);
        cleanupIds.Add(task.Id);
        return TransferTaskStateMachine.Transition(task, TransferTaskState.CleanupPending, now) with
        {
            MultipartCheckpoint = checkpoint with { CleanupPending = true },
            NextAttemptAt = null
        };
    }

    private void ReserveMultipartCleanupLocked(List<Guid> taskIds)
    {
        taskIds.RemoveAll(id => !_cleaningMultipart.Add(id));
        Interlocked.Add(ref _cleanupOperations, taskIds.Count);
    }

    private async Task CleanupCancelledMultipartBatchAsync(IEnumerable<Guid> taskIds, CancellationToken cancellationToken)
    {
        Exception? firstFailure = null;
        foreach (var taskId in taskIds)
        {
            try { await CleanupCancelledMultipartAsync(taskId, cancellationToken).ConfigureAwait(false); }
            catch (Exception exception) { firstFailure ??= exception; }
        }
        // Even a failed store write must release every reservation in the batch.
        if (firstFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstFailure).Throw();
    }

    private async Task CleanupCancelledMultipartAsync(Guid taskId, CancellationToken cancellationToken)
    {
        try
        {
            TransferFailureInfo? failure = null;
            try
            {
                await _executor.AbortMultipartAsync(new ExecutionContext(this, taskId), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                // Cancellation also retains a durable cleanup record for a later retry.
                failure = TransferFailureClassifier.Classify(exception);
            }
            await MutateAsync(snapshot => ReplaceTask(snapshot, taskId, task =>
                failure is null
                    ? TransferTaskStateMachine.Transition(task, TransferTaskState.Cancelled, _clock()) with
                    {
                        MultipartCheckpoint = null,
                        Failure = null
                    }
                    : task with { Failure = failure, UpdatedAt = _clock() }), taskId, CancellationToken.None)
                .ConfigureAwait(false);
        }
        finally
        {
            await _mutex.WaitAsync().ConfigureAwait(false);
            try
            {
                _cleaningMultipart.Remove(taskId);
                Interlocked.Decrement(ref _cleanupOperations);
            }
            finally { _mutex.Release(); }
        }
    }

    private async Task PumpAsync()
    {
        while (true)
        {
            TransferTaskRecord? task = null;
            RuntimeTransfer? runtime = null;
            DateTimeOffset? nextRetryAt = null;
            var persistenceFailed = false;
            var retryExpired = false;
            await _mutex.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!_initialized || _disposed || _persistenceFailed || _removingAll || _running.Count >= _maxConcurrency) return;
                var now = _clock();
                var runningDestinations = _snapshot.Tasks.Where(active => _running.ContainsKey(active.Id)).ToArray();
                var candidate = _snapshot.Tasks.FirstOrDefault(item =>
                    (item.State == TransferTaskState.Queued ||
                    (item.State == TransferTaskState.RetryPending && (item.NextAttemptAt is null || item.NextAttemptAt <= now))) &&
                    !runningDestinations.Any(active => TransferDestinationReservation.Conflicts(item, active)));
                if (candidate is null)
                {
                    nextRetryAt = _snapshot.Tasks
                        .Where(item => item.State == TransferTaskState.RetryPending && item.NextAttemptAt > now)
                        .Select(item => item.NextAttemptAt)
                        .Min();
                }
                else
                {
                    var runningTask = TransferTaskStateMachine.Transition(candidate, TransferTaskState.Running, now);
                    try
                    {
                        if (candidate.State == TransferTaskState.RetryPending &&
                            candidate.RetryStartedAt is { } retryStart && now - retryStart >= AutomaticRetryBudget)
                        {
                            await CommitLockedAsync(ReplaceTask(_snapshot, candidate.Id, current =>
                                TransferTaskStateMachine.Transition(current, TransferTaskState.Failed, now,
                                    RetryBudgetFailure(current.Failure))), CancellationToken.None).ConfigureAwait(false);
                            retryExpired = true;
                        }
                        else
                        {
                            await CommitLockedAsync(ReplaceTask(_snapshot, candidate.Id, _ => runningTask), CancellationToken.None)
                                .ConfigureAwait(false);
                            runtime = new RuntimeTransfer { Cancellation = new CancellationTokenSource() };
                            _running.Add(candidate.Id, runtime);
                            task = runningTask;
                        }
                    }
                    catch (Exception exception)
                    {
                        SuspendForPersistenceFailureLocked(candidate.Id, exception);
                        persistenceFailed = true;
                    }
                }
            }
            finally
            {
                _mutex.Release();
            }

            if (persistenceFailed || retryExpired) Publish();
            if (retryExpired) continue;
            if (task is null)
            {
                if (nextRetryAt is not null) ScheduleRetryWakeup(nextRetryAt.Value);
                return;
            }
            Publish(task.Id);
            _ = Task.Run(() => ExecuteAsync(task, runtime!));
        }
    }

    private async Task ExecuteAsync(TransferTaskRecord task, RuntimeTransfer runtime)
    {
        var context = new ExecutionContext(this, task.Id);
        try
        {
            await _executor.ExecuteAsync(context, runtime.Cancellation.Token).ConfigureAwait(false);
            await CompleteRunningAsync(task.Id, TransferTaskState.Completed, null, null).ConfigureAwait(false);
        }
        catch (Exception) when (runtime.Cancellation.IsCancellationRequested)
        {
            var current = FindTask(_snapshot, task.Id);
            if (runtime.RequestedStop == TransferTaskState.Cancelled && current.MultipartCheckpoint is { } checkpoint)
            {
                try
                {
                    await _executor.AbortMultipartAsync(context, CancellationToken.None).ConfigureAwait(false);
                    await CompleteRunningAsync(
                        task.Id, TransferTaskState.Cancelled, null, null, null, overrideMultipartCheckpoint: true)
                        .ConfigureAwait(false);
                }
                catch (Exception abortException)
                {
                    var failure = TransferFailureClassifier.Classify(abortException);
                    await CompleteRunningAsync(
                        task.Id,
                        TransferTaskState.CleanupPending,
                        failure,
                        null,
                        checkpoint with { CleanupPending = true },
                        overrideMultipartCheckpoint: true).ConfigureAwait(false);
                }
            }
            else
            {
                await CompleteRunningAsync(task.Id, runtime.RequestedStop, null, null).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            var failure = TransferFailureClassifier.Classify(exception);
            var current = FindTask(_snapshot, task.Id);
            if (failure.Retryable && current.AttemptCount < current.MaxAttempts)
            {
                var nextAttempt = _clock().Add(RetryBackoff.Calculate(
                    current.RetryBaseDelaySeconds, current.AttemptCount, 0.5 + Random.Shared.NextDouble() * 0.5));
                var retryStart = current.RetryStartedAt ?? _clock();
                if (nextAttempt - retryStart >= AutomaticRetryBudget)
                    await CompleteRunningAsync(task.Id, TransferTaskState.Failed, RetryBudgetFailure(failure), null).ConfigureAwait(false);
                else
                    await CompleteRunningAsync(task.Id, TransferTaskState.RetryPending, failure, nextAttempt).ConfigureAwait(false);
            }
            else
            {
                await CompleteRunningAsync(task.Id, TransferTaskState.Failed, failure, null).ConfigureAwait(false);
            }
        }
        finally
        {
            runtime.Cancellation.Dispose();
        }
    }

    private static TransferFailureInfo RetryBudgetFailure(TransferFailureInfo? failure) =>
        (failure ?? new TransferFailureInfo("", TransferFailureCategory.Timeout)) with
        {
            Message = "自动重试已达到 15 分钟时间预算，请手动重试。 " + failure?.SafeMessage,
            Retryable = true
        };

    private async Task CompleteRunningAsync(
        Guid taskId,
        TransferTaskState state,
        TransferFailureInfo? failure,
        DateTimeOffset? nextAttemptAt,
        MultipartUploadCheckpoint? multipartCheckpoint = null,
        bool overrideMultipartCheckpoint = false)
    {
        await _mutex.WaitAsync().ConfigureAwait(false);
        try
        {
            _running.Remove(taskId);
            var next = ReplaceTask(_snapshot, taskId, task =>
            {
                var transitioned = TransferTaskStateMachine.Transition(task, state, _clock(), failure);
                if (state == TransferTaskState.RetryPending)
                    transitioned = transitioned with { NextAttemptAt = nextAttemptAt, RetryStartedAt = task.RetryStartedAt ?? _clock() };
                if (overrideMultipartCheckpoint)
                    transitioned = transitioned with { MultipartCheckpoint = multipartCheckpoint };
                return transitioned;
            });
            try
            {
                await CommitLockedAsync(next, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                // The transfer has stopped, even when the terminal record cannot be saved.
                // Keep the last checkpoint (including upload ID), not the unsaved terminal state.
                SuspendForPersistenceFailureLocked(taskId, exception);
            }
        }
        finally
        {
            _mutex.Release();
        }
        Publish(_persistenceFailed ? null : taskId);
        await PumpAsync().ConfigureAwait(false);
    }

    private async Task UpdateCheckpointAsync(
        Guid taskId,
        long transferredBytes,
        DownloadCheckpoint? downloadCheckpoint,
        MultipartUploadCheckpoint? multipartCheckpoint,
        CancellationToken cancellationToken)
    {
        await _mutex.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var index = FindTaskIndex(_snapshot, taskId);
            var task = _snapshot.Tasks[index];
            if (task.State != TransferTaskState.Running) return;
            var bounded = Math.Clamp(transferredBytes, 0, task.TotalBytes);
            var updated = task with
            {
                TransferredBytes = bounded,
                DownloadCheckpoint = downloadCheckpoint,
                IntegritySummary = downloadCheckpoint is not null ? downloadCheckpoint.IntegritySummary : task.IntegritySummary,
                MultipartCheckpoint = multipartCheckpoint,
                UpdatedAt = _clock()
            };
            var next = ReplaceTaskAt(_snapshot, index, updated);
            // Only progress is coalesced. New remote uploads / download identities must be
            // durable before the executor sends data; every state transition flushes the rest.
            var newIdentity = task.MultipartCheckpoint?.UploadId != multipartCheckpoint?.UploadId ||
                task.MultipartCheckpoint?.CopyCompleted != multipartCheckpoint?.CopyCompleted ||
                task.DownloadCheckpoint?.IntegritySummary != downloadCheckpoint?.IntegritySummary ||
                task.DownloadCheckpoint?.TemporaryPath != downloadCheckpoint?.TemporaryPath ||
                task.DownloadCheckpoint?.ETag != downloadCheckpoint?.ETag ||
                task.DownloadCheckpoint?.VersionId != downloadCheckpoint?.VersionId ||
                task.DownloadCheckpoint?.RemoteLength != downloadCheckpoint?.RemoteLength ||
                task.DownloadCheckpoint?.SegmentSizeBytes != downloadCheckpoint?.SegmentSizeBytes ||
                downloadCheckpoint is not null &&
                downloadCheckpoint.CompletedBytes < (task.DownloadCheckpoint?.CompletedBytes ?? 0);
            var pendingBytes = _pendingCheckpointBytes + Math.Max(0, bounded - task.TransferredBytes);
            if (newIdentity || pendingBytes >= CheckpointSaveBytes ||
                _clock() - _lastCheckpointSaveAt >= CheckpointSaveInterval)
            {
                await CommitLockedAsync(next, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                // The executor has already flushed these bytes. A crash may replay at most
                // the coalesced tail; it must never acknowledge bytes not yet on disk.
                updated.Validate();
                _snapshot = next;
                _pendingCheckpointBytes = pendingBytes;
            }
        }
        finally
        {
            _mutex.Release();
        }
        Publish(taskId);
    }

    private async Task UpdateDestinationSnapshotAsync(
        Guid taskId,
        bool destinationExistedBeforeTransfer,
        CancellationToken cancellationToken)
    {
        await _mutex.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var task = FindTask(_snapshot, taskId);
            if (task.State != TransferTaskState.Running || task.DestinationExistedBeforeTransfer is not null)
                return;
            var next = ReplaceTask(_snapshot, taskId, current => current with
            {
                DestinationExistedBeforeTransfer = destinationExistedBeforeTransfer,
                UpdatedAt = _clock()
            });
            await CommitLockedAsync(next, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _mutex.Release();
        }
        Publish(taskId);
    }

    private void ScheduleRetryWakeup(DateTimeOffset nextAttemptAt)
    {
        var delay = nextAttemptAt - _clock();
        if (delay < TimeSpan.Zero) delay = TimeSpan.Zero;
        _ = WakeRetryAsync(delay, _lifetime.Token);
    }

    private async Task WakeRetryAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            await PumpAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task MutateAsync(
        Func<TransferStoreSnapshot, TransferStoreSnapshot> mutation,
        Guid? changedTaskId,
        CancellationToken cancellationToken)
    {
        await _mutex.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureInitialized();
            await CommitLockedAsync(mutation(_snapshot), cancellationToken).ConfigureAwait(false);
            // A user mutation (for example Resume/Retry) successfully saved the suspended
            // snapshot. Background completions alone must not restart the scheduler.
            _persistenceFailed = false;
        }
        finally
        {
            _mutex.Release();
        }
        Publish(changedTaskId);
    }

    private void SuspendForPersistenceFailureLocked(Guid taskId, Exception exception)
    {
        _persistenceFailed = true;
        var failure = new TransferFailureInfo(
            "队列持久化失败；当前状态仅在内存中，重启可能恢复到之前的检查点。修复存储后请继续任务。 " +
            SensitiveDataRedactor.Redact(exception.Message), TransferFailureCategory.LocalIo, Retryable: false);
        var now = _clock();
        _snapshot = _snapshot with
        {
            Tasks = _snapshot.Tasks.Select(task =>
                task.Id == taskId || task.State is TransferTaskState.Queued or TransferTaskState.RetryPending
                    ? task with
                    {
                        State = TransferTaskState.Interrupted, Failure = failure,
                        NextAttemptAt = null, UpdatedAt = now, CompletedAt = null
                    }
                    : task).ToArray()
        };
        foreach (var runtime in _running.Values)
        {
            runtime.RequestedStop = TransferTaskState.Paused;
            runtime.Cancellation.Cancel();
        }
    }

    private async Task CommitLockedAsync(TransferStoreSnapshot next, CancellationToken cancellationToken)
    {
        next.Validate();
        await _store.SaveAsync(next, cancellationToken).ConfigureAwait(false);
        _snapshot = next;
        _lastCheckpointSaveAt = _clock();
        _pendingCheckpointBytes = 0;
    }

    private void Publish(Guid? changedTaskId = null) =>
        Changed?.Invoke(this, new TransferQueueChangedEventArgs(_snapshot, changedTaskId));

    private static TransferStoreSnapshot ReplaceTask(
        TransferStoreSnapshot snapshot,
        Guid taskId,
        Func<TransferTaskRecord, TransferTaskRecord> update)
    {
        var index = FindTaskIndex(snapshot, taskId);
        return ReplaceTaskAt(snapshot, index, update(snapshot.Tasks[index]));
    }

    private static TransferStoreSnapshot ReplaceTaskAt(TransferStoreSnapshot snapshot, int index, TransferTaskRecord updated)
    {
        var tasks = snapshot.Tasks.ToArray();
        tasks[index] = updated;
        return snapshot with { Tasks = tasks };
    }

    private static TransferStoreSnapshot ReplaceBatch(
        TransferStoreSnapshot snapshot,
        Guid batchId,
        Func<TransferBatchRecord, TransferBatchRecord> update)
    {
        var found = false;
        var batches = snapshot.Batches.Select(batch =>
        {
            if (batch.Id != batchId) return batch;
            found = true;
            return update(batch);
        }).ToArray();
        if (!found) throw new KeyNotFoundException($"找不到传输批次：{batchId}");
        return snapshot with { Batches = batches };
    }

    private static TransferBatchRecord FindBatch(TransferStoreSnapshot snapshot, Guid batchId) =>
        snapshot.Batches.FirstOrDefault(batch => batch.Id == batchId)
        ?? throw new KeyNotFoundException($"找不到传输批次：{batchId}");

    private static int FindTaskIndex(TransferStoreSnapshot snapshot, Guid taskId)
    {
        for (var i = 0; i < snapshot.Tasks.Count; i++)
            if (snapshot.Tasks[i].Id == taskId) return i;
        throw new KeyNotFoundException($"找不到传输任务：{taskId}");
    }

    private static TransferTaskRecord FindTask(TransferStoreSnapshot snapshot, Guid taskId) =>
        snapshot.Tasks[FindTaskIndex(snapshot, taskId)];

    private static bool IsActive(TransferTaskRecord task) =>
        task.State is TransferTaskState.Queued or TransferTaskState.Running or TransferTaskState.RetryPending;

    private void EnsureInitialized()
    {
        ThrowIfDisposed();
        if (!_initialized) throw new InvalidOperationException("传输队列尚未初始化。");
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        await PauseAllAsync().ConfigureAwait(false);
        await WaitForIdleAsync().ConfigureAwait(false);
        _disposed = true;
        _lifetime.Cancel();
        _lifetime.Dispose();
        _mutex.Dispose();
    }
}

public static class TransferFailureClassifier
{
    public static TransferFailureInfo Classify(Exception exception)
    {
        if (exception is TransferExecutionException transfer) return transfer.Failure;
        var category = exception switch
        {
            TimeoutException => TransferFailureCategory.Timeout,
            TaskCanceledException => TransferFailureCategory.Timeout,
            HttpRequestException { StatusCode: HttpStatusCode.Unauthorized } => TransferFailureCategory.Authentication,
            HttpRequestException { StatusCode: HttpStatusCode.Forbidden } => TransferFailureCategory.Authorization,
            HttpRequestException { StatusCode: HttpStatusCode.NotFound } => TransferFailureCategory.NotFound,
            HttpRequestException { StatusCode: HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed } => TransferFailureCategory.Conflict,
            HttpRequestException { StatusCode: HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout } => TransferFailureCategory.Timeout,
            HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => TransferFailureCategory.Service,
            HttpRequestException request when request.StatusCode is { } status && (int)status >= 500 =>
                TransferFailureCategory.Service,
            HttpRequestException request when request.StatusCode is { } status && (int)status >= 400 =>
                TransferFailureCategory.Validation,
            HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } => TransferFailureCategory.Validation,
            HttpRequestException => TransferFailureCategory.Network,
            SocketException => TransferFailureCategory.Network,
            IOException io when io.InnerException is SocketException => TransferFailureCategory.Network,
            UnauthorizedAccessException => TransferFailureCategory.LocalIo,
            FileNotFoundException or DirectoryNotFoundException => TransferFailureCategory.NotFound,
            IOException => TransferFailureCategory.LocalIo,
            ArgumentException => TransferFailureCategory.Validation,
            OperationCanceledException => TransferFailureCategory.Cancelled,
            _ => TransferFailureCategory.Unknown
        };
        var responseStatus = (exception as HttpRequestException)?.StatusCode;
        var retryable = category is TransferFailureCategory.Network or TransferFailureCategory.Timeout ||
            responseStatus is HttpStatusCode.TooManyRequests or HttpStatusCode.InternalServerError or
                HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable;
        return new TransferFailureInfo(
            SensitiveDataRedactor.Redact(exception.Message),
            category,
            HttpStatusCode: (int?)responseStatus,
            Retryable: retryable);
    }
}
