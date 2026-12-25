namespace S3Explorer.Core;

public sealed record BucketInfo(
    string Name,
    DateTimeOffset? CreatedAt,
    string? Region = null,
    bool IsConfigured = false);

public sealed record S3ObjectEntry(
    string Key,
    string Name,
    long Size,
    bool IsDirectory,
    DateTimeOffset? LastModified,
    string StorageClass,
    string? ETag = null,
    string? VersionId = null,
    string? Owner = null,
    string? ContentType = null);

public sealed record PagedObjectResult(
    IReadOnlyList<S3ObjectEntry> Items,
    string? ContinuationToken,
    bool HasMore);

public enum DeleteIssueKind { Failed, Unconfirmed, NotSent }

public sealed record DeleteIssue(string Key, DeleteIssueKind Kind, string Reason);

public sealed record ObjectDeleteResult(IReadOnlyList<DeleteIssue> Issues, Exception? Error);

public sealed record ObjectVersionEntry(
    string Key,
    string VersionId,
    bool IsLatest,
    bool IsDeleteMarker,
    long Size,
    DateTimeOffset? LastModified,
    string? ETag,
    string StorageClass);

public sealed record ObjectVersionIdentity(string Key, string VersionId);

public sealed record PagedObjectVersionResult(
    IReadOnlyList<ObjectVersionEntry> Items,
    string? NextKeyMarker,
    string? NextVersionIdMarker,
    bool HasMore);

public enum ObjectAclMode
{
    Private,
    PublicRead
}

public sealed record ConnectionTestResult(
    bool Success,
    TimeSpan Elapsed,
    int BucketCount,
    string Message,
    int? HttpStatusCode = null,
    string? ErrorCode = null,
    string? RequestId = null,
    string? CredentialSource = null,
    AwsIdentitySummary? AwsIdentity = null);

public sealed record ObjectProperties(
    string Bucket,
    string Key,
    long Size,
    DateTimeOffset? LastModified,
    string? ETag,
    string? ContentType,
    string? StorageClass,
    string? VersionId,
    IReadOnlyDictionary<string, string> Metadata,
    string? CacheControl = null,
    string? ContentEncoding = null,
    string? ContentDisposition = null,
    DateTimeOffset? ExpiresUtc = null)
{
    public string? ServerSideEncryptionMethod { get; init; }
    public string? EncryptionKeyId { get; init; }
    public string? CustomerEncryptionMethod { get; init; }
    public string? ObjectLockMode { get; init; }
    public string? ObjectLockLegalHoldStatus { get; init; }
    public string? ContentLanguage { get; init; }
    public string? WebsiteRedirectLocation { get; init; }
    public int? MissingMetadataCount { get; init; }
    public bool? BucketKeyEnabled { get; init; }
    public DateTimeOffset? ObjectLockRetainUntilDate { get; init; }
    public string? ExpiresHeader { get; init; }
    // Provider revision tokens are opaque decimal strings, never floating point.
    public string? ProviderGeneration { get; init; }
    public string? ProviderMetageneration { get; init; }
    public string? ProviderCustomTime { get; init; }
    public string? ProviderRetentionUntil { get; init; }
    public string? ProviderObjectType { get; init; }
}

public sealed record TransferProgress(long TransferredBytes, long TotalBytes)
{
    public double Percentage => TotalBytes <= 0 ? 0 : Math.Clamp(TransferredBytes * 100d / TotalBytes, 0, 100);
}

public interface ICredentialProtector
{
    string Protect(string plaintext);
    string Unprotect(string ciphertext);
}

public interface IProfileStore
{
    Task<IReadOnlyList<ConnectionProfile>> LoadAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(IReadOnlyCollection<ConnectionProfile> profiles, CancellationToken cancellationToken = default);

    async Task<ConnectionProfileConfiguration> LoadConfigurationAsync(CancellationToken cancellationToken = default) =>
        new(await LoadAsync(cancellationToken).ConfigureAwait(false), []);

    Task SaveConfigurationAsync(
        ConnectionProfileConfiguration configuration,
        CancellationToken cancellationToken = default) =>
        SaveAsync(configuration.Profiles, cancellationToken);
}

public interface IS3StorageService
{
    Task<ConnectionTestResult> TestConnectionAsync(ConnectionProfile profile, CancellationToken cancellationToken);
    Task<IReadOnlyList<BucketInfo>> ListBucketsAsync(ConnectionProfile profile, CancellationToken cancellationToken);
    Task CreateBucketAsync(ConnectionProfile profile, string bucket, string region, CancellationToken cancellationToken);
    Task DeleteEmptyBucketAsync(ConnectionProfile profile, string bucket, CancellationToken cancellationToken);
    Task<BucketPropertiesSnapshot> GetBucketPropertiesAsync(ConnectionProfile profile, string bucket, CancellationToken cancellationToken);
    Task<string?> GetBucketPolicyAsync(ConnectionProfile profile, string bucket, CancellationToken cancellationToken);
    Task PutBucketPolicyAsync(ConnectionProfile profile, string bucket, string policyJson, CancellationToken cancellationToken);
    Task DeleteBucketPolicyAsync(ConnectionProfile profile, string bucket, CancellationToken cancellationToken);
    Task<BucketAclSnapshot> GetBucketAclAsync(ConnectionProfile profile, string bucket, CancellationToken cancellationToken);
    Task PutBucketAclAsync(ConnectionProfile profile, string bucket, BucketAclMode mode, CancellationToken cancellationToken);
    Task<BucketPublicAccessBlockSnapshot?> GetBucketPublicAccessBlockAsync(ConnectionProfile profile, string bucket, CancellationToken cancellationToken);
    Task PutBucketPublicAccessBlockAsync(ConnectionProfile profile, string bucket, BucketPublicAccessBlockSnapshot configuration, CancellationToken cancellationToken);
    Task<BucketObjectOwnershipMode?> GetBucketObjectOwnershipAsync(ConnectionProfile profile, string bucket, CancellationToken cancellationToken);
    Task PutBucketObjectOwnershipAsync(ConnectionProfile profile, string bucket, BucketObjectOwnershipMode mode, CancellationToken cancellationToken);
    Task<BucketCorsConfiguration> GetBucketCorsAsync(ConnectionProfile profile, string bucket, CancellationToken cancellationToken);
    Task PutBucketCorsAsync(ConnectionProfile profile, string bucket, BucketCorsConfiguration configuration, CancellationToken cancellationToken);
    Task DeleteBucketCorsAsync(ConnectionProfile profile, string bucket, CancellationToken cancellationToken);
    Task<BucketVersioningState> GetBucketVersioningAsync(ConnectionProfile profile, string bucket, CancellationToken cancellationToken);
    Task PutBucketVersioningAsync(ConnectionProfile profile, string bucket, BucketVersioningState state, CancellationToken cancellationToken);
    Task<BucketEncryptionConfiguration> GetBucketEncryptionAsync(ConnectionProfile profile, string bucket, CancellationToken cancellationToken);
    Task PutBucketEncryptionAsync(ConnectionProfile profile, string bucket, BucketEncryptionConfiguration configuration, CancellationToken cancellationToken);
    Task DeleteBucketEncryptionAsync(ConnectionProfile profile, string bucket, CancellationToken cancellationToken);
    Task<IReadOnlyList<BucketTag>> GetBucketTagsAsync(ConnectionProfile profile, string bucket, CancellationToken cancellationToken);
    Task PutBucketTagsAsync(ConnectionProfile profile, string bucket, IReadOnlyCollection<BucketTag> tags, CancellationToken cancellationToken);
    Task DeleteBucketTagsAsync(ConnectionProfile profile, string bucket, CancellationToken cancellationToken);
    Task<BucketLifecycleConfiguration> GetBucketLifecycleAsync(ConnectionProfile profile, string bucket, CancellationToken cancellationToken);
    Task PutBucketLifecycleAsync(ConnectionProfile profile, string bucket, BucketLifecycleConfiguration configuration, CancellationToken cancellationToken);
    Task DeleteBucketLifecycleAsync(ConnectionProfile profile, string bucket, CancellationToken cancellationToken);
    Task<BucketObjectLockSnapshot> GetBucketObjectLockAsync(ConnectionProfile profile, string bucket, CancellationToken cancellationToken);
    Task<BucketEmptySummary> ScanBucketAsync(ConnectionProfile profile, string bucket, CancellationToken cancellationToken);
    Task<BucketEmptyResult> EmptyBucketAsync(ConnectionProfile profile, string bucket, CancellationToken cancellationToken);
    Task<PagedObjectResult> ListObjectsAsync(ConnectionProfile profile, string bucket, string prefix, string? continuationToken, int pageSize, CancellationToken cancellationToken);
    /// <summary>Flat raw object listing including directory markers, for deletion or lossless transfer discovery.</summary>
    Task<PagedObjectResult> ListObjectsForDeletionAsync(ConnectionProfile profile, string bucket, string prefix,
        string? continuationToken, int pageSize, CancellationToken cancellationToken) =>
        throw new NotSupportedException("此存储实现不支持包含目录标记的完整删除列表。");
    Task<PagedObjectVersionResult> ListObjectVersionsAsync(ConnectionProfile profile, string bucket, string prefix, string? keyMarker, string? versionIdMarker, int pageSize, CancellationToken cancellationToken);
    Task UploadFileAsync(ConnectionProfile profile, string bucket, string key, string localPath, string storageClass, TransferOperationContext transfer, CancellationToken cancellationToken);
    Task UploadFileAsync(ConnectionProfile profile, string bucket, string key, string localPath, string storageClass, ObjectWriteHeaders headers, TransferOperationContext transfer, CancellationToken cancellationToken);
    Task PutObjectAclAsync(ConnectionProfile profile, string bucket, string key, ObjectAclMode mode, CancellationToken cancellationToken);
    Task DownloadFileAsync(ConnectionProfile profile, string bucket, string key, string localPath, TransferOperationContext transfer, CancellationToken cancellationToken);
    Task DownloadObjectVersionAsync(ConnectionProfile profile, string bucket, string key, string versionId, string localPath, TransferOperationContext transfer, CancellationToken cancellationToken);
    Task RestoreObjectVersionAsync(ConnectionProfile profile, string bucket, string key, string versionId, CancellationToken cancellationToken);
    Task DeleteObjectVersionAsync(ConnectionProfile profile, string bucket, string key, string versionId, CancellationToken cancellationToken);
    Task DeleteObjectVersionsAsync(ConnectionProfile profile, string bucket, IReadOnlyCollection<ObjectVersionIdentity> versions, CancellationToken cancellationToken);
    Task<IReadOnlyList<IncompleteMultipartUpload>> ListIncompleteMultipartUploadsAsync(ConnectionProfile profile, string bucket, string? prefix, DateTimeOffset? initiatedBefore, CancellationToken cancellationToken);
    Task AbortMultipartUploadAsync(ConnectionProfile profile, string bucket, string key, string uploadId, CancellationToken cancellationToken);
    Task<MultipartCleanupResult> CleanupMultipartUploadsAsync(ConnectionProfile profile, IReadOnlyCollection<IncompleteMultipartUpload> uploads, CancellationToken cancellationToken);
    Task CreateFolderAsync(ConnectionProfile profile, string bucket, string folderKey, CancellationToken cancellationToken);
    Task DeleteObjectsAsync(ConnectionProfile profile, string bucket, IReadOnlyCollection<string> keys, CancellationToken cancellationToken);
    Task<ObjectDeleteResult> DeleteObjectsWithResultAsync(ConnectionProfile profile, string bucket, IReadOnlyCollection<string> keys, CancellationToken cancellationToken);
    Task<bool> ObjectExistsAsync(ConnectionProfile profile, string bucket, string key, CancellationToken cancellationToken);
    Task CopyObjectAsync(ConnectionProfile profile, string sourceBucket, string sourceKey, string destinationBucket, string destinationKey, CancellationToken cancellationToken);
    /// <summary>Copies object bytes between independently authenticated connections, without deleting the source.</summary>
    Task CopyObjectAcrossConnectionsAsync(ConnectionProfile sourceProfile, string sourceBucket, string sourceKey,
        ConnectionProfile destinationProfile, string destinationBucket, string destinationKey,
        TransferOperationContext context, CancellationToken cancellationToken) =>
        Task.FromException(new NotSupportedException("此存储实现不支持跨连接复制。"));
    Task MoveObjectAsync(ConnectionProfile profile, string sourceBucket, string sourceKey, string destinationBucket, string destinationKey, CancellationToken cancellationToken);
    Task CopyObjectAsync(ConnectionProfile profile, string sourceBucket, string sourceKey, string destinationBucket, string destinationKey,
        TransferOperationContext context, CancellationToken cancellationToken) =>
        context.Options.AllowDestinationOverwrite && context.Options.ExpectedDestinationETag is null
            ? CopyObjectAsync(profile, sourceBucket, sourceKey, destinationBucket, destinationKey, cancellationToken)
            : Task.FromException(new NotSupportedException("此存储实现不能保证条件复制/移动，已停止操作。"));
    Task MoveObjectAsync(ConnectionProfile profile, string sourceBucket, string sourceKey, string destinationBucket, string destinationKey,
        TransferOperationContext context, CancellationToken cancellationToken) =>
        context.Options.AllowDestinationOverwrite && context.Options.ExpectedDestinationETag is null
            ? MoveObjectAsync(profile, sourceBucket, sourceKey, destinationBucket, destinationKey, cancellationToken)
            : Task.FromException(new NotSupportedException("此存储实现不能保证条件复制/移动，已停止操作。"));
    Task<ObjectProperties> GetObjectPropertiesAsync(ConnectionProfile profile, string bucket, string key, CancellationToken cancellationToken);
    Task ReplaceObjectMetadataAsync(ConnectionProfile profile, string bucket, string key, string? versionId, ObjectWriteHeaders headers, CancellationToken cancellationToken);
    Task ReplaceObjectMetadataAsync(ConnectionProfile profile, ObjectProperties expected, ObjectWriteHeaders headers, CancellationToken cancellationToken) =>
        Task.FromException(new NotSupportedException("此存储实现不支持带快照冲突检查的 Metadata 编辑。"));
    Task SaveObjectMetadataCopyAsync(ConnectionProfile profile, ObjectProperties source, string destinationKey,
        ObjectWriteHeaders headers, CancellationToken cancellationToken) =>
        Task.FromException(new NotSupportedException("当前存储服务不支持将 Metadata 快照另存为新对象。"));
    Task<IReadOnlyList<ObjectTag>> GetObjectTagsAsync(ConnectionProfile profile, string bucket, string key, string? versionId, CancellationToken cancellationToken);
    Task PutObjectTagsAsync(ConnectionProfile profile, string bucket, string key, string? versionId, IReadOnlyCollection<ObjectTag> tags, CancellationToken cancellationToken);
    Task DeleteObjectTagsAsync(ConnectionProfile profile, string bucket, string key, string? versionId, CancellationToken cancellationToken);
    Task<ObjectLockSnapshot> GetObjectLockAsync(ConnectionProfile profile, string bucket, string key, string? versionId, CancellationToken cancellationToken);
    Task PutObjectRetentionAsync(ConnectionProfile profile, string bucket, string key, string? versionId, ObjectRetentionConfiguration retention, CancellationToken cancellationToken);
    Task PutObjectLegalHoldAsync(ConnectionProfile profile, string bucket, string key, string? versionId, bool enabled, CancellationToken cancellationToken);
    string CreatePresignedUrl(ConnectionProfile profile, string bucket, string key, TimeSpan lifetime);
}
