using System.Buffers.Binary;
using System.Net;
using System.Numerics;
using System.Security.Cryptography;
using Amazon.S3;
using Amazon.S3.Model;
using S3Explorer.Core;

namespace S3Explorer.Infrastructure.S3;

public sealed partial class S3StorageService
{
    internal static int BoundedDownloadReadLength(int bufferLength, long maximumDownloadBytes, long completed) =>
        maximumDownloadBytes > 0
            ? checked((int)Math.Min(bufferLength, maximumDownloadBytes - completed))
            : bufferLength;

    internal static async Task VerifyBoundedDownloadEndAsync(Stream stream, CancellationToken cancellationToken)
    {
        if (await stream.ReadAsync(new byte[1], cancellationToken).ConfigureAwait(false) != 0)
            throw new TransferExecutionException(new TransferFailureInfo(
                "响应超过预览下载上限，拒绝把截断内容作为完整对象。", TransferFailureCategory.Validation, Retryable: false));
    }

    internal static async Task<GetObjectMetadataResponse> GetDownloadMetadataAsync(
        IAmazonS3 client, S3ServiceType provider, string bucket, string key, string? version,
        CancellationToken cancellationToken)
    {
        var request = new GetObjectMetadataRequest { BucketName = bucket, Key = key, VersionId = version };
        if (provider is S3ServiceType.AmazonS3 or S3ServiceType.MinIO)
            request.ChecksumMode = ChecksumMode.ENABLED;
        try
        {
            return await client.GetObjectMetadataAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (AmazonS3Exception exception) when (request.ChecksumMode is not null &&
            exception.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.BadRequest or HttpStatusCode.NotImplemented)
        {
            // KMS checksum permission and compatible-server support can differ from GET permission.
            // Retry metadata without checksum mode, not the data request, and never label this verified.
            request.ChecksumMode = null;
            return await client.GetObjectMetadataAsync(request, cancellationToken).ConfigureAwait(false);
        }
    }

    internal static RemoteObjectIdentity CreateDownloadIdentity(GetObjectMetadataResponse metadata)
    {
        var full = string.Equals(metadata.ChecksumType?.Value, "FULL_OBJECT", StringComparison.Ordinal);
        var composite = string.Equals(metadata.ChecksumType?.Value, "COMPOSITE", StringComparison.Ordinal);
        return new RemoteObjectIdentity(metadata.ContentLength, metadata.ETag, metadata.VersionId)
        {
            FullObjectSha256 = full ? metadata.ChecksumSHA256 : null,
            FullObjectSha1 = full ? metadata.ChecksumSHA1 : null,
            FullObjectCrc32 = full ? metadata.ChecksumCRC32 : null,
            FullObjectCrc32C = full ? metadata.ChecksumCRC32C : null,
            FullObjectCrc64Nvme = full ? metadata.ChecksumCRC64NVME : null,
            IntegrityUnavailableReason = composite
                ? "COMPOSITE 校验值不能作为完整文件哈希验证（仅验证长度与对象身份）"
                : "无受支持的完整对象 SHA-256/SHA-1/CRC32/CRC32C/CRC64NVME 校验值（仅验证长度与对象身份）"
        };
    }

    private static (string? Value, string Algorithm) SelectDownloadChecksum(RemoteObjectIdentity remote)
    {
        if (!string.IsNullOrWhiteSpace(remote.FullObjectSha256)) return (remote.FullObjectSha256, "SHA-256");
        if (!string.IsNullOrWhiteSpace(remote.FullObjectSha1)) return (remote.FullObjectSha1, "SHA-1");
        if (!string.IsNullOrWhiteSpace(remote.FullObjectCrc64Nvme)) return (remote.FullObjectCrc64Nvme, "CRC64NVME");
        if (!string.IsNullOrWhiteSpace(remote.FullObjectCrc32C)) return (remote.FullObjectCrc32C, "CRC32C");
        if (!string.IsNullOrWhiteSpace(remote.FullObjectCrc32)) return (remote.FullObjectCrc32, "CRC32");
        return (null, string.Empty);
    }

    private static async Task<string> VerifyDownloadBeforeCommitAsync(
        string temporaryPath, RemoteObjectIdentity remote, DownloadCheckpoint checkpoint,
        TransferOperationContext context, CancellationToken cancellationToken)
    {
        try { return await VerifyFullObjectChecksumAsync(temporaryPath, remote, cancellationToken).ConfigureAwait(false); }
        catch (TransferExecutionException exception) when (exception.Failure.Category == TransferFailureCategory.Validation)
        {
            // Persist invalidation before destroying data so a manual retry cannot trust a failed full bitmap.
            var invalidated = checkpoint with
            {
                CompletedBytes = 0, CompletedSegments = [], IntegritySummary = exception.Failure.Message
            };
            await context.UpdateCheckpointAsync(0, invalidated, context.MultipartCheckpoint, cancellationToken).ConfigureAwait(false);
            File.Delete(temporaryPath);
            throw;
        }
    }

    internal static async Task<string> VerifyFullObjectChecksumAsync(
        string temporaryPath, RemoteObjectIdentity remote, CancellationToken cancellationToken)
    {
        var (expected, algorithm) = SelectDownloadChecksum(remote);
        if (expected is null) return remote.IntegrityUnavailableReason;
        await using var stream = new FileStream(temporaryPath, FileMode.Open, FileAccess.Read, FileShare.Read,
            128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var bytes = algorithm switch
        {
            "SHA-256" => await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false),
            "SHA-1" => await SHA1.HashDataAsync(stream, cancellationToken).ConfigureAwait(false),
            "CRC32C" or "CRC64NVME" => await ComputeDownloadCrcAsync(stream, algorithm == "CRC64NVME", cancellationToken).ConfigureAwait(false),
            _ => await ComputeCrc32Async(stream, cancellationToken).ConfigureAwait(false)
        };
        var actual = Convert.ToBase64String(bytes);
        if (!string.Equals(actual, expected, StringComparison.Ordinal))
            throw new TransferExecutionException(new TransferFailureInfo(
                $"完整性校验失败：下载文件 {algorithm} 与服务端 FULL_OBJECT 校验值不符。", TransferFailureCategory.Validation, Retryable: false));
        return $"已验证 FULL_OBJECT {algorithm}";
    }

    private static async Task<byte[]> ComputeCrc32Async(Stream stream, CancellationToken cancellationToken)
    {
        using var hash = new Amazon.Runtime.Internal.Util.Crc32Managed();
        return await hash.ComputeHashAsync(stream, cancellationToken).ConfigureAwait(false);
    }

    // The AWS SDK's CRC32C and CRC64NVME implementations require the optional native CRT.
    // Both use reflected input, all-ones initialization and a big-endian wire checksum.
    private static async Task<byte[]> ComputeDownloadCrcAsync(Stream stream, bool nvme, CancellationToken cancellationToken)
    {
        var buffer = new byte[128 * 1024];
        var crc32 = uint.MaxValue;
        var crc64 = ulong.MaxValue;
        int count;
        while ((count = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
        {
            if (nvme)
            {
                for (var i = 0; i < count; i++)
                    crc64 = NvmeTable[(byte)(crc64 ^ buffer[i])] ^ (crc64 >> 8);
            }
            else
            {
                var i = 0;
                for (; i + 8 <= count; i += 8)
                    crc32 = BitOperations.Crc32C(crc32, BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(i)));
                for (; i < count; i++) crc32 = BitOperations.Crc32C(crc32, buffer[i]);
            }
        }
        var result = new byte[nvme ? 8 : 4];
        if (nvme) BinaryPrimitives.WriteUInt64BigEndian(result, ~crc64);
        else BinaryPrimitives.WriteUInt32BigEndian(result, ~crc32);
        return result;
    }

    private static readonly ulong[] NvmeTable = CreateNvmeTable();

    private static ulong[] CreateNvmeTable()
    {
        const ulong reflectedPolynomial = 0x9A6C9329AC4BC9B5UL;
        var table = new ulong[256];
        for (var i = 0; i < table.Length; i++)
        {
            var value = (ulong)i;
            for (var bit = 0; bit < 8; bit++)
                value = (value >> 1) ^ ((value & 1) != 0 ? reflectedPolynomial : 0);
            table[i] = value;
        }
        return table;
    }
}
