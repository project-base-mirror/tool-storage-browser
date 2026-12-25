using Amazon.S3;
using S3Explorer.Core;

namespace S3Explorer.App;

internal sealed class ErrorDialog : Form
{
    private ErrorDialog(string title, string operation, string location, Exception exception)
    {
        Text = SensitiveDataRedactor.Redact(title);
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(620, 410);
        MinimumSize = new Size(560, 360);
        ShowInTaskbar = false;

        var failure = Describe(exception, out var metadataCopy);
        var type = SensitiveDataRedactor.Redact(failure.ServiceCode ??
            (exception is TransferExecutionException ? failure.Category.ToString() : exception.GetType().Name));
        var status = failure.HttpStatusCode is int code && code > 0 ? $"{code} {(System.Net.HttpStatusCode)code}" : "—";
        var requestId = SensitiveDataRedactor.Redact(failure.RequestId ?? "—");
        var safeOperation = SensitiveDataRedactor.Redact(operation);
        var safeLocation = SensitiveDataRedactor.Redact(location);
        var safeMessage = SensitiveDataRedactor.Redact(exception.Message);
        var suggestion = SuggestFailure(failure, metadataCopy);

        var table = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(14),
            ColumnCount = 2,
            RowCount = 8
        };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 105));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        AddRow(table, 0, "操作：", safeOperation);
        AddRow(table, 1, "位置：", safeLocation);
        AddRow(table, 2, "错误类型：", type);
        AddRow(table, 3, "HTTP 状态：", status);
        AddRow(table, 4, "Request ID：", requestId);
        AddRow(table, 5, "消息：", safeMessage);
        AddRow(table, 6, "建议：", suggestion);

        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, AutoSize = true };
        var close = new Button { Text = "关闭", DialogResult = DialogResult.OK, Size = new Size(112, 32) };
        var copy = new Button { Text = "复制详细信息", Size = new Size(112, 32) };
        copy.Click += (_, _) => Clipboard.SetText(BuildDetails(
            safeOperation, safeLocation, type, status, requestId, safeMessage, suggestion));
        buttons.Controls.AddRange([close, copy]);
        table.Controls.Add(buttons, 0, 7);
        table.SetColumnSpan(buttons, 2);
        Controls.Add(table);
        AcceptButton = close;
        CancelButton = close;
    }

    public static void ShowException(IWin32Window? owner, string title, string operation, Exception exception, string location = "")
    {
        using var dialog = new ErrorDialog(title, operation, location, exception);
        dialog.ShowDialog(owner);
    }

    internal static string BuildDetails(
        string operation,
        string location,
        string type,
        string status,
        string requestId,
        string message,
        string suggestion) =>
        SensitiveDataRedactor.Redact(
            $"操作: {operation}\r\n位置: {location}\r\n类型: {type}\r\nHTTP: {status}\r\n" +
            $"RequestId: {requestId}\r\n消息: {message}\r\n建议: {suggestion}");

    private static void AddRow(TableLayoutPanel table, int row, string label, string value)
    {
        var baseFont = SystemFonts.MessageBoxFont ?? SystemFonts.DefaultFont;
        table.RowStyles.Add(new RowStyle(row == 5 || row == 6 ? SizeType.Percent : SizeType.AutoSize, row == 5 || row == 6 ? 50 : 0));
        table.Controls.Add(new Label { Text = label, AutoSize = true, Font = new Font(baseFont, FontStyle.Bold), Margin = new Padding(3, 6, 3, 3) }, 0, row);
        table.Controls.Add(new TextBox { Text = value, ReadOnly = true, BorderStyle = BorderStyle.None, Multiline = true,
            ScrollBars = row is 5 or 6 ? ScrollBars.Vertical : ScrollBars.None,
            Dock = DockStyle.Fill, BackColor = SystemColors.Control, Margin = new Padding(3, 6, 3, 3) }, 1, row);
    }

    private static TransferFailureInfo Describe(Exception exception, out bool metadataCopy)
    {
        // A wrapper can carry the write outcome while the underlying SDK error
        // carries the HTTP response. Preserve both for the same request.
        TransferFailureInfo? reported = null;
        AmazonS3Exception? service = null;
        Exception? cause = null;
        metadataCopy = false;
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is ObjectMetadataCopyException) metadataCopy = true;
            if (current is TransferExecutionException transfer) reported ??= transfer.Failure;
            if (current is AmazonS3Exception s3) service ??= s3;
            if (current is TimeoutException)
                cause = current;
            else if (current is OperationCanceledException or HttpRequestException or
                IOException or UnauthorizedAccessException or System.Net.Sockets.SocketException)
                cause ??= current;
        }
        var failure = reported ?? (cause is OperationCanceledException cancelled && cancelled.CancellationToken.IsCancellationRequested
            ? new TransferFailureInfo(cancelled.Message, TransferFailureCategory.Cancelled)
            : TransferFailureClassifier.Classify(cause ?? exception));
        return failure with
        {
            ServiceCode = service?.ErrorCode ?? failure.ServiceCode,
            HttpStatusCode = service is not null && (int)service.StatusCode > 0 ? (int)service.StatusCode : failure.HttpStatusCode,
            RequestId = service?.RequestId ?? failure.RequestId,
            RequiresReview = metadataCopy || failure.RequiresReview,
            Message = exception.Message
        };
    }

    internal static string Suggest(Exception exception) =>
        SuggestFailure(Describe(exception, out var metadataCopy), metadataCopy);

    internal static string SuggestFailure(TransferFailureInfo failure, bool metadataCopy = false)
    {
        if (metadataCopy)
            return "保留当前编辑内容，先刷新并检查目标对象。结果未确认不代表未创建副本；不要直接覆盖、删除或改名重复提交。";
        var review = failure.RequiresReview
            ? "请先刷新并核对源和目标。结果未确认不代表操作未生效，请不要直接覆盖、移动、删除或重复提交。"
            : "";
        if (failure.Category == TransferFailureCategory.Cancelled) return review + "操作已取消。";
        if (failure.Message.Contains("MinIO Endpoint", StringComparison.OrdinalIgnoreCase))
            return review + "请把 Endpoint 改为 MinIO S3 API 地址。默认 API 端口是 9000，默认 Console 端口是 9001。";
        var advice = failure.ServiceCode switch
        {
            "ExpiredToken" or "ExpiredTokenException" or "InvalidToken" or "TokenRefreshRequired" =>
                "临时凭据已过期或无效。请重新登录 SSO，或更新临时密钥及 Session Token。确认连接可用后再继续。",
            "AccessDenied" => "检查当前凭据的 S3 权限。若仅缺少 ListBuckets 权限，请在连接设置中配置默认 Bucket 或外部 Bucket。",
            "InvalidAccessKeyId" => "检查 Access Key 是否正确且仍然有效。",
            "SignatureDoesNotMatch" => "检查 Secret Key、Region、Endpoint、系统时间和地址风格。",
            "NoSuchBucket" => "Bucket 不存在，或当前 Endpoint / Region 不正确。",
            "NoSuchKey" or "NoSuchVersion" => "对象或指定版本已不存在，请刷新当前目录并核对版本。",
            "BucketNotEmpty" => "请核对现有对象、历史版本、删除标记和未完成的分片上传，再决定如何清理。",
            "RequestTimeTooSkewed" => "同步 Windows 系统时间后重试。",
            "SlowDown" or "Throttling" or "ThrottlingException" or "TooManyRequests" => ThrottleAdvice,
            "PreconditionFailed" or "ConditionalRequestConflict" => ConflictAdvice,
            "RequestTimeout" or "RequestTimeoutException" => TimeoutAdvice,
            "BadDigest" or "ChecksumMismatch" => "校验值不匹配。请核对源文件与远端版本，确认文件完整后再传输。",
            _ => failure.HttpStatusCode switch
            {
                401 or 403 => "请核对凭据有效期，以及当前账户对目标 Bucket 和对象的操作权限。",
                408 or 504 => TimeoutAdvice,
                409 or 412 => ConflictAdvice,
                429 => ThrottleAdvice,
                >= 500 => "服务端响应异常。请保留 Request ID，核对操作结果并查看服务状态。",
                _ => failure.Category switch
                {
                    TransferFailureCategory.Timeout => TimeoutAdvice,
                    TransferFailureCategory.Network => "检查网络连接、Endpoint、DNS 和代理。网络恢复后请先核对传输状态。",
                    TransferFailureCategory.Authentication or TransferFailureCategory.Authorization =>
                        "请检查当前连接的凭据和操作权限。",
                    TransferFailureCategory.Conflict => ConflictAdvice,
                    TransferFailureCategory.LocalIo => "检查本地磁盘可用空间、文件占用和目录写入权限，保留已下载的临时文件以便继续。",
                    TransferFailureCategory.NotFound => "请确认源文件、对象或指定版本仍然存在。",
                    _ => failure.RequiresReview ? "" : "查看日志获取完整信息，并检查网络与当前配置。"
                }
            }
        };
        return review + advice;
    }

    private const string TimeoutAdvice = "请求未在设定时间内完成。请检查网络、代理和超时设置。写入超时请先刷新并核对目标。";
    private const string ConflictAdvice = "对象可能已变化，或目标已存在。请先刷新并核对版本和覆盖条件，避免覆盖其他人的修改。";
    private const string ThrottleAdvice = "服务端正在限流。请降低并发传输数或分片并发数，等限流解除后再继续。";
}
