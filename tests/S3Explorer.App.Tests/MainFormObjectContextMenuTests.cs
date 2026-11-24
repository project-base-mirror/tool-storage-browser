using System.Reflection;
using S3Explorer.Core;
using Xunit;

namespace S3Explorer.App.Tests;

public sealed partial class MainFormInteractionTests
{
    [Fact]
    public async Task RightClickCreatesFolderInCurrentDirectoryOrSelectedChildWithoutNavigating()
    {
        await RunMessagePumpAsync(async unusedHost =>
        {
            var root = Path.Combine(Path.GetTempPath(), "s3-folder-context-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var profile = ConnectionProfile.CreatePreset(S3ServiceType.AmazonS3);
                var storage = DispatchProxy.Create<IS3StorageService, CreateFolderStorageProxy>();
                var fake = (CreateFolderStorageProxy)(object)storage;
                await using var queue = new PersistentTransferQueue(
                    new JsonTransferTaskStore(Path.Combine(root, "tasks.json")), new NeverRunExecutor());
                await queue.InitializeAsync(TestContext.Current.CancellationToken);
                var copied = new List<string>();
                using var form = CreateForm(queue, new TransferRuntimeConfiguration(),
                    new SimpleFileLogger(Path.Combine(root, "logs")), new SingleProfileStore(profile),
                    (text, _) => { copied.Add(text); return Task.CompletedTask; }, storage: storage);
                SetField(form, "_currentProfile", profile);
                SetField(form, "_currentBucket", "bucket");
                SetField(form, "_currentPrefix", "prefix/");
                var objects = GetField<ListView>(form, "_objects");
                _ = form.Handle;
                _ = objects.Handle;
                var rows = GetField<ContextMenuStrip>(form, "_objectMenu");
                var background = GetField<ContextMenuStrip>(form, "_objectBackgroundMenu");

                ListViewItem AddEntry(S3ObjectEntry entry) => objects.Items.Add(new ListViewItem(entry.Name) { Tag = entry });
                var file = AddEntry(new S3ObjectEntry("prefix/old.txt", "old.txt", 12, false, null, "STANDARD"));
                var folder = AddEntry(new S3ObjectEntry("prefix/目标 +%/", "目标 +%", 0, true, null, "STANDARD"));
                file.Selected = true;
                folder.Selected = true;
                Assert.Equal(2, objects.SelectedItems.Count);

                void RightClick(Point point) =>
                    InvokeProtected(objects, "OnMouseDown", new MouseEventArgs(MouseButtons.Right, 1, point.X, point.Y, 0));
                static Point AtRow(ListViewItem item) => new(12, item.Bounds.Top + item.Bounds.Height / 2);
                void ClickAndName(ToolStripMenuItem command, string name)
                {
                    using var timer = new System.Windows.Forms.Timer { Interval = 20 };
                    timer.Tick += (_, _) =>
                    {
                        var dialog = Application.OpenForms.Cast<Form>().FirstOrDefault(candidate => candidate.Text == "新建文件夹");
                        if (dialog is null) return;
                        timer.Stop();
                        dialog.Controls.OfType<TextBox>().Single().Text = name;
                        dialog.DialogResult = DialogResult.OK;
                    };
                    timer.Start();
                    command.PerformClick();
                }

                // A right-click on one of two selected rows preserves multi-selection, so the
                // single-directory commands do not pretend both items are a destination.
                RightClick(AtRow(folder));
                Assert.True(rows.Visible);
                Assert.Equal(2, objects.SelectedItems.Count);
                Assert.False(FindMenuItem(rows.Items, "ObjectFolderActionsContextMenu").Available);
                rows.Close();

                file.Selected = false;
                RightClick(AtRow(folder));
                Assert.True(rows.Visible);
                var actions = FindMenuItem(rows.Items, "ObjectFolderActionsContextMenu");
                Assert.True(actions.Available);
                var paths = FindMenuItem(rows.Items, "ObjectPathsContextMenu");
                paths.DropDownItems.OfType<ToolStripMenuItem>().Single(item => item.Text == "复制对象键").PerformClick();
                Assert.Equal("prefix/目标 +%/", Assert.Single(copied));
                Assert.False(FindMenuItem(paths.DropDownItems, "ObjectPresignContextMenu").Enabled);
                ClickAndName(FindMenuItem(actions.DropDownItems, "ObjectCreateChildFolderContextMenu"), "子目录");
                rows.Close();
                Assert.Equal((profile.Id, "bucket", "prefix/目标 +%/子目录/"), Assert.Single(fake.Folders));
                Assert.Equal("prefix/", GetField<string>(form, "_currentPrefix"));
                Assert.Equal(0, fake.ListRequests);

                // A selection is still present, but clicking blank space must never show the
                // row's delete/move actions or use the selected folder as a destination.
                var blank = new Point(12, folder.Bounds.Bottom + 15);
                Assert.Null(objects.GetItemAt(blank.X, blank.Y));
                RightClick(blank);
                Assert.True(background.Visible);
                Assert.False(rows.Visible);
                Assert.DoesNotContain(background.Items.OfType<ToolStripMenuItem>(), item => item.Text == "删除");
                ClickAndName(FindMenuItem(background.Items, "ObjectCreateFolderContextMenu"), "当前");
                background.Close();
                Assert.Equal(2, fake.Folders.Count);
                Assert.Equal((profile.Id, "bucket", "prefix/当前/"), fake.Folders[1]);
                await WaitUntilAsync(() => fake.ListRequests > 0, TimeSpan.FromSeconds(3));

                // The tree operation targets its own selected bucket without attempting to
                // list that bucket or changing the currently open prefix.
                var tree = GetField<TreeView>(form, "_tree");
                var targetBucket = new TreeNode("other-bucket") { Tag = new BucketNodeTag(profile, "other-bucket") };
                tree.Nodes.Add(targetBucket);
                typeof(MainForm).GetMethod("SelectTreeNodeWithoutNavigation", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(form, [targetBucket]);
                var bucketMenu = GetField<ContextMenuStrip>(form, "_bucketMenu");
                var before = fake.ListRequests;
                ClickAndName(FindMenuItem(bucketMenu.Items, "BucketCreateFolderContextMenu"), "根目录");
                Assert.Equal(3, fake.Folders.Count);
                Assert.Equal((profile.Id, "other-bucket", "根目录/"), fake.Folders[2]);
                Assert.Equal(before, fake.ListRequests);
                Assert.Equal("bucket", GetField<string>(form, "_currentBucket"));
                Assert.Equal("prefix/", GetField<string>(form, "_currentPrefix"));
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        });
    }

    public class CreateFolderStorageProxy : FakeStorageProxy
    {
        public List<(Guid Profile, string Bucket, string Key)> Folders { get; } = [];

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name == nameof(IS3StorageService.CreateFolderAsync) && args is not null)
            {
                Folders.Add((((ConnectionProfile)args[0]!).Id, (string)args[1]!, (string)args[2]!));
                return Task.CompletedTask;
            }
            return base.Invoke(method, args);
        }
    }
}
