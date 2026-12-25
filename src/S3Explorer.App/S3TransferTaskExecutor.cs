using S3Explorer.Core;

namespace S3Explorer.App;

internal sealed class S3TransferTaskExecutor(
    IProfileStore profiles,
    IS3StorageService storage,
    TransferRuntimeConfiguration runtime,
    ICdnConfigurationStore cdnConfigurationStore,
    SimpleFileLogger logger) : ITransferTaskExecutor
{
    public async Task ExecuteAsync(ITransferTaskExecutionContext context, CancellationToken cancellationToken)
    {
        try
        {
            await ExecuteTransferAsync(context, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // The queue's own cancellation must reach its pause/cancel handler.
            // A cancelled SDK request without that signal is a request timeout.
            var failure = exception is OperationCanceledException
                ? new TransferFailureInfo("对象存储请求超时。", TransferFailureCategory.Timeout, Retryable: true)
                : TransferFailureClassifier.Classify(exception);
            var decision = TransferTaskStateMachine.CheckRemoteWriteRetry(context.Task, failure);
            if (ReferenceEquals(failure, decision) && exception is not OperationCanceledException) throw;
            throw new TransferExecutionException(decision, exception);
        }
    }

    private async Task ExecuteTransferAsync(ITransferTaskExecutionContext context, CancellationToken cancellationToken)
    {
        var task = context.Task;
        var profile = await ResolveProfileAsync(task, cancellationToken).ConfigureAwait(false);
        var transfer = runtime.CreateContext(context);
        // Discovery-time conflict checks are advisory. Enforce the selected policy again
        // in the atomic destination write, including server-side copy and move.
        transfer = transfer with
        {
            Options = transfer.Options with { AllowDestinationOverwrite = task.ConflictPolicy == ObjectConflictPolicy.Overwrite }
        };
        using var sleepLease = WindowsSleepInhibitor.Acquire();

        switch (task.Direction)
        {
            case TransferDirection.Upload:
                if (!File.Exists(task.LocalPath))
                    throw new FileNotFoundException("上传源文件不存在。", task.LocalPath);
                await CaptureDestinationSnapshotAsync(context, profile, cancellationToken)
                    .ConfigureAwait(false);
                await storage.UploadFileAsync(
                    profile, task.Bucket, task.ObjectKey, task.LocalPath, task.StorageClass, transfer, cancellationToken)
                    .ConfigureAwait(false);
                return;

            case TransferDirection.Download:
                var directory = Path.GetDirectoryName(task.LocalPath);
                if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
                if (string.IsNullOrWhiteSpace(task.VersionId))
                    await storage.DownloadFileAsync(
                        profile, task.Bucket, task.ObjectKey, task.LocalPath, transfer, cancellationToken)
                        .ConfigureAwait(false);
                else
                    await storage.DownloadObjectVersionAsync(
                        profile, task.Bucket, task.ObjectKey, task.VersionId,
                        task.LocalPath, transfer, cancellationToken).ConfigureAwait(false);
                return;

            case TransferDirection.Copy:
                if (task.IsCrossConnectionCopy)
                {
                    var destination = await ResolveProfileAsync(task, cancellationToken, destination: true).ConfigureAwait(false);
                    await storage.CopyObjectAcrossConnectionsAsync(
                        profile, task.Bucket, task.ObjectKey, destination,
                        task.DestinationBucket, task.DestinationObjectKey, transfer, cancellationToken)
                        .ConfigureAwait(false);
                }
                else
                    await storage.CopyObjectAsync(
                        profile, task.Bucket, task.ObjectKey,
                        task.DestinationBucket, task.DestinationObjectKey, transfer, cancellationToken)
                        .ConfigureAwait(false);
                context.ReportProgress(new TransferProgress(task.TotalBytes, task.TotalBytes));
                return;

            case TransferDirection.Move:
                await storage.MoveObjectAsync(
                    profile, task.Bucket, task.ObjectKey,
                    task.DestinationBucket, task.DestinationObjectKey, transfer, cancellationToken)
                    .ConfigureAwait(false);
                context.ReportProgress(new TransferProgress(task.TotalBytes, task.TotalBytes));
                return;

            case TransferDirection.DeleteRemote:
                await storage.DeleteObjectsAsync(profile, task.Bucket, [task.ObjectKey], cancellationToken)
                    .ConfigureAwait(false);
                context.ReportProgress(new TransferProgress(0, 0));
                return;

            case TransferDirection.DeleteLocal:
                if (File.Exists(task.LocalPath))
                    File.Delete(task.LocalPath);
                context.ReportProgress(new TransferProgress(0, 0));
                return;

            default:
                throw new InvalidOperationException($"不支持的传输方向：{task.Direction}");
        }
    }

    private async Task CaptureDestinationSnapshotAsync(
        ITransferTaskExecutionContext context,
        ConnectionProfile profile,
        CancellationToken cancellationToken)
    {
        var task = context.Task;
        if (task.DestinationExistedBeforeTransfer is not null)
            return;

        try
        {
            var configuration = await cdnConfigurationStore.LoadAsync(cancellationToken).ConfigureAwait(false);
            if (!CdnUploadAutomationCoordinator.RequiresDestinationSnapshot(
                    configuration, task.ProfileId, task.Bucket, task.ObjectKey))
                return;

            var existed = await storage.ObjectExistsAsync(
                profile, task.Bucket, task.ObjectKey, cancellationToken).ConfigureAwait(false);
            await context.UpdateDestinationSnapshotAsync(existed, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.Error(
                $"CDN upload destination snapshot failed profile={profile.Name} bucket={task.Bucket} key={task.ObjectKey}",
                exception);
        }
    }

    public async Task AbortMultipartAsync(
        ITransferTaskExecutionContext context,
        CancellationToken cancellationToken)
    {
        var task = context.Task;
        var checkpoint = task.MultipartCheckpoint;
        if (checkpoint is null) return;
        var profile = await ResolveProfileAsync(task, cancellationToken, destination: task.IsCrossConnectionCopy).ConfigureAwait(false);
        await storage.AbortMultipartUploadAsync(
            profile,
            string.IsNullOrWhiteSpace(checkpoint.Bucket)
                ? task.Direction is TransferDirection.Copy or TransferDirection.Move ? task.DestinationBucket : task.Bucket
                : checkpoint.Bucket,
            string.IsNullOrEmpty(checkpoint.ObjectKey)
                ? task.Direction is TransferDirection.Copy or TransferDirection.Move ? task.DestinationObjectKey : task.ObjectKey
                : checkpoint.ObjectKey,
            checkpoint.UploadId,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<ConnectionProfile> ResolveProfileAsync(
        TransferTaskRecord task,
        CancellationToken cancellationToken,
        bool destination = false)
    {
        var id = destination ? task.EffectiveDestinationProfileId : task.ProfileId;
        var name = destination ? task.DestinationProfileName ?? task.ProfileName : task.ProfileName;
        var available = await profiles.LoadAsync(cancellationToken).ConfigureAwait(false);
        return available.FirstOrDefault(item => item.Id == id)
            ?? throw new InvalidOperationException($"找不到传输任务引用的{(destination ? "目标" : "源")}连接：{name} ({id})");
    }
}
