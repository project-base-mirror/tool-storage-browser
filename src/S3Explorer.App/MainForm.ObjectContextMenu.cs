using S3Explorer.Core;

namespace S3Explorer.App;

internal sealed partial class MainForm
{
    private readonly ContextMenuStrip _objectMenu = new() { Name = "ObjectContextMenu" };
    private readonly ContextMenuStrip _objectBackgroundMenu = new() { Name = "ObjectBackgroundContextMenu" };

    private void BuildObjectContextMenu()
    {
        var open = ContextCommand("open-folder", "打开", UiIconKind.Folder, async (_, _) =>
        {
            if (SelectedEntries() is [{ IsDirectory: true } folder] && EnsureLocation())
                await NavigateAsync(_currentProfile!, _currentBucket!, folder.Key, true);
        });
        open.Name = "ObjectOpenFolderContextMenu";
        var folderActions = new ToolStripMenuItem("在此文件夹内", UiIcons.Create(UiIconKind.Folder, 16));
        folderActions.Name = "ObjectFolderActionsContextMenu";

        ToolStripMenuItem FolderAction(string id, string label, UiIconKind icon, Func<string, Task> action) =>
            ContextCommand(id, label, icon, async (_, _) =>
            {
                if (SelectedEntries() is [{ IsDirectory: true } folder])
                    await RunUiCommandAsync(label, () => action(folder.Key));
            });

        var createChild = FolderAction("create-folder", "新建子文件夹...", UiIconKind.Folder, CreateFolderAtAsync);
        createChild.Name = "ObjectCreateChildFolderContextMenu";
        var pasteInto = FolderAction("clipboard-paste", "粘贴", UiIconKind.Paste, PasteObjectClipboardAtAsync);
        pasteInto.Name = "ObjectPasteIntoFolderContextMenu";
        folderActions.DropDownItems.AddRange([
            createChild,
            FolderAction("upload-file", "上传文件...", UiIconKind.Upload, UploadFilesAtAsync),
            FolderAction("upload-folder", "上传文件夹...", UiIconKind.Folder, UploadFolderAtAsync),
            pasteInto
        ]);
        var folderSeparator = new ToolStripSeparator();

        var download = ContextCommand("download", "下载...", UiIconKind.Download,
            async (_, _) => await RunUiCommandAsync("下载", DownloadSelectedAsync));
        download.Name = "ObjectDownloadContextMenu";
        download.ToolTipText = "直接从对象存储下载所选文件或文件夹";
        var preview = ContextCommand("view-object", "内容预览 / 编辑...", UiIconKind.Properties,
            async (_, _) => await RunUiCommandAsync("对象预览", PreviewSelectedObjectAsync));
        preview.Name = "ObjectPreviewContextMenu";
        var copy = ContextCommand("clipboard-copy", "复制", UiIconKind.Copy, async (_, _) => await CopySelectionToObjectClipboardAsync(false));
        var cut = ContextCommand("clipboard-cut", "剪切", UiIconKind.Move, async (_, _) => await CopySelectionToObjectClipboardAsync(true));
        var paste = ContextCommand("clipboard-paste", "粘贴到当前目录", UiIconKind.Copy, async (_, _) => await PasteObjectClipboardAsync());
        var copyTo = ContextCommand("copy-object", "复制到...", UiIconKind.Copy, async (_, _) => await CopyOrMoveSelectedAsync(false));
        var moveTo = ContextCommand("move-object", "移动到...", UiIconKind.Move, async (_, _) => await CopyOrMoveSelectedAsync(true));
        var rename = ContextCommand("rename-object", "重命名...", UiIconKind.Properties, async (_, _) => await RenameSelectedAsync());
        rename.Name = "ObjectRenameContextMenu";
        var delete = ContextCommand("delete-object", "删除", UiIconKind.Delete, async (_, _) => await DeleteSelectedAsync());

        var paths = new ToolStripMenuItem("复制路径或链接", UiIcons.Create(UiIconKind.Copy, 16)) { Name = "ObjectPathsContextMenu" };
        var presign = ContextCommand("presign", "生成预签名 URL...", UiIconKind.Copy, (_, _) => ShowPresignedUrl());
        presign.Name = "ObjectPresignContextMenu";
        paths.DropDownItems.AddRange([
            ContextCommand("copy-path", "复制 S3 路径", UiIconKind.Copy, async (_, _) => await CopySelectedPathsAsync()),
            ContextCommand("copy-key", "复制对象键", UiIconKind.Copy, async (_, _) => await CopySelectedKeysAsync()),
            presign
        ]);

        var properties = ContextCommand("properties", "属性...", UiIconKind.Properties, async (_, _) => await ShowPropertiesAsync());
        var batchMetadata = ContextCommand("batch-metadata", "批量 Header / Metadata...", UiIconKind.Properties, async (_, _) => await EditBatchMetadataAsync());
        var versions = ContextCommand("object-versions", "查看 / 恢复历史版本...", UiIconKind.Properties, async (_, _) => await ShowObjectVersionsAsync(true));
        versions.Name = "ObjectVersionsContextMenu";

        _objectMenu.Items.AddRange([
            open, folderActions, folderSeparator,
            download, preview, new ToolStripSeparator(),
            copy, cut, paste, copyTo, moveTo, rename, delete, new ToolStripSeparator(),
            paths, properties, batchMetadata, versions, BuildObjectCdnContextMenu()
        ]);
        _objectMenu.Opening += (_, _) =>
        {
            var entries = SelectedEntries();
            var inBucket = _currentProfile is not null && _currentBucket is not null;
            var any = inBucket && entries.Count > 0;
            var oneFile = any && entries.Count == 1 && !entries[0].IsDirectory;
            var oneFolder = any && entries.Count == 1 && entries[0].IsDirectory;
            var hasFile = any && entries.Any(entry => !entry.IsDirectory);
            var canPaste = inBucket && CanPasteFiles();
            var capabilities = _currentProfile is null
                ? null
                : S3ProviderCapabilityRegistry.For(_currentProfile.ServiceType).Object;

            open.Available = folderActions.Available = folderSeparator.Available = oneFolder;
            pasteInto.Enabled = paste.Enabled = canPaste;
            download.Enabled = copy.Enabled = cut.Enabled = copyTo.Enabled = moveTo.Enabled = delete.Enabled = paths.Enabled = any;
            preview.Enabled = rename.Enabled = properties.Enabled = oneFile;
            batchMetadata.Enabled = hasFile;
            presign.Enabled = oneFile && capabilities?.PresignedUrl.Supported == true;
            versions.Enabled = oneFile && capabilities?.VersionOperations.Supported == true;
            UpdateCdnContextCommandStates();
        };

        var createFolder = ContextCommand("create-folder", "新建文件夹...", UiIconKind.Folder, async (_, _) => await CreateFolderAsync());
        createFolder.Name = "ObjectCreateFolderContextMenu";
        var backgroundPaste = ContextCommand("clipboard-paste", "粘贴", UiIconKind.Copy, async (_, _) => await PasteObjectClipboardAsync());
        backgroundPaste.Name = "ObjectBackgroundPasteContextMenu";
        var up = ContextCommand("up", "上一级", UiIconKind.Up, async (_, _) => await NavigateUpAsync());
        _objectBackgroundMenu.Items.AddRange([
            createFolder,
            ContextCommand("upload-file", "上传文件...", UiIconKind.Upload,
                async (_, _) => await RunUiCommandAsync("上传文件", UploadFilesAsync)),
            ContextCommand("upload-folder", "上传文件夹...", UiIconKind.Folder,
                async (_, _) => await RunUiCommandAsync("上传文件夹", UploadFolderAsync)),
            backgroundPaste,
            new ToolStripSeparator(),
            ContextCommand("refresh", "刷新", UiIconKind.Refresh, async (_, _) => await RefreshAsync()),
            up,
            ContextCommand("folder-sync", "文件夹同步...", UiIconKind.Sync, (_, _) => ShowFolderSync())
        ]);
        _objectBackgroundMenu.Opening += (_, args) =>
        {
            args.Cancel = _currentProfile is null || _currentBucket is null;
            if (args.Cancel) return;
            backgroundPaste.Enabled = CanPasteFiles();
            up.Enabled = _currentPrefix.Length > 0;
        };
    }

    private void ShowObjectContextMenu(object? sender, MouseEventArgs args)
    {
        if (args.Button != MouseButtons.Right) return;
        var hit = _objects.HitTest(args.Location).Item;
        if (hit?.Tag is not S3ObjectEntry)
        {
            // Blank space, the parent row and the pagination row are not selected objects.
            _objectBackgroundMenu.Show(_objects, args.Location);
            return;
        }

        if (!hit.Selected)
        {
            foreach (var item in _objects.SelectedItems.Cast<ListViewItem>().ToArray())
                item.Selected = false;
            hit.Selected = true;
        }
        _objectMenu.Show(_objects, args.Location);
    }
}
