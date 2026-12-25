using Amazon.S3;
using S3Explorer.Core;

namespace S3Explorer.Infrastructure.S3;

public sealed partial class S3StorageService
{
    public FolderBrowser CreateFolderBrowser(ConnectionProfile profile) => new(_factory, profile);

    public sealed class FolderBrowser : IDisposable
    {
        private readonly S3ClientFactory _factory;
        private readonly object _gate = new();
        private IAmazonS3? _idleClient;
        private bool _closed;

        internal FolderBrowser(S3ClientFactory factory, ConnectionProfile profile)
        {
            _factory = factory;
            Profile = profile;
        }

        public ConnectionProfile Profile { get; }

        public async Task<PagedObjectResult> ListObjectsAsync(
            string bucket, string prefix, string? continuationToken, int pageSize, CancellationToken cancellationToken)
        {
            // A cancelled request may still be unwinding when the next folder opens.
            // Each request owns its client until completion, retaining just one idle client.
            IAmazonS3? client;
            lock (_gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(_closed, this);
                client = _idleClient;
                _idleClient = null;
            }

            client ??= _factory.Create(Profile);
            try
            {
                return await ListObjectsCoreAsync(client, bucket, prefix, continuationToken, pageSize, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                lock (_gate)
                {
                    if (!_closed && _idleClient is null)
                    {
                        _idleClient = client;
                        client = null;
                    }
                }
                client?.Dispose();
            }
        }

        public void Dispose()
        {
            IAmazonS3? idle;
            lock (_gate)
            {
                _closed = true;
                idle = _idleClient;
                _idleClient = null;
            }
            idle?.Dispose();
        }
    }
}
