using S3Explorer.Core;
using S3Explorer.Infrastructure.S3;

namespace S3Explorer.App;

internal sealed partial class MainForm
{
    private S3StorageService.FolderBrowser? _folderBrowser;

    private S3StorageService.FolderBrowser? GetFolderBrowser(ConnectionProfile profile)
    {
        if (_folderBrowser is not null && !SameConnectionSettings(_folderBrowser.Profile, profile))
            CloseFolderBrowser();

        // Shared profiles and environment credentials may rotate outside the application.
        if (profile.UsesExternalAwsCredentials || _storage is not S3StorageService service) return null;
        return _folderBrowser ??= service.CreateFolderBrowser(profile);
    }

    private void CloseFolderBrowser()
    {
        _folderBrowser?.Dispose();
        _folderBrowser = null;
    }
}
