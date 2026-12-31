using S3Explorer.Core;

namespace S3Explorer.App;

internal sealed class SettingsDialog : Form
{
    private readonly CheckBox _remember = new() { Text = "记住窗口布局", AutoSize = true };
    private readonly CheckBox _delete = new() { Text = "删除前确认", AutoSize = true };
    private readonly CheckBox _overwrite = new() { Text = "覆盖前确认", AutoSize = true };
    private readonly CheckBox _remoteDiagnostics = new()
    {
        Name = "EnableRemoteDiagnostics", Text = "允许向 Sentry 发送错误和性能数据",
        AutoSize = true, Dock = DockStyle.Top, Padding = new Padding(18, 14, 0, 0)
    };
    private readonly CheckBox _strictDownloads = new()
    {
        Name = "RequireFullObjectChecksum", Text = "严格校验 S3 下载（队列和文件剪贴板）",
        AutoSize = true, Dock = DockStyle.Top, Padding = new Padding(18, 14, 0, 0)
    };
    private readonly CheckBox _autoConnect = new() { Text = "启动时自动连接最后账户", AutoSize = true };
    private readonly CheckBox _checkForUpdates = new() { Name = "CheckForUpdatesOnStartup", Text = "启动时自动检查更新", AutoSize = true };
    private readonly CheckBox _keepRunningInTray = new() { Name = "KeepRunningInTray", Text = "关闭或最小化主窗口时驻留系统托盘", AutoSize = true };
    private readonly CheckBox _showTrayNotifications = new() { Name = "ShowTrayTransferNotifications", Text = "在托盘显示传输完成或失败通知", AutoSize = true };
    private readonly TextBox _download = new();
    private readonly NumericUpDown _listingTimeout = new() { Minimum = 0, Maximum = 3600 };
    private readonly NumericUpDown _pageSize = new()
    {
        Minimum = ObjectListingLimits.MinimumPageSize,
        Maximum = ObjectListingLimits.MaximumPageSize,
        Increment = 100,
        ThousandsSeparator = true
    };
    private readonly NumericUpDown _cacheLimit = new()
    {
        Minimum = ObjectListingLimits.MinimumCacheLimit,
        Maximum = ObjectListingLimits.MaximumCacheLimit,
        Increment = 10_000,
        ThousandsSeparator = true
    };
    private readonly NumericUpDown _files = new() { Minimum = 1, Maximum = 32 };
    private readonly NumericUpDown _parts = new() { Minimum = 1, Maximum = 32 };
    private readonly NumericUpDown _threshold = new() { Name = "MultipartThresholdMb", Minimum = 5, Maximum = 5120 };
    private readonly NumericUpDown _partSize = new() { Minimum = 5, Maximum = 512 };
    private readonly NumericUpDown _retries = new() { Minimum = 0, Maximum = 20 };
    private readonly NumericUpDown _delay = new() { Minimum = 0, Maximum = 300 };
    private readonly NumericUpDown _uploadLimit = new() { Minimum = 0, Maximum = 1_048_576, ThousandsSeparator = true, Increment = 1024 };
    private readonly NumericUpDown _downloadLimit = new() { Minimum = 0, Maximum = 1_048_576, ThousandsSeparator = true, Increment = 1024 };

    public AppSettings Settings { get; private set; }

    public SettingsDialog(AppSettings settings)
    {
        Settings = settings;
        Text = "选项";
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(690, 500);
        MinimumSize = new Size(640, 450);
        ShowInTaskbar = false;
        AutoScaleMode = AutoScaleMode.Font;

        var tabs = new TabControl { Dock = DockStyle.Fill };
        tabs.TabPages.Add(BuildGeneral());
        tabs.TabPages.Add(BuildListing());
        tabs.TabPages.Add(BuildTransfer());
        tabs.TabPages.Add(BuildSecurity());
        tabs.TabPages.Add(BuildDiagnostics());
        var buttons = new FlowLayoutPanel
        {
            Name = "SettingsDialogFooter",
            Dock = DockStyle.Bottom,
            Height = 54,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false,
            Padding = new Padding(8)
        };
        var cancel = new Button
        {
            Name = "CancelSettingsButton",
            Text = "取消",
            DialogResult = DialogResult.Cancel,
            Size = new Size(88, 32)
        };
        var ok = new Button
        {
            Name = "SaveSettingsButton",
            Text = "确定",
            DialogResult = DialogResult.OK,
            Size = new Size(88, 32)
        };
        ok.Click += (_, _) => Settings = settings with
        {
            RememberLayout = _remember.Checked,
            ConfirmDelete = _delete.Checked,
            ConfirmOverwrite = _overwrite.Checked,
            RequireFullObjectChecksum = _strictDownloads.Checked,
            EnableRemoteDiagnostics = _remoteDiagnostics.Checked,
            AutoConnectLastProfile = _autoConnect.Checked,
            CheckForUpdatesOnStartup = _checkForUpdates.Checked,
            KeepRunningInTray = _keepRunningInTray.Checked,
            ShowTrayTransferNotifications = _showTrayNotifications.Checked,
            DefaultDownloadDirectory = _download.Text.Trim(),
            ObjectPageSize = (int)_pageSize.Value,
            ListingTimeoutSeconds = (int)_listingTimeout.Value,
            ObjectCacheLimit = (int)_cacheLimit.Value,
            ConcurrentTransfers = (int)_files.Value,
            MultipartConcurrency = (int)_parts.Value,
            MultipartThresholdMb = (int)_threshold.Value,
            PartSizeMb = (int)_partSize.Value,
            RetryCount = (int)_retries.Value,
            RetryDelaySeconds = (int)_delay.Value,
            UploadLimitKibPerSecond = (int)_uploadLimit.Value,
            DownloadLimitKibPerSecond = (int)_downloadLimit.Value
        };
        buttons.Controls.AddRange([cancel, ok]);
        Controls.Add(tabs);
        Controls.Add(buttons);
        AcceptButton = ok;
        CancelButton = cancel;

        _remember.Checked = settings.RememberLayout;
        _delete.Checked = settings.ConfirmDelete;
        _overwrite.Checked = settings.ConfirmOverwrite;
        _strictDownloads.Checked = settings.RequireFullObjectChecksum;
        _remoteDiagnostics.Checked = settings.EnableRemoteDiagnostics;
        _remoteDiagnostics.Enabled = RemoteDiagnostics.IsConfigured || settings.EnableRemoteDiagnostics;
        _autoConnect.Checked = settings.AutoConnectLastProfile;
        _checkForUpdates.Checked = settings.CheckForUpdatesOnStartup;
        _keepRunningInTray.Checked = settings.KeepRunningInTray;
        _showTrayNotifications.Checked = settings.ShowTrayTransferNotifications;
        _showTrayNotifications.Enabled = settings.KeepRunningInTray;
        _keepRunningInTray.CheckedChanged += (_, _) =>
            _showTrayNotifications.Enabled = _keepRunningInTray.Checked;
        _download.Text = settings.DefaultDownloadDirectory;
        _listingTimeout.Value = settings.ListingTimeoutSeconds;
        _pageSize.Value = Math.Clamp(
            settings.ObjectPageSize,
            ObjectListingLimits.MinimumPageSize,
            ObjectListingLimits.MaximumPageSize);
        _cacheLimit.Value = Math.Clamp(
            settings.ObjectCacheLimit,
            ObjectListingLimits.MinimumCacheLimit,
            ObjectListingLimits.MaximumCacheLimit);
        _files.Value = settings.ConcurrentTransfers;
        _parts.Value = settings.MultipartConcurrency;
        _threshold.Value = Math.Clamp(settings.MultipartThresholdMb, 5, 5120);
        _partSize.Value = settings.PartSizeMb;
        _retries.Value = settings.RetryCount;
        _delay.Value = settings.RetryDelaySeconds;
        _uploadLimit.Value = Math.Clamp(settings.UploadLimitKibPerSecond, 0, 1_048_576);
        _downloadLimit.Value = Math.Clamp(settings.DownloadLimitKibPerSecond, 0, 1_048_576);
    }

    private TabPage BuildGeneral()
    {
        var page = new TabPage("常规");
        var panel = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Padding = new Padding(14) };
        panel.Controls.AddRange([
            _remember,
            _delete,
            _overwrite,
            _autoConnect,
            _checkForUpdates,
            _keepRunningInTray,
            _showTrayNotifications
        ]);
        var downloadPanel = new FlowLayoutPanel { AutoSize = true };
        downloadPanel.Controls.Add(new Label { Text = "默认下载目录：", AutoSize = true, Margin = new Padding(3, 8, 3, 3) });
        _download.Width = 390;
        downloadPanel.Controls.Add(_download);
        var browse = new Button { Text = "浏览..." };
        browse.Click += (_, _) =>
        {
            using var dialog = new FolderBrowserDialog { InitialDirectory = _download.Text };
            if (dialog.ShowDialog(this) == DialogResult.OK) _download.Text = dialog.SelectedPath;
        };
        downloadPanel.Controls.Add(browse);
        panel.Controls.Add(downloadPanel);
        page.Controls.Add(panel);
        return page;
    }

    private TabPage BuildListing()
    {
        var page = new TabPage("对象列表");
        var table = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(14), ColumnCount = 2 };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 210));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 160));
        var row = 0;
        AddNumber(table, ref row, "每页请求对象数：", _pageSize);
        AddNumber(table, ref row, "内存缓存对象上限：", _cacheLimit);
        AddNumber(table, ref row, "单页浏览超时（秒）：", _listingTimeout);
        table.Controls.Add(new Label
        {
            Text = "单页浏览超时包含重试，0 表示使用账户的连接超时。文件传输仍使用账户的请求超时。\r\n\r\n达到缓存上限后停止加载，并在状态栏显示提示。最大可配置为 1,000,000。",
            AutoSize = true,
            MaximumSize = new Size(560, 0),
            Margin = new Padding(3, 14, 3, 3)
        }, 0, row);
        table.SetColumnSpan(table.GetControlFromPosition(0, row)!, 2);
        page.Controls.Add(table);
        return page;
    }

    private TabPage BuildTransfer()
    {
        var page = new TabPage("传输");
        var table = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(14), ColumnCount = 2 };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 190));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 130));
        var row = 0;
        AddNumber(table, ref row, "同时传输文件数：", _files);
        AddNumber(table, ref row, "单文件分片并发数：", _parts);
        AddNumber(table, ref row, "分片传输阈值（MB）：", _threshold);
        AddNumber(table, ref row, "分片大小（MB）：", _partSize);
        AddNumber(table, ref row, "失败重试次数：", _retries);
        AddNumber(table, ref row, "重试基础间隔（秒）：", _delay);
        AddNumber(table, ref row, "上传限速（KiB/s）：", _uploadLimit);
        AddNumber(table, ref row, "下载限速（KiB/s）：", _downloadLimit);
        var note = new Label
        {
            Text = "限速 0 表示不限速；重试采用抖动退避。上传分片至少 5 MiB，大文件下载分段至少 32 MiB。",
            AutoSize = true, MaximumSize = new Size(560, 0), Margin = new Padding(3, 12, 3, 3)
        };
        table.Controls.Add(note, 0, row);
        table.SetColumnSpan(note, 2);
        page.Controls.Add(table);
        return page;
    }

    private static void AddNumber(TableLayoutPanel table, ref int row, string label, NumericUpDown control)
    {
        table.Controls.Add(new Label { Text = label, AutoSize = true, Margin = new Padding(3, 8, 3, 3) }, 0, row);
        table.Controls.Add(control, 1, row);
        row++;
    }

    private TabPage BuildDiagnostics()
    {
        var page = new TabPage("诊断");
        page.Controls.Add(new Label
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(18),
            Text = (RemoteDiagnostics.IsConfigured ? "" : "当前未配置 Sentry DSN，远程上报不可用。\r\n\r\n") +
                   "开启后，S3 Explorer 会把版本、错误类型、调用栈中的方法名、传输结果和目录浏览耗时发送到 Sentry 云服务（默认美国区），用于定位故障和卡顿。\r\n\r\n" +
                   "不上传本地日志文件、异常原文、访问凭据、存储桶名称、对象路径或搜索内容。接收服务在联网时可见来源 IP。\r\n\r\n" +
                   "默认开启。取消勾选并点击“确定”即可停止收集。关闭后仍可在“工具”菜单查看本地日志、导出诊断报告。"
        });
        page.Controls.Add(_remoteDiagnostics);
        return page;
    }

    private TabPage BuildSecurity()
    {
        var page = new TabPage("安全");
        var text = new Label
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(18),
            Text = "服务端没有可用的完整对象校验值时，严格模式会停止下载，普通模式只核对长度和对象身份。两种模式都会拒绝校验不符的文件。\r\n\r\n" +
                   "✓ 使用 Windows DPAPI CurrentUser 加密 SecretKey 和 SessionToken\r\n\r\n" +
                   "✓ 日志隐藏 AccessKey、SecretKey、SessionToken、Authorization Header 和预签名查询串\r\n\r\n" +
                   "✓ 导出连接默认不包含凭据\r\n\r\n" +
                   "忽略证书错误仅用于受控测试环境。",
            AutoSize = false
        };
        page.Controls.Add(text);
        page.Controls.Add(_strictDownloads);
        return page;
    }
}
