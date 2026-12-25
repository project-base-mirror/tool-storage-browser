using System.Diagnostics;
using System.Net;
using Amazon.S3;
using Amazon.S3.Model;
using Amazon.S3.Transfer;
using S3Explorer.Core;
using CoreBucketInfo = S3Explorer.Core.BucketInfo;

namespace S3Explorer.Infrastructure.S3;

public sealed partial class S3StorageService : IS3StorageService
{
    internal const long MaximumSingleUploadBytes = 5L * 1024 * 1024 * 1024;
    private const long MaximumSingleCopyBytes = 5L * 1024 * 1024 * 1024;

    private readonly S3ClientFactory _factory;

    public S3StorageService(S3ClientFactory factory) => _factory = factory;

    public async Task<ConnectionTestResult> TestConnectionAsync(ConnectionProfile profile, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var credentialSource = profile.CredentialSourceDisplayName;
        AwsCredentialResolution? credentialResolution = null;
        using var connectionTimeout = CreateConnectionTimeout(profile, cancellationToken);
        try
        {
            var creation = _factory.CreateResolved(profile, allowInteractiveSso: true);
            credentialResolution = creation.CredentialResolution;
            credentialSource = creation.CredentialResolution.DisplayName;
            using var client = creation.Client;
            var response = await client.ListBucketsAsync(connectionTimeout.Token).ConfigureAwait(false);
            stopwatch.Stop();
            var bucketCount = (response.Buckets ?? [])
                .Select(bucket => bucket.BucketName)
                .Concat(profile.KnownBuckets)
                .Distinct(StringComparer.Ordinal)
                .Count();
            return new(true, stopwatch.Elapsed, bucketCount,
                $"连接成功，发现或配置了 {bucketCount} 个 Bucket。",
                CredentialSource: creation.CredentialResolution.DisplayName,
                AwsIdentity: creation.CredentialResolution.GetCurrentIdentity());
        }
        catch (AmazonS3Exception ex) when (S3CompatibilityPolicy.IsRestrictedListBuckets(ex))
        {
            // A denied global listing proves reachability, not valid credentials.
            // A successful authenticated read of a configured bucket can verify the
            // restricted account without requiring global ListAllMyBuckets access.
            string? verificationError = null;
            foreach (var bucket in profile.KnownBuckets)
            {
                try
                {
                    using var client = _factory.Create(profile);
                    await client.ListObjectsV2Async(new ListObjectsV2Request
                    {
                        BucketName = bucket,
                        MaxKeys = 1
                    }, connectionTimeout.Token).ConfigureAwait(false);
                    stopwatch.Stop();
                    return new(true, stopwatch.Elapsed, profile.KnownBuckets.Count,
                        $"已验证配置 Bucket {bucket} 的读取权限；当前凭据无权列出全部 Bucket。",
                        CredentialSource: credentialSource, AwsIdentity: credentialResolution?.GetCurrentIdentity());
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    verificationError = "Bucket 权限验证超时。";
                    break;
                }
                catch (Exception verificationException) when (verificationException is not OperationCanceledException)
                {
                    verificationError = SensitiveDataRedactor.Redact(verificationException.Message);
                }
            }
            stopwatch.Stop();
            return new(false, stopwatch.Elapsed, profile.KnownBuckets.Count,
                "已到达 S3 服务，但身份与 Bucket 权限尚未验证，不能确认连接成功。" +
                (verificationError is null ? " 请配置可读取的 Bucket。" : " " + verificationError),
                (int)ex.StatusCode, ex.ErrorCode, ex.RequestId,
                credentialSource, credentialResolution?.GetCurrentIdentity());
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && connectionTimeout.IsCancellationRequested)
        {
            stopwatch.Stop();
            return new(false, stopwatch.Elapsed, 0, $"连接超时（{profile.ConnectionTimeoutSeconds} 秒）。", null, "ConnectionTimeout",
                CredentialSource: credentialSource, AwsIdentity: credentialResolution?.GetCurrentIdentity());
        }
        catch (AmazonS3Exception ex)
        {
            stopwatch.Stop();
            var reachedServer = ex.StatusCode != 0;
            var message = reachedServer
                ? $"请求已到达服务器，但操作失败：{ex.ErrorCode} - {SensitiveDataRedactor.Redact(ex.Message)}"
                : SensitiveDataRedactor.Redact(ex.Message);
            return new(false, stopwatch.Elapsed, 0, message, (int)ex.StatusCode, ex.ErrorCode, ex.RequestId,
                credentialSource, credentialResolution?.GetCurrentIdentity());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            stopwatch.Stop();
            return new(false, stopwatch.Elapsed, 0, SensitiveDataRedactor.Redact(ex.Message), CredentialSource: credentialSource,
                AwsIdentity: credentialResolution?.GetCurrentIdentity());
        }
    }

    public async Task<IReadOnlyList<CoreBucketInfo>> ListBucketsAsync(ConnectionProfile profile, CancellationToken cancellationToken)
    {
        using var connectionTimeout = CreateConnectionTimeout(profile, cancellationToken);
        try
        {
            using var client = _factory.Create(profile);
            var response = await client.ListBucketsAsync(connectionTimeout.Token).ConfigureAwait(false);
            return (response.Buckets ?? [])
                .Select(bucket => new CoreBucketInfo(bucket.BucketName, bucket.CreationDate))
                .Concat(profile.KnownBuckets.Select(bucket => new CoreBucketInfo(bucket, null, IsConfigured: true)))
                .GroupBy(bucket => bucket.Name, StringComparer.Ordinal)
                .Select(group => group.First())
                .OrderBy(bucket => bucket.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (AmazonS3Exception ex) when (S3CompatibilityPolicy.IsRestrictedListBuckets(ex) && profile.KnownBuckets.Count > 0)
        {
            return profile.KnownBuckets
                .Select(bucket => new CoreBucketInfo(bucket, null, IsConfigured: true))
                .OrderBy(bucket => bucket.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && connectionTimeout.IsCancellationRequested)
        {
            throw new TimeoutException($"连接在 {profile.ConnectionTimeoutSeconds} 秒内未响应。");
        }
    }

    private static CancellationTokenSource CreateConnectionTimeout(ConnectionProfile profile, CancellationToken cancellationToken)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        source.CancelAfter(TimeSpan.FromSeconds(profile.ConnectionTimeoutSeconds));
        return source;
    }

    public async Task<PagedObjectResult> ListObjectsAsync(
        ConnectionProfile profile,
        string bucket,
        string prefix,
        string? continuationToken,
        int pageSize,
        CancellationToken cancellationToken)
    {
        using var client = _factory.Create(profile);
        return await ListObjectsCoreAsync(client, bucket, prefix, continuationToken, pageSize, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<PagedObjectResult> ListObjectsCoreAsync(
        IAmazonS3 client, string bucket, string prefix, string? continuationToken, int pageSize,
        CancellationToken cancellationToken)
    {
        var response = await client.ListObjectsV2Async(new ListObjectsV2Request
        {
            BucketName = bucket,
            Prefix = prefix,
            Delimiter = "/",
            ContinuationToken = continuationToken,
            MaxKeys = Math.Clamp(pageSize, 1, 1000)
        }, cancellationToken).ConfigureAwait(false);

        var directories = (response.CommonPrefixes ?? []).Select(commonPrefix => new S3ObjectEntry(
            commonPrefix,
            S3Path.DisplayName(commonPrefix, true),
            0,
            true,
            null,
            string.Empty));

        var objects = (response.S3Objects ?? [])
            .Where(item => !prefix.EndsWith('/') || !string.Equals(item.Key, prefix, StringComparison.Ordinal))
            .Select(item => new S3ObjectEntry(
                item.Key,
                S3Path.DisplayName(item.Key, false),
                item.Size.GetValueOrDefault(),
                false,
                item.LastModified,
                item.StorageClass?.Value ?? "STANDARD",
                item.ETag,
                null,
                item.Owner?.DisplayName ?? item.Owner?.Id));

        var items = directories.Concat(objects)
            .OrderByDescending(item => item.IsDirectory)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new(items, response.NextContinuationToken, response.IsTruncated == true);
    }

    public async Task<PagedObjectResult> ListObjectsForDeletionAsync(
        ConnectionProfile profile,
        string bucket,
        string prefix,
        string? continuationToken,
        int pageSize,
        CancellationToken cancellationToken)
    {
        using var client = _factory.Create(profile);
        // No delimiter and no prefix-object filtering: directory markers are real
        // objects and must be retained in destructive or lossless-transfer listings.
        var response = await client.ListObjectsV2Async(new ListObjectsV2Request
        {
            BucketName = bucket,
            Prefix = prefix,
            ContinuationToken = continuationToken,
            MaxKeys = Math.Clamp(pageSize, 1, 1000)
        }, cancellationToken).ConfigureAwait(false);
        var items = (response.S3Objects ?? []).Select(item => new S3ObjectEntry(
            item.Key, S3Path.DisplayName(item.Key, false), item.Size.GetValueOrDefault(),
            false, item.LastModified, item.StorageClass?.Value ?? "STANDARD", item.ETag))
            .ToArray();
        return new(items, response.NextContinuationToken, response.IsTruncated == true);
    }

    public async Task<PagedObjectVersionResult> ListObjectVersionsAsync(
        ConnectionProfile profile,
        string bucket,
        string prefix,
        string? keyMarker,
        string? versionIdMarker,
        int pageSize,
        CancellationToken cancellationToken)
    {
        EnsureBucketFeature(S3ProviderCapabilityRegistry.For(profile.ServiceType).Object.VersionOperations, "对象版本列表");
        using var client = _factory.Create(profile);
        var response = await client.ListVersionsAsync(new ListVersionsRequest
        {
            BucketName = bucket,
            Prefix = string.IsNullOrEmpty(prefix) ? null : prefix,
            KeyMarker = string.IsNullOrEmpty(keyMarker) ? null : keyMarker,
            VersionIdMarker = string.IsNullOrWhiteSpace(versionIdMarker) ? null : versionIdMarker,
            MaxKeys = Math.Clamp(pageSize, 1, 1000)
        }, cancellationToken).ConfigureAwait(false);
        var items = (response.Versions ?? []).Select(item =>
        {
            var isDeleteMarker = item.IsDeleteMarker == true;
            return new ObjectVersionEntry(
                item.Key,
                item.VersionId ?? string.Empty,
                item.IsLatest == true,
                isDeleteMarker,
                isDeleteMarker ? 0 : item.Size.GetValueOrDefault(),
                item.LastModified,
                isDeleteMarker ? null : item.ETag,
                isDeleteMarker ? string.Empty : item.StorageClass?.Value ?? "STANDARD");
        })
            .OrderBy(item => item.Key, StringComparer.Ordinal)
            .ThenByDescending(item => item.LastModified)
            .ToArray();
        var isTruncated = response.IsTruncated == true;
        if (isTruncated && string.IsNullOrWhiteSpace(response.NextKeyMarker))
            throw new InvalidOperationException("ListObjectVersions 返回了无效的下一页 Key Marker。");
        return new PagedObjectVersionResult(
            items,
            isTruncated ? response.NextKeyMarker : null,
            isTruncated ? response.NextVersionIdMarker : null,
            isTruncated);
    }

    internal static bool UseSingleUpload(long length, long requestedThreshold) =>
        length < Math.Min(requestedThreshold, MaximumSingleUploadBytes);

    internal static ServerSideEncryptionMethod? RequiredUploadEncryption(TransferExecutionOptions options) =>
        options.RequireSseS3Encryption ? ServerSideEncryptionMethod.AES256 : null;

    public async Task UploadFileAsync(
        ConnectionProfile profile,
        string bucket,
        string key,
        string localPath,
        string storageClass,
        TransferOperationContext transferContext,
        CancellationToken cancellationToken) =>
        await UploadFileAsync(
            profile, bucket, key, localPath, storageClass, ObjectWriteHeaders.Empty,
            transferContext, cancellationToken).ConfigureAwait(false);

    public async Task UploadFileAsync(
        ConnectionProfile profile,
        string bucket,
        string key,
        string localPath,
        string storageClass,
        ObjectWriteHeaders headers,
        TransferOperationContext transferContext,
        CancellationToken cancellationToken)
    {
        transferContext.Options.Validate();
        headers = headers.ValidateAndNormalize();
        var file = new FileInfo(localPath);
        if (!file.Exists)
            throw new FileNotFoundException("上传源文件不存在。", localPath);
        S3UploadCompatibility.ValidateEndpoint(profile);
        if (transferContext.Options.RequireSseS3Encryption && profile.ServiceType is not (S3ServiceType.AmazonS3 or S3ServiceType.MinIO))
            throw new TransferExecutionException(new TransferFailureInfo(
                "此服务商尚无可靠的显式 AES256 保留路径；保留本地编辑，不执行替换。", TransferFailureCategory.Validation));
        var conditionalUpload = SupportsUploadConditions(profile,
            multipart: !UseSingleUpload(file.Length, transferContext.Options.MultipartThresholdBytes));
        if (transferContext.Options.ExpectedDestinationETag is not null && !conditionalUpload)
            throw new TransferExecutionException(new TransferFailureInfo(
                "此服务商/上传方式不支持按原版本保存编辑；请下载后作为普通文件上传。", TransferFailureCategory.Validation));

        try
        {
            using var client = _factory.Create(profile);
            if (UseSingleUpload(file.Length, transferContext.Options.MultipartThresholdBytes))
            {
                if (!conditionalUpload && !transferContext.Options.AllowDestinationOverwrite)
                    await CheckUploadDestinationAsync(client, bucket, key, transferContext, cancellationToken).ConfigureAwait(false);
                await using var source = new FileStream(
                    localPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    128 * 1024,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                long transferred = 0;
                await using var throttled = new ThrottledReadStream(
                    source,
                    transferContext.BandwidthLimiter,
                    TransferDirection.Upload,
                    bytes =>
                    {
                        transferred += bytes;
                        transferContext.ReportProgress(new TransferProgress(transferred, file.Length));
                    },
                    leaveOpen: false);

                var request = new PutObjectRequest
                {
                    BucketName = bucket,
                    Key = key,
                    IfNoneMatch = conditionalUpload && !transferContext.Options.AllowDestinationOverwrite ? "*" : null,
                    IfMatch = transferContext.Options.ExpectedDestinationETag,
                    ServerSideEncryptionMethod = RequiredUploadEncryption(transferContext.Options),
                    InputStream = throttled,
                    AutoCloseStream = false,
                    WebsiteRedirectLocation = headers.WebsiteRedirectLocation,
                    // The SDK serializes an empty list as x-amz-tagging: ""; omit it instead.
                    TagSet = headers.Tags is { Count: > 0 } ? [] : null
                };
                var resolvedStorageClass = S3CompatibilityPolicy.ResolveStorageClass(storageClass);
                if (resolvedStorageClass is not null)
                    request.StorageClass = resolvedStorageClass;
                ApplyWriteHeaders(request.Headers, request.Metadata, request.TagSet, headers);
                await S3UploadCompatibility.PrepareAsync(profile, request, source, cancellationToken).ConfigureAwait(false);
                using var requestLease = await transferContext.RequestBudget.EnterAsync(cancellationToken).ConfigureAwait(false);
                await client.PutObjectAsync(request, cancellationToken).ConfigureAwait(false);
                transferContext.ReportProgress(new TransferProgress(file.Length, file.Length));
                return;
            }

            await UploadMultipartFileAsync(
                client, bucket, key, file, storageClass, headers, transferContext, cancellationToken, profile)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw ToTransferException(exception);
        }
    }

    // Keep conditional writes where supported. Other S3 services use the ordinary
    // existence-check/upload workflow; that check does not guarantee atomicity.
    private static bool SupportsUploadConditions(ConnectionProfile? profile, bool multipart) =>
        profile is null || profile.ServiceType is S3ServiceType.AmazonS3 or S3ServiceType.MinIO ||
        (profile.ServiceType == S3ServiceType.CloudflareR2 && !multipart);

    private static async Task CheckUploadDestinationAsync(
        IAmazonS3 client, string bucket, string key, TransferOperationContext context,
        CancellationToken cancellationToken)
    {
        using var lease = await context.RequestBudget.EnterAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await client.GetObjectMetadataAsync(bucket, key, cancellationToken).ConfigureAwait(false);
        }
        catch (AmazonS3Exception exception) when (IsObjectNotFound(exception))
        {
            return;
        }
        throw new TransferExecutionException(new TransferFailureInfo(
            $"传输目标已存在：{key}；请选择覆盖、跳过或重命名。", TransferFailureCategory.Conflict));
    }

    public async Task PutObjectAclAsync(
        ConnectionProfile profile,
        string bucket,
        string key,
        ObjectAclMode mode,
        CancellationToken cancellationToken)
    {
        EnsureBucketFeature(
            S3ProviderCapabilityRegistry.For(profile.ServiceType).Object.Acl,
            "对象 ACL");
        if (string.IsNullOrWhiteSpace(bucket))
            throw new ArgumentException("Bucket 不能为空。", nameof(bucket));
        if (string.IsNullOrEmpty(key))
            throw new ArgumentException("对象 Key 不能为空。", nameof(key));

        if (profile.ServiceType == S3ServiceType.MinIO && mode == ObjectAclMode.PublicRead)
            throw new NotSupportedException("MinIO 不支持公开读取 ACL；请显式配置 Bucket Policy。");
        using var client = _factory.Create(profile);
        try
        {
            await client.PutObjectAclAsync(new PutObjectAclRequest
            {
                BucketName = bucket,
                Key = key,
                ACL = mode == ObjectAclMode.PublicRead
                    ? S3CannedACL.PublicRead
                    : S3CannedACL.Private
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (AmazonS3Exception exception) when (
            string.Equals(exception.ErrorCode, "AccessControlListNotSupported", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "对象存储已禁用对象 ACL（常见于 Bucket Owner Enforced）。请使用 CDN 源站鉴权，或由管理员显式配置只读访问；程序不会自动修改 Bucket Policy 或 Public Access Block。",
                exception);
        }
    }

    public Task DownloadFileAsync(
        ConnectionProfile profile,
        string bucket,
        string key,
        string localPath,
        TransferOperationContext transferContext,
        CancellationToken cancellationToken) =>
        DownloadFileInternalAsync(
            profile, bucket, key, null, localPath, transferContext, cancellationToken);

    public Task DownloadObjectVersionAsync(
        ConnectionProfile profile,
        string bucket,
        string key,
        string versionId,
        string localPath,
        TransferOperationContext transferContext,
        CancellationToken cancellationToken)
    {
        EnsureBucketFeature(
            S3ProviderCapabilityRegistry.For(profile.ServiceType).Object.VersionOperations,
            "对象版本下载");
        if (string.IsNullOrWhiteSpace(versionId))
            throw new ArgumentException("Version ID 不能为空。", nameof(versionId));
        return DownloadFileInternalAsync(
            profile, bucket, key, versionId, localPath, transferContext, cancellationToken);
    }

    private async Task DownloadFileInternalAsync(
        ConnectionProfile profile,
        string bucket,
        string key,
        string? versionId,
        string localPath,
        TransferOperationContext transferContext,
        CancellationToken cancellationToken,
        Action? onCommitted = null)
    {
        transferContext.Options.Validate();
        var temporaryPath = transferContext.DownloadCheckpoint?.TemporaryPath ?? ResumableDownloadFile.TemporaryPath(localPath);

        var ownsTemporaryPath = false;
        void ReleaseTemporaryPath()
        {
            ownsTemporaryPath = false;
            onCommitted?.Invoke();
        }
        try
        {
            using var client = _factory.Create(profile);
            var metadata = await GetDownloadMetadataAsync(client, profile.ServiceType, bucket, key,
                versionId, cancellationToken).ConfigureAwait(false);

            var maximumDownloadBytes = transferContext.Options.MaximumDownloadBytes;
            if (maximumDownloadBytes > 0 && metadata.ContentLength > maximumDownloadBytes)
                throw new TransferExecutionException(new TransferFailureInfo(
                    $"远端对象大小 {metadata.ContentLength} bytes 超过本次下载上限 {maximumDownloadBytes} bytes。",
                    TransferFailureCategory.Validation,
                    Retryable: false));

            var remote = CreateDownloadIdentity(metadata);
            if (transferContext.Options.RequireFullObjectChecksum && SelectDownloadChecksum(remote).Value is null)
                throw new TransferExecutionException(new TransferFailureInfo(
                    "严格校验已停止下载。服务端未返回支持的 FULL_OBJECT 校验值，请检查对象校验信息和读取权限。",
                    TransferFailureCategory.Validation, Retryable: false));

            EnsureDownloadSpace(temporaryPath, remote.Length, transferContext.DownloadCheckpoint is not null);
            temporaryPath = ResumableDownloadFile.ReserveTemporaryPath(localPath, transferContext.DownloadCheckpoint);
            ownsTemporaryPath = true;
            transferContext = transferContext with
            {
                DownloadCheckpoint = transferContext.DownloadCheckpoint ?? new DownloadCheckpoint(
                    temporaryPath, 0, remote.Length, remote.ETag, remote.VersionId)
            };
            var segmentSize = Math.Max(32L * 1024 * 1024, transferContext.Options.PartSizeBytes);
            if (transferContext.Options.MultipartConcurrency > 1 &&
                remote.Length >= Math.Max(transferContext.Options.MultipartThresholdBytes, segmentSize * 2) &&
                (!string.IsNullOrWhiteSpace(remote.ETag) || !string.IsNullOrWhiteSpace(remote.VersionId)))
            {
                try
                {
                    await DownloadParallelAsync(
                        client, bucket, key, localPath, remote, segmentSize, transferContext, cancellationToken,
                        onCommitted: ReleaseTemporaryPath)
                        .ConfigureAwait(false);
                    return;
                }
                catch (ParallelRangeNotSupportedException)
                {
                    // A compatible endpoint may ignore Range. All workers have stopped before
                    // restarting a single-stream download; sparse bytes are never trusted.
                    await DownloadFileInternalAsync(profile, bucket, key, versionId, localPath,
                        transferContext with
                        {
                            Options = transferContext.Options with { MultipartConcurrency = 1 },
                            DownloadCheckpoint = new DownloadCheckpoint(temporaryPath, 0, 0)
                        }, cancellationToken, onCommitted: ReleaseTemporaryPath).ConfigureAwait(false);
                    return;
                }
            }

            var temporaryExists = File.Exists(temporaryPath);
            var temporaryLength = temporaryExists ? new FileInfo(temporaryPath).Length : 0;
            var decision = DownloadResumePlanner.Decide(
                temporaryExists,
                temporaryLength,
                transferContext.DownloadCheckpoint,
                remote);

            ResumableDownloadFile.Prepare(
                temporaryPath,
                decision.ResetTemporaryFile,
                decision.Offset);

            var completed = decision.Offset;
            var checkpoint = new DownloadCheckpoint(
                temporaryPath,
                completed,
                remote.Length,
                remote.ETag,
                remote.VersionId);
            await transferContext.UpdateCheckpointAsync(
                completed,
                checkpoint,
                transferContext.MultipartCheckpoint,
                cancellationToken).ConfigureAwait(false);
            transferContext.ReportProgress(new TransferProgress(completed, remote.Length));

            if (completed < remote.Length)
            {
                var request = new GetObjectRequest
                {
                    BucketName = bucket,
                    Key = key,
                    VersionId = remote.VersionId ?? versionId,
                    EtagToMatch = remote.ETag,
                    ByteRange = maximumDownloadBytes > 0
                        ? new ByteRange(completed, Math.Min(remote.Length, maximumDownloadBytes) - 1)
                        : completed > 0 ? new ByteRange(completed, remote.Length - 1) : null
                };
                using var requestLease = await transferContext.RequestBudget.EnterAsync(cancellationToken).ConfigureAwait(false);
                using var response = await client.GetObjectAsync(request, cancellationToken).ConfigureAwait(false);
                if (completed > 0)
                    ValidateRangeResponse(response, completed, remote.Length - 1, remote);
                if (maximumDownloadBytes > 0 && response.ContentLength > maximumDownloadBytes - completed)
                    throw new TransferExecutionException(new TransferFailureInfo(
                        $"远端响应超过本次下载上限 {maximumDownloadBytes} bytes。",
                        TransferFailureCategory.Validation,
                        Retryable: false));
                if (!SameIdentity(metadata.ETag, response.ETag) ||
                    !SameIdentity(metadata.VersionId, response.VersionId))
                {
                    throw new TransferExecutionException(new TransferFailureInfo(
                        "下载期间远端对象身份发生变化，将在下次重试时重新校验断点。",
                        TransferFailureCategory.Conflict,
                        Retryable: true));
                }

                await using var destination = new FileStream(
                    temporaryPath,
                    FileMode.Open,
                    FileAccess.Write,
                    FileShare.Read,
                    128 * 1024,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                destination.Position = completed;
                var buffer = new byte[128 * 1024];
                var bytesSinceCheckpoint = 0L;
                while (true)
                {
                    if (maximumDownloadBytes > 0 && completed >= maximumDownloadBytes)
                    {
                        await VerifyBoundedDownloadEndAsync(response.ResponseStream, cancellationToken).ConfigureAwait(false);
                        break;
                    }
                    var readBuffer = BoundedDownloadReadLength(buffer.Length, maximumDownloadBytes, completed);
                    var read = await response.ResponseStream
                        .ReadAsync(buffer.AsMemory(0, readBuffer), cancellationToken)
                        .ConfigureAwait(false);
                    if (read == 0)
                        break;

                    if (maximumDownloadBytes > 0 && completed > maximumDownloadBytes - read)
                        throw new TransferExecutionException(new TransferFailureInfo(
                            $"远端响应在传输期间超过本次下载上限 {maximumDownloadBytes} bytes。",
                            TransferFailureCategory.Validation,
                            Retryable: false));

                    await transferContext.BandwidthLimiter
                        .WaitAsync(TransferDirection.Download, read, cancellationToken)
                        .ConfigureAwait(false);
                    await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken)
                        .ConfigureAwait(false);
                    completed += read;
                    bytesSinceCheckpoint += read;
                    transferContext.ReportProgress(new TransferProgress(completed, remote.Length));

                    if (bytesSinceCheckpoint >= 32L * 1024 * 1024)
                    {
                        await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
                        destination.Flush(flushToDisk: true);
                        checkpoint = checkpoint with { CompletedBytes = completed };
                        await transferContext.UpdateCheckpointAsync(
                            completed,
                            checkpoint,
                            transferContext.MultipartCheckpoint,
                            cancellationToken).ConfigureAwait(false);
                        bytesSinceCheckpoint = 0;
                    }
                }

                await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
                destination.Flush(flushToDisk: true);
            }

            checkpoint = checkpoint with { CompletedBytes = completed };
            await transferContext.UpdateCheckpointAsync(
                completed,
                checkpoint,
                transferContext.MultipartCheckpoint,
                cancellationToken).ConfigureAwait(false);
            var integrity = await VerifyDownloadBeforeCommitAsync(temporaryPath, remote, checkpoint, transferContext, cancellationToken).ConfigureAwait(false);
            checkpoint = checkpoint with { IntegritySummary = integrity };
            await transferContext.UpdateCheckpointAsync(completed, checkpoint, transferContext.MultipartCheckpoint, cancellationToken).ConfigureAwait(false);
            ResumableDownloadFile.Commit(temporaryPath, localPath, remote.Length, transferContext.Options.AllowDestinationOverwrite);
            // The scratch name is no longer ours once Commit moves its file.
            ReleaseTemporaryPath();
            transferContext.ReportProgress(new TransferProgress(remote.Length, remote.Length));
        }
        catch (ParallelRangeNotSupportedException)
        {
            await DownloadFileInternalAsync(profile, bucket, key, versionId, localPath,
                transferContext with
                {
                    Options = transferContext.Options with { MultipartConcurrency = 1 },
                    DownloadCheckpoint = new DownloadCheckpoint(temporaryPath, 0, 0)
                }, cancellationToken, onCommitted: ReleaseTemporaryPath).ConfigureAwait(false);
        }
        catch (IOException exception) when (IsDownloadDiskFull(exception))
        {
            throw new TransferExecutionException(new TransferFailureInfo(
                "下载写入失败，目标磁盘空间或用户配额不足。请释放空间后重试。",
                TransferFailureCategory.LocalIo, Retryable: false), exception);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw ToTransferException(exception);
        }
        finally
        {
            if (!transferContext.Options.RetainFailedTransferState && ownsTemporaryPath)
                File.Delete(temporaryPath);
        }

    }

    public async Task<IReadOnlyList<IncompleteMultipartUpload>> ListIncompleteMultipartUploadsAsync(
        ConnectionProfile profile,
        string bucket,
        string? prefix,
        DateTimeOffset? initiatedBefore,
        CancellationToken cancellationToken)
    {
        using var client = _factory.Create(profile);
        var uploads = new List<IncompleteMultipartUpload>();
        string? keyMarker = null;
        string? uploadIdMarker = null;
        do
        {
            var response = await client.ListMultipartUploadsAsync(new ListMultipartUploadsRequest
            {
                BucketName = bucket,
                Prefix = string.IsNullOrEmpty(prefix) ? null : prefix,
                KeyMarker = keyMarker,
                UploadIdMarker = uploadIdMarker,
                MaxUploads = 1000
            }, cancellationToken).ConfigureAwait(false);

            foreach (var upload in response.MultipartUploads ?? [])
            {
                var initiated = upload.Initiated is { } initiatedAt
                    ? new DateTimeOffset(initiatedAt.ToUniversalTime())
                    : DateTimeOffset.MinValue;
                if (initiatedBefore is not null && initiated > initiatedBefore.Value)
                    continue;
                try
                {
                    var parts = await ListMultipartPartsAsync(
                        client, bucket, upload.Key, upload.UploadId, cancellationToken).ConfigureAwait(false);
                    uploads.Add(new IncompleteMultipartUpload(
                        bucket,
                        upload.Key,
                        upload.UploadId,
                        initiated,
                        parts.Sum(part => part.Size),
                        parts.Count));
                }
                catch (AmazonS3Exception exception) when (IsNoSuchUpload(exception))
                {
                }
            }

            keyMarker = response.IsTruncated == true ? response.NextKeyMarker : null;
            uploadIdMarker = response.IsTruncated == true ? response.NextUploadIdMarker : null;
        } while (keyMarker is not null || uploadIdMarker is not null);

        return MultipartUploadPlanner.Filter(uploads, prefix, initiatedBefore);
    }

    public async Task AbortMultipartUploadAsync(
        ConnectionProfile profile,
        string bucket,
        string key,
        string uploadId,
        CancellationToken cancellationToken)
    {
        using var client = _factory.Create(profile);
        await AbortMultipartInternalAsync(client, bucket, key, uploadId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<MultipartCleanupResult> CleanupMultipartUploadsAsync(
        ConnectionProfile profile,
        IReadOnlyCollection<IncompleteMultipartUpload> uploads,
        CancellationToken cancellationToken)
    {
        using var client = _factory.Create(profile);
        var unique = uploads
            .GroupBy(upload => (upload.Bucket, upload.ObjectKey, upload.UploadId))
            .Select(group => group.First())
            .ToArray();
        var failed = new List<IncompleteMultipartUpload>();
        var cleaned = 0;
        foreach (var upload in unique)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await AbortMultipartInternalAsync(
                    client, upload.Bucket, upload.ObjectKey, upload.UploadId, cancellationToken)
                    .ConfigureAwait(false);
                cleaned++;
            }
            catch
            {
                failed.Add(upload);
            }
        }
        return new MultipartCleanupResult(unique.Length, cleaned, failed);
    }

    public async Task CreateFolderAsync(ConnectionProfile profile, string bucket, string folderKey, CancellationToken cancellationToken)
    {
        S3UploadCompatibility.ValidateEndpoint(profile);
        if (!folderKey.EndsWith('/'))
            throw new ArgumentException("虚拟目录 Key 必须以 / 结尾。", nameof(folderKey));
        using var client = _factory.Create(profile);
        var request = new PutObjectRequest
        {
            BucketName = bucket,
            Key = folderKey,
            ContentBody = string.Empty
        };
        await S3UploadCompatibility.PrepareAsync(profile, request, Stream.Null, cancellationToken).ConfigureAwait(false);
        await client.PutObjectAsync(request, cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteObjectsAsync(ConnectionProfile profile, string bucket, IReadOnlyCollection<string> keys, CancellationToken cancellationToken)
    {
        var result = await DeleteObjectsWithResultAsync(profile, bucket, keys, cancellationToken).ConfigureAwait(false);
        // Queue and CLI callers require an exception to stop a failed operation.
        if (result.Error is OperationCanceledException cancelled) throw cancelled;
        if (result.Error is not null) throw ToTransferException(result.Error);
        if (result.Issues.Count > 0)
            throw new TransferExecutionException(new TransferFailureInfo(
                $"删除对象有 {result.Issues.Count:N0} 项未完成，首项 {result.Issues[0].Key}：{result.Issues[0].Reason}"));
    }

    public async Task<ObjectDeleteResult> DeleteObjectsWithResultAsync(
        ConnectionProfile profile, string bucket, IReadOnlyCollection<string> keys, CancellationToken cancellationToken)
    {
        if (keys.Count == 0) return new([], null);
        var targets = keys.Distinct(StringComparer.Ordinal).ToArray();
        var issues = new List<DeleteIssue>();
        int processed = 0, inFlight = 0;
        try
        {
            foreach (var key in targets) MinioObjectKeyPolicy.Validate(profile.ServiceType, key);
            // Replaying an ambiguous delete can create another marker in a versioned bucket.
            using var client = _factory.CreateResolved(profile, maxErrorRetry: 0).Client;
            var multi = S3CompatibilityPolicy.ShouldUseMultiObjectDelete(profile);
            foreach (var batch in targets.Chunk(1000))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (multi)
                {
                    var request = new DeleteObjectsRequest
                    {
                        BucketName = bucket, Quiet = false,
                        Objects = batch.Select(key => new KeyVersion { Key = key }).ToList()
                    };
                    DeleteObjectsResponse? response = null;
                    inFlight = batch.Length;
                    try { response = await client.DeleteObjectsAsync(request, cancellationToken).ConfigureAwait(false); }
                    // The SDK can throw even for HTTP 200 with per-object errors.
                    catch (DeleteObjectsException ex) { response = ex.Response; }
                    catch (AmazonS3Exception ex) when (S3CompatibilityPolicy.ShouldFallbackToSingleDelete(ex))
                    {
                        inFlight = 0;
                        multi = false;
                    }
                    if (multi)
                    {
                        var failed = (response!.DeleteErrors ?? []).ToLookup(error => error.Key, StringComparer.Ordinal);
                        var deleted = (response.DeletedObjects ?? []).Select(item => item.Key).ToHashSet(StringComparer.Ordinal);
                        foreach (var key in batch)
                        {
                            if (failed[key].FirstOrDefault() is { } failure)
                                issues.Add(new(key, DeleteIssueKind.Failed,
                                    SensitiveDataRedactor.Redact($"{failure.Code} {failure.Message}")));
                            else if (!deleted.Contains(key))
                                issues.Add(new(key, DeleteIssueKind.Unconfirmed, "服务端未返回该对象的删除结果"));
                        }
                        processed += batch.Length;
                        inFlight = 0;
                        if (issues.Count > 0) break;
                        continue;
                    }
                }
                foreach (var key in batch)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    inFlight = 1;
                    await client.DeleteObjectAsync(bucket, key, cancellationToken).ConfigureAwait(false);
                    processed++;
                    inFlight = 0;
                }
            }
        }
        catch (Exception ex)
        {
            var rejected = ex is AmazonS3Exception s3 && (int)s3.StatusCode is >= 400 and < 500 and not 408;
            var reason = SensitiveDataRedactor.Redact(ex.Message);
            for (var i = 0; i < inFlight; i++)
                issues.Add(new(targets[processed++], rejected ? DeleteIssueKind.Failed : DeleteIssueKind.Unconfirmed, reason));
            AddUnsent();
            return new(issues, ex);
        }
        AddUnsent();
        return new(issues, null);

        void AddUnsent()
        {
            for (; processed < targets.Length; processed++)
                issues.Add(new(targets[processed], DeleteIssueKind.NotSent, "已停止，未发送请求"));
        }
    }

    public async Task DeleteObjectVersionAsync(
        ConnectionProfile profile, string bucket, string key, string versionId,
        CancellationToken cancellationToken)
    {
        EnsureBucketFeature(
            S3ProviderCapabilityRegistry.For(profile.ServiceType).Object.VersionOperations,
            "对象版本删除");
        if (string.IsNullOrWhiteSpace(versionId))
            throw new ArgumentException("Version ID 不能为空。", nameof(versionId));
        using var client = _factory.Create(profile);
        await client.DeleteObjectAsync(new DeleteObjectRequest
        {
            BucketName = bucket,
            Key = key,
            VersionId = versionId
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteObjectVersionsAsync(
        ConnectionProfile profile, string bucket,
        IReadOnlyCollection<ObjectVersionIdentity> versions,
        CancellationToken cancellationToken)
    {
        EnsureBucketFeature(
            S3ProviderCapabilityRegistry.For(profile.ServiceType).Object.VersionOperations,
            "批量对象版本删除");
        var unique = versions
            .Where(item => !string.IsNullOrWhiteSpace(item.Key) && !string.IsNullOrWhiteSpace(item.VersionId))
            .Distinct()
            .ToArray();
        if (unique.Length != versions.Count)
            throw new ArgumentException("对象版本列表包含空值或重复项。", nameof(versions));
        if (unique.Length == 0) return;
        foreach (var item in unique) MinioObjectKeyPolicy.Validate(profile.ServiceType, item.Key);
        using var client = _factory.Create(profile);
        foreach (var batch in unique.Chunk(1000))
        {
            var request = new DeleteObjectsRequest
            {
                BucketName = bucket,
                Objects = batch.Select(item => new KeyVersion
                {
                    Key = item.Key,
                    VersionId = item.VersionId
                }).ToList()
            };
            var response = await client.DeleteObjectsAsync(request, cancellationToken).ConfigureAwait(false);
            var deleteErrors = response.DeleteErrors ?? [];
            if (deleteErrors.Count > 0)
            {
                var first = deleteErrors[0];
                throw new InvalidOperationException(
                    $"永久删除对象版本时有 {deleteErrors.Count:N0} 项失败；首项 Key={first.Key}，VersionId={first.VersionId}，Code={first.Code}。");
            }
        }
    }

    public async Task RestoreObjectVersionAsync(
        ConnectionProfile profile, string bucket, string key, string versionId,
        CancellationToken cancellationToken)
    {
        EnsureBucketFeature(
            S3ProviderCapabilityRegistry.For(profile.ServiceType).Object.VersionOperations,
            "对象版本恢复");
        if (string.IsNullOrEmpty(key))
            throw new ArgumentException("对象 Key 不能为空。", nameof(key));
        if (string.IsNullOrWhiteSpace(versionId))
            throw new ArgumentException("Version ID 不能为空。", nameof(versionId));
        using var client = _factory.Create(profile);
        var metadata = await client.GetObjectMetadataAsync(new GetObjectMetadataRequest
        {
            BucketName = bucket,
            Key = key,
            VersionId = versionId
        }, cancellationToken).ConfigureAwait(false);
        if (profile.EnableMultipartCopy && metadata.ContentLength > MaximumSingleCopyBytes)
        {
            await MultipartCopyAsync(
                client, bucket, key, bucket, key, metadata,
                S3ProviderCapabilityRegistry.For(profile.ServiceType).Object.Tagging.Supported, cancellationToken)
                .ConfigureAwait(false);
            return;
        }
        await CopyObjectSimpleAsync(client, bucket, key, bucket, key, metadata, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task CopyObjectAsync(
        ConnectionProfile profile, string sourceBucket, string sourceKey,
        string destinationBucket, string destinationKey, CancellationToken cancellationToken)
    {
        using var client = _factory.Create(profile);
        await CopyOrMoveObjectAsync(client, profile, sourceBucket, sourceKey,
            destinationBucket, destinationKey, move: false, cancellationToken).ConfigureAwait(false);
    }

    public async Task MoveObjectAsync(
        ConnectionProfile profile, string sourceBucket, string sourceKey,
        string destinationBucket, string destinationKey, CancellationToken cancellationToken)
    {
        using var client = _factory.Create(profile);
        await CopyOrMoveObjectAsync(client, profile, sourceBucket, sourceKey,
            destinationBucket, destinationKey, move: true, cancellationToken).ConfigureAwait(false);
    }

    public async Task CopyObjectAsync(
        ConnectionProfile profile, string sourceBucket, string sourceKey,
        string destinationBucket, string destinationKey, TransferOperationContext context, CancellationToken cancellationToken)
    {
        using var client = _factory.Create(profile);
        await CopyOrMoveObjectAsync(client, profile, sourceBucket, sourceKey,
            destinationBucket, destinationKey, false, cancellationToken, context).ConfigureAwait(false);
    }

    public async Task MoveObjectAsync(
        ConnectionProfile profile, string sourceBucket, string sourceKey,
        string destinationBucket, string destinationKey, TransferOperationContext context, CancellationToken cancellationToken)
    {
        using var client = _factory.Create(profile);
        await CopyOrMoveObjectAsync(client, profile, sourceBucket, sourceKey,
            destinationBucket, destinationKey, true, cancellationToken, context).ConfigureAwait(false);
    }

    public async Task<bool> ObjectExistsAsync(
        ConnectionProfile profile,
        string bucket,
        string key,
        CancellationToken cancellationToken)
    {
        using var client = _factory.Create(profile);
        try
        {
            await client.GetObjectMetadataAsync(bucket, key, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (AmazonS3Exception exception) when (IsObjectNotFound(exception))
        {
            return false;
        }
    }

    internal static async Task UploadMultipartFileAsync(
        IAmazonS3 client,
        string bucket,
        string key,
        FileInfo file,
        string storageClass,
        ObjectWriteHeaders headers,
        TransferOperationContext transferContext,
        CancellationToken cancellationToken,
        ConnectionProfile? profile = null)
    {
        S3UploadCompatibility.ValidateEndpoint(profile);
        var conditionalUpload = SupportsUploadConditions(profile, multipart: true);
        if (!conditionalUpload && !transferContext.Options.AllowDestinationOverwrite)
            await CheckUploadDestinationAsync(client, bucket, key, transferContext, cancellationToken).ConfigureAwait(false);
        // Keep the same source protected from writes/replacement across verification,
        // the gaps between parallel part reads and the final remote commit.
        await using var localSource = new FileStream(file.FullName, FileMode.Open, FileAccess.Read,
            FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        file.Refresh();
        var partSize = MultipartUploadPlanner.EffectivePartSize(file.Length, transferContext.Options.PartSizeBytes);
        // Validate the complete plan before creating a remote upload.
        _ = MultipartUploadPlanner.BuildParts(file.Length, partSize);
        var modified = new DateTimeOffset(file.LastWriteTimeUtc);
        var checkpoint = transferContext.MultipartCheckpoint;

        // Existing checkpoints predate Header/Metadata fingerprints. Restart a customized upload
        // rather than resuming parts whose final object attributes cannot be proven equivalent.
        if (checkpoint is not null && HasWriteHeaders(headers))
        {
            await AbortMultipartInternalAsync(
                client,
                string.IsNullOrWhiteSpace(checkpoint.Bucket) ? bucket : checkpoint.Bucket,
                string.IsNullOrWhiteSpace(checkpoint.ObjectKey) ? key : checkpoint.ObjectKey,
                checkpoint.UploadId,
                cancellationToken).ConfigureAwait(false);
            checkpoint = null;
        }

        if (checkpoint is not null &&
            !checkpoint.Matches(bucket, key, file.Length, modified, partSize))
        {
            await AbortMultipartInternalAsync(
                client,
                string.IsNullOrWhiteSpace(checkpoint.Bucket) ? bucket : checkpoint.Bucket,
                string.IsNullOrWhiteSpace(checkpoint.ObjectKey) ? key : checkpoint.ObjectKey,
                checkpoint.UploadId,
                cancellationToken).ConfigureAwait(false);
            checkpoint = null;
        }

        MultipartUploadReconciliation reconciliation;
        if (checkpoint is not null)
        {
            try
            {
                var remoteParts = await ListMultipartPartsAsync(
                    client, bucket, key, checkpoint.UploadId, cancellationToken).ConfigureAwait(false);
                reconciliation = await VerifyLocalUploadPartsAsync(
                    localSource, checkpoint, remoteParts, cancellationToken).ConfigureAwait(false);
                checkpoint = checkpoint with { CompletedParts = reconciliation.ConfirmedParts };
            }
            catch (AmazonS3Exception exception) when (IsNoSuchUpload(exception))
            {
                checkpoint = null;
                reconciliation = null!;
            }
        }
        else
        {
            reconciliation = null!;
        }

        var newlyInitiated = false;
        if (checkpoint is null)
        {
            var request = new InitiateMultipartUploadRequest
            {
                BucketName = bucket,
                Key = key,
                ServerSideEncryptionMethod = RequiredUploadEncryption(transferContext.Options),
                WebsiteRedirectLocation = headers.WebsiteRedirectLocation,
                // The SDK serializes an empty list as x-amz-tagging: ""; omit it instead.
                TagSet = headers.Tags is { Count: > 0 } ? [] : null
            };
            var resolvedStorageClass = S3CompatibilityPolicy.ResolveStorageClass(storageClass);
            if (resolvedStorageClass is not null)
                request.StorageClass = resolvedStorageClass;
            ApplyWriteHeaders(request.Headers, request.Metadata, request.TagSet, headers);
            var initiated = await client.InitiateMultipartUploadAsync(request, cancellationToken).ConfigureAwait(false);
            newlyInitiated = true;
            checkpoint = new MultipartUploadCheckpoint(
                initiated.UploadId,
                partSize,
                [],
                false,
                bucket,
                key,
                file.Length,
                modified,
                DateTimeOffset.UtcNow);
            reconciliation = MultipartUploadPlanner.Reconcile(file.Length, partSize, []);
        }

        var uploadId = checkpoint.UploadId;
        var completedParts = reconciliation.ConfirmedParts
            .ToDictionary(part => part.PartNumber);
        long transferredBytes = reconciliation.ConfirmedBytes;
        try
        {
            await transferContext.UpdateCheckpointAsync(
                transferredBytes, null, checkpoint, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception saveException) when (newlyInitiated)
        {
            try
            {
                await AbortMultipartInternalAsync(client, bucket, key, uploadId, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception cleanupException)
            {
                throw new AggregateException($"无法保存上传断点，且清理远端上传失败（UploadId={uploadId}）。",
                    saveException, cleanupException);
            }
            throw;
        }
        try
        {
            transferContext.ReportProgress(new TransferProgress(transferredBytes, file.Length));

            using var uploadGate = new SemaphoreSlim(
                transferContext.Options.MultipartConcurrency,
                transferContext.Options.MultipartConcurrency);
            using var checkpointGate = new SemaphoreSlim(1, 1);
            var uploadTasks = reconciliation.MissingParts.Select(async part =>
            {
                await uploadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                var uploadSlotReleased = false;
                try
                {
                    await using var source = new FileStream(
                        file.FullName,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.Read,
                        128 * 1024,
                        FileOptions.Asynchronous | FileOptions.RandomAccess);
                    source.Position = part.Offset;
                    await using var bounded = new BoundedReadStream(source, part.Size, leaveOpen: true,
                        hashSource: transferContext.Options.RetainFailedTransferState);
                    await using var throttled = new ThrottledReadStream(
                        bounded,
                        transferContext.BandwidthLimiter,
                        TransferDirection.Upload,
                        bytes =>
                        {
                            var total = Interlocked.Add(ref transferredBytes, bytes);
                            transferContext.ReportProgress(new TransferProgress(total, file.Length));
                        },
                        leaveOpen: true);
                    var request = new UploadPartRequest
                    {
                        BucketName = bucket,
                        Key = key,
                        UploadId = uploadId,
                        PartNumber = part.PartNumber,
                        PartSize = part.Size,
                        InputStream = throttled,
                        IsLastPart = part.Offset + part.Size == file.Length
                    };
                    await S3UploadCompatibility.PrepareAsync(profile, request, bounded, cancellationToken).ConfigureAwait(false);
                    using var requestLease = await transferContext.RequestBudget.EnterAsync(cancellationToken).ConfigureAwait(false);
                    var response = await client.UploadPartAsync(request, cancellationToken).ConfigureAwait(false);

                    requestLease.Dispose();
                    uploadGate.Release();
                    uploadSlotReleased = true;
                    await checkpointGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        completedParts[part.PartNumber] = new MultipartPartCheckpoint(
                            part.PartNumber, response.ETag, part.Size) { SourceSha256 = bounded.SourceSha256 };
                        checkpoint = checkpoint with
                        {
                            CompletedParts = completedParts.Values
                                .OrderBy(item => item.PartNumber)
                                .ToArray()
                        };
                        var confirmedBytes = completedParts.Values.Sum(item => item.Size);
                        await transferContext.UpdateCheckpointAsync(
                            confirmedBytes, null, checkpoint, cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        checkpointGate.Release();
                    }
                }
                finally
                {
                    if (!uploadSlotReleased) uploadGate.Release();
                }
            }).ToArray();

            await Task.WhenAll(uploadTasks).ConfigureAwait(false);
            if (!conditionalUpload && !transferContext.Options.AllowDestinationOverwrite)
                await CheckUploadDestinationAsync(client, bucket, key, transferContext, cancellationToken).ConfigureAwait(false);
            var complete = new CompleteMultipartUploadRequest
            {
                BucketName = bucket,
                IfNoneMatch = conditionalUpload && !transferContext.Options.AllowDestinationOverwrite ? "*" : null,
                IfMatch = transferContext.Options.ExpectedDestinationETag,
                Key = key,
                UploadId = uploadId,
                PartETags = completedParts.Values
                    .OrderBy(part => part.PartNumber)
                    .Select(part => new PartETag(part.PartNumber, part.ETag))
                    .ToList()
            };
            await client.CompleteMultipartUploadAsync(complete, cancellationToken).ConfigureAwait(false);
            transferContext.ReportProgress(new TransferProgress(file.Length, file.Length));
        }
        catch (Exception transferException) when (!transferContext.Options.RetainFailedTransferState)
        {
            try
            {
                using var cleanupTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await AbortMultipartInternalAsync(client, bucket, key, uploadId, cleanupTimeout.Token).ConfigureAwait(false);
            }
            catch (AmazonS3Exception cleanupException) when (IsNoSuchUpload(cleanupException))
            {
                // A completed/lost upload no longer leaves multipart resources.
            }
            catch (Exception cleanupException)
            {
                throw new AggregateException($"上传失败，且清理远端分片失败（UploadId={uploadId}）；请在分片管理器中核对清理。",
                    transferException, cleanupException);
            }
            throw;
        }
    }

    private static async Task<MultipartUploadReconciliation> VerifyLocalUploadPartsAsync(
        FileStream source,
        MultipartUploadCheckpoint checkpoint,
        IReadOnlyList<MultipartPartCheckpoint> remoteParts,
        CancellationToken cancellationToken)
    {
        var saved = (checkpoint.CompletedParts ?? []).ToDictionary(part => part.PartNumber);
        var verified = new List<MultipartPartCheckpoint>();
        foreach (var remote in remoteParts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // ETags identify the part acknowledged by this upload, not a universal
            // content hash. Re-send parts that lack a matching, durable local digest.
            if (!saved.TryGetValue(remote.PartNumber, out var local) ||
                string.IsNullOrEmpty(local.SourceSha256) || remote.Size != local.Size ||
                !SameIdentity(remote.ETag, local.ETag))
                continue;

            source.Position = (remote.PartNumber - 1L) * checkpoint.PartSize;
            await using var part = new BoundedReadStream(source, remote.Size, leaveOpen: true);
            var digest = await System.Security.Cryptography.SHA256.HashDataAsync(part, cancellationToken)
                .ConfigureAwait(false);
            if (part.Position == remote.Size && Convert.ToBase64String(digest) == local.SourceSha256)
                verified.Add(remote with { SourceSha256 = local.SourceSha256 });
        }
        return MultipartUploadPlanner.Reconcile(source.Length, checkpoint.PartSize, verified);
    }

    private static async Task<IReadOnlyList<MultipartPartCheckpoint>> ListMultipartPartsAsync(
        IAmazonS3 client,
        string bucket,
        string key,
        string uploadId,
        CancellationToken cancellationToken)
    {
        var parts = new List<MultipartPartCheckpoint>();
        string? marker = null;
        while (true)
        {
            var response = await client.ListPartsAsync(new ListPartsRequest
            {
                BucketName = bucket,
                Key = key,
                UploadId = uploadId,
                PartNumberMarker = marker,
                MaxParts = 1000
            }, cancellationToken).ConfigureAwait(false);
            var responseParts = response.Parts ?? [];
            parts.AddRange(responseParts.Select(part =>
                new MultipartPartCheckpoint(
                    part.PartNumber.GetValueOrDefault(), part.ETag, part.Size.GetValueOrDefault())));
            if (response.IsTruncated != true) break;
            var nextMarker = responseParts.Count == 0
                ? marker
                : responseParts[^1].PartNumber.GetValueOrDefault().ToString();
            if (string.IsNullOrWhiteSpace(nextMarker) || string.Equals(nextMarker, marker, StringComparison.Ordinal))
                throw new InvalidOperationException("ListParts 返回了无效的分页游标。");
            marker = nextMarker;
        }
        return parts;
    }

    private static async Task AbortMultipartInternalAsync(
        IAmazonS3 client,
        string bucket,
        string key,
        string uploadId,
        CancellationToken cancellationToken)
    {
        try
        {
            await client.AbortMultipartUploadAsync(new AbortMultipartUploadRequest
            {
                BucketName = bucket,
                Key = key,
                UploadId = uploadId
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (AmazonS3Exception exception) when (IsNoSuchUpload(exception))
        {
        }
    }

    private static void EnsureBucketFeature(BucketFeatureSupport support, string feature)
    {
        if (!support.Supported)
            throw new NotSupportedException($"{feature} 不可用：{support.Reason}");
    }

    private static void ApplyWriteHeaders(
        HeadersCollection destinationHeaders,
        MetadataCollection destinationMetadata,
        List<Tag>? destinationTags,
        ObjectWriteHeaders source)
    {
        destinationHeaders.ContentLanguage = source.ContentLanguage;
        destinationHeaders.ContentType = source.ContentType;
        destinationHeaders.CacheControl = source.CacheControl;
        destinationHeaders.ContentEncoding = source.ContentEncoding;
        destinationHeaders.ContentDisposition = source.ContentDisposition;
        if (source.ExpiresUtc is not null)
            destinationHeaders.Expires = source.ExpiresUtc.Value.UtcDateTime;

        foreach (var pair in source.Metadata ?? new Dictionary<string, string>())
            destinationMetadata.Add(pair.Key, pair.Value);

        if (destinationTags is null) return;
        destinationTags.Clear();
        destinationTags.AddRange((source.Tags ?? [])
            .Select(tag => new Tag { Key = tag.Key, Value = tag.Value }));
    }

    private static bool HasWriteHeaders(ObjectWriteHeaders headers) =>
        headers.ContentLanguage is not null || headers.WebsiteRedirectLocation is not null ||
        headers.ContentType is not null || headers.CacheControl is not null ||
        headers.ContentEncoding is not null || headers.ContentDisposition is not null ||
        headers.ExpiresUtc is not null || headers.Metadata is { Count: > 0 } ||
        headers.Tags is { Count: > 0 };

    private static bool IsMissingBucketPolicy(AmazonS3Exception exception) =>
        exception.StatusCode == HttpStatusCode.NotFound ||
        string.Equals(exception.ErrorCode, "NoSuchBucketPolicy", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(exception.ErrorCode, "NoSuchPolicy", StringComparison.OrdinalIgnoreCase);

    private static bool IsMissingPublicAccessBlock(AmazonS3Exception exception) =>
        exception.StatusCode == HttpStatusCode.NotFound ||
        string.Equals(exception.ErrorCode, "NoSuchPublicAccessBlockConfiguration", StringComparison.OrdinalIgnoreCase);

    private static bool IsMissingOwnershipControls(AmazonS3Exception exception) =>
        exception.StatusCode == HttpStatusCode.NotFound ||
        string.Equals(exception.ErrorCode, "OwnershipControlsNotFoundError", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(exception.ErrorCode, "NoSuchOwnershipControls", StringComparison.OrdinalIgnoreCase);

    private static bool IsMissingCors(AmazonS3Exception exception) =>
        exception.StatusCode == HttpStatusCode.NotFound ||
        string.Equals(exception.ErrorCode, "NoSuchCORSConfiguration", StringComparison.OrdinalIgnoreCase);

    private static bool IsMissingEncryption(AmazonS3Exception exception) =>
        exception.StatusCode == HttpStatusCode.NotFound ||
        string.Equals(exception.ErrorCode, "ServerSideEncryptionConfigurationNotFoundError", StringComparison.OrdinalIgnoreCase);

    private static bool IsMissingTagSet(AmazonS3Exception exception) =>
        exception.StatusCode == HttpStatusCode.NotFound ||
        string.Equals(exception.ErrorCode, "NoSuchTagSet", StringComparison.OrdinalIgnoreCase);

    private static bool IsMissingLifecycle(AmazonS3Exception exception) =>
        exception.StatusCode == HttpStatusCode.NotFound ||
        string.Equals(exception.ErrorCode, "NoSuchLifecycleConfiguration", StringComparison.OrdinalIgnoreCase);

    private static bool IsMissingObjectLockConfiguration(AmazonS3Exception exception) =>
        exception.StatusCode == HttpStatusCode.NotFound ||
        string.Equals(exception.ErrorCode, "ObjectLockConfigurationNotFoundError", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(exception.ErrorCode, "NoSuchObjectLockConfiguration", StringComparison.OrdinalIgnoreCase);

    private static bool IsMissingObjectLockState(AmazonS3Exception exception) =>
        exception.StatusCode == HttpStatusCode.NotFound ||
        string.Equals(exception.ErrorCode, "NoSuchObjectLockConfiguration", StringComparison.OrdinalIgnoreCase);

    private static ObjectRetentionMode? FromSdkRetentionMode(ObjectLockRetentionMode? value) => value?.Value switch
    {
        "GOVERNANCE" => ObjectRetentionMode.Governance,
        "COMPLIANCE" => ObjectRetentionMode.Compliance,
        _ => null
    };

    private static string? NullIfWhiteSpace(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value;

    private static bool IsUnsupportedBucketFeature(AmazonS3Exception exception) =>
        exception.StatusCode is HttpStatusCode.NotImplemented or HttpStatusCode.MethodNotAllowed ||
        string.Equals(exception.ErrorCode, "NotImplemented", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(exception.ErrorCode, "InvalidRequest", StringComparison.OrdinalIgnoreCase);

    private static async Task<(bool Supported, long Versions, long DeleteMarkers)> ScanVersionsAsync(
        IAmazonS3 client, string bucket, CancellationToken cancellationToken)
    {
        try
        {
            long versions = 0;
            long markers = 0;
            string? keyMarker = null;
            string? versionMarker = null;
            bool more;
            do
            {
                var response = await client.ListVersionsAsync(new ListVersionsRequest
                {
                    BucketName = bucket,
                    KeyMarker = keyMarker,
                    VersionIdMarker = versionMarker,
                    MaxKeys = 1000
                }, cancellationToken).ConfigureAwait(false);
                var responseVersions = response.Versions ?? [];
                versions += responseVersions.LongCount(item => item.IsDeleteMarker != true);
                markers += responseVersions.LongCount(item => item.IsDeleteMarker == true);
                more = response.IsTruncated == true;
                keyMarker = more ? response.NextKeyMarker : null;
                versionMarker = more ? response.NextVersionIdMarker : null;
            } while (more);
            return (true, versions, markers);
        }
        catch (AmazonS3Exception exception) when (IsUnsupportedBucketFeature(exception))
        {
            return (false, 0, 0);
        }
    }

    private static async Task<(List<KeyVersion> Items, long VersionCount, long DeleteMarkerCount)> CollectVersionsAsync(
        IAmazonS3 client, string bucket, CancellationToken cancellationToken)
    {
        var items = new List<KeyVersion>();
        long versions = 0;
        long markers = 0;
        string? keyMarker = null;
        string? versionMarker = null;
        try
        {
            bool more;
            do
            {
                var response = await client.ListVersionsAsync(new ListVersionsRequest
                {
                    BucketName = bucket, KeyMarker = keyMarker,
                    VersionIdMarker = versionMarker, MaxKeys = 1000
                }, cancellationToken).ConfigureAwait(false);
                var responseVersions = response.Versions ?? [];
                items.AddRange(responseVersions.Select(item =>
                    new KeyVersion { Key = item.Key, VersionId = item.VersionId }));
                versions += responseVersions.LongCount(item => item.IsDeleteMarker != true);
                markers += responseVersions.LongCount(item => item.IsDeleteMarker == true);
                more = response.IsTruncated == true;
                keyMarker = more ? response.NextKeyMarker : null;
                versionMarker = more ? response.NextVersionIdMarker : null;
            } while (more);
        }
        catch (AmazonS3Exception exception) when (IsUnsupportedBucketFeature(exception))
        {
        }
        return (items, versions, markers);
    }

    private static bool IsObjectNotFound(AmazonS3Exception exception) =>
        exception.StatusCode == HttpStatusCode.NotFound ||
        string.Equals(exception.ErrorCode, "NoSuchKey", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(exception.ErrorCode, "NotFound", StringComparison.OrdinalIgnoreCase);

    private static bool IsNoSuchUpload(AmazonS3Exception exception) =>
        exception.StatusCode == HttpStatusCode.NotFound ||
        string.Equals(exception.ErrorCode, "NoSuchUpload", StringComparison.OrdinalIgnoreCase);

    private static bool SameIdentity(string? expected, string? actual) =>
        string.Equals(
            expected?.Trim().Trim('"') ?? string.Empty,
            actual?.Trim().Trim('"') ?? string.Empty,
            StringComparison.Ordinal);

    internal static TransferExecutionException ToTransferException(Exception exception)
    {
        if (exception is TransferExecutionException transfer)
            return transfer;

        if (exception is AmazonS3Exception s3)
        {
            if (s3.StatusCode == 0 && s3.InnerException is { } cause)
            {
                var transport = TransferFailureClassifier.Classify(cause);
                if (transport.Category is TransferFailureCategory.Network or TransferFailureCategory.Timeout)
                    return new TransferExecutionException(transport with
                    {
                        ServiceCode = s3.ErrorCode,
                        RequestId = s3.RequestId
                    }, s3);
            }
            var category = s3.StatusCode switch
            {
                HttpStatusCode.Unauthorized => TransferFailureCategory.Authentication,
                HttpStatusCode.Forbidden => TransferFailureCategory.Authorization,
                HttpStatusCode.NotFound => TransferFailureCategory.NotFound,
                HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed => TransferFailureCategory.Conflict,
                HttpStatusCode.BadRequest => TransferFailureCategory.Validation,
                HttpStatusCode.TooManyRequests => TransferFailureCategory.Service,
                HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout => TransferFailureCategory.Timeout,
                _ when (int)s3.StatusCode >= 500 => TransferFailureCategory.Service,
                _ => TransferFailureCategory.Unknown
            };
            var throttled = string.Equals(s3.ErrorCode, "SlowDown", StringComparison.OrdinalIgnoreCase);
            if (throttled) category = TransferFailureCategory.Service;
            if (string.Equals(s3.ErrorCode, "RequestTimeout", StringComparison.OrdinalIgnoreCase))
                category = TransferFailureCategory.Timeout;
            var retryable = category == TransferFailureCategory.Timeout || throttled ||
                s3.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.InternalServerError or
                    HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable;
            return new TransferExecutionException(new TransferFailureInfo(
                SensitiveDataRedactor.Redact(s3.Message),
                category,
                (int)s3.StatusCode,
                s3.ErrorCode,
                s3.RequestId,
                retryable),
                s3);
        }

        return new TransferExecutionException(TransferFailureClassifier.Classify(exception), exception);
    }

    private static void ValidateBucketName(string bucket)
    {
        if (bucket.Length is < 3 or > 63)
            throw new ArgumentException("Bucket 名称长度必须为 3 到 63 个字符。", nameof(bucket));
        if (bucket.Any(char.IsUpper))
            throw new ArgumentException("Bucket 名称必须使用小写字符。", nameof(bucket));
        if (IPAddress.TryParse(bucket, out _))
            throw new ArgumentException("Bucket 名称不能采用 IP 地址格式。", nameof(bucket));
        if (!char.IsLetterOrDigit(bucket[0]) || !char.IsLetterOrDigit(bucket[^1]))
            throw new ArgumentException("Bucket 名称必须以字母或数字开头和结尾。", nameof(bucket));
        if (bucket.Any(character => !(char.IsLower(character) || char.IsDigit(character) || character is '.' or '-')))
            throw new ArgumentException("Bucket 名称只能包含小写字母、数字、点和横线。", nameof(bucket));
    }
}
