using System.Text.Json;
using S3Explorer.Core;

namespace S3Explorer.App;

internal sealed class DeleteResultDialog : Form
{
    public DeleteResultDialog(string location, int total, IReadOnlyList<DeleteIssue> issues, Exception? error)
    {
        Text = "删除结果";
        Icon = UiIcons.CreateApplicationIcon();
        StartPosition = FormStartPosition.CenterParent;
        MinimumSize = new Size(680, 360);
        ClientSize = new Size(880, 460);
        var failed = issues.Count(issue => issue.Kind == DeleteIssueKind.Failed);
        var unknown = issues.Count(issue => issue.Kind == DeleteIssueKind.Unconfirmed);
        var summary = $"成功 {total - issues.Count:N0}    失败 {failed:N0}    结果未知 {unknown:N0}    未执行 {issues.Count - failed - unknown:N0}";
        var header = new TextBox
        {
            Dock = DockStyle.Top, ReadOnly = true, Multiline = true, Height = 86,
            ScrollBars = ScrollBars.Vertical,
            Text = $"{location}\r\n{summary}\r\n结果未知的对象请先刷新核对，不会自动重试。" +
                (error is null ? "" : "\r\n" + SensitiveDataRedactor.Redact(error.Message))
        };
        var list = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, VirtualMode = true };
        list.Columns.Add("状态", 100);
        list.Columns.Add("对象 Key", 385);
        list.Columns.Add("原因", 360);
        list.RetrieveVirtualItem += (_, args) =>
        {
            var issue = issues[args.ItemIndex];
            args.Item = new ListViewItem(new[] { Status(issue.Kind), issue.Key, issue.Reason });
        };
        list.VirtualListSize = issues.Count;
        var close = new Button { Text = "关闭", AutoSize = true, DialogResult = DialogResult.Cancel };
        var canRetry = failed > 0 && error is not OperationCanceledException;
        var retry = new Button { Text = $"仅重试失败项 ({failed:N0})", AutoSize = true, Enabled = canRetry };
        retry.Click += (_, _) =>
        {
            if (MessageBox.Show(this, $"{location}\n确认重新删除 {failed:N0} 个失败对象？请确认它们未被替换。",
                    "重试删除", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
                DialogResult = DialogResult.Retry;
        };
        var export = new Button { Text = "导出未完成清单", AutoSize = true };
        export.Click += async (_, _) =>
        {
            using var picker = new SaveFileDialog { FileName = "delete-results.json", Filter = "JSON 文件|*.json" };
            if (picker.ShowDialog(this) != DialogResult.OK) return;
            export.Enabled = retry.Enabled = close.Enabled = false;
            try
            {
                await using var output = File.Create(picker.FileName);
                await JsonSerializer.SerializeAsync(output, issues.Select(issue =>
                    new { Status = Status(issue.Kind), issue.Key, issue.Reason }));
            }
            catch (Exception exception) { ErrorDialog.ShowException(this, "导出失败", "导出删除清单", exception); }
            finally { export.Enabled = close.Enabled = true; retry.Enabled = canRetry; }
        };
        var footer = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(8) };
        footer.Controls.AddRange([close, retry, export]);
        Controls.AddRange([list, header, footer]);
        CancelButton = close;
    }

    private static string Status(DeleteIssueKind kind) => kind switch
    {
        DeleteIssueKind.Failed => "失败",
        DeleteIssueKind.Unconfirmed => "结果未知",
        _ => "未执行"
    };
}
