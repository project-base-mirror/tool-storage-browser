using System.Text.Json;
using S3Explorer.Core;

namespace S3Explorer.App;

internal sealed partial class MainForm
{
    // Both queues are owned by the UI thread. A navigation can have two views
    // (cached and refreshed), and request time can overlap the cached view.
    private sealed record ListingSample(DateTimeOffset AtUtc, long NavigationId, string Operation,
        string Outcome, bool CacheHit, int PagesReceived, int ItemsReceived, int PageSize,
        int PageTimeoutSeconds, double RequestMs, double TotalMs);

    private sealed record ViewSample(DateTimeOffset AtUtc, long NavigationId, bool CachedPreview,
        bool Filtered, bool VirtualMode, int LoadedItems, int VisibleItems,
        double SortAndFilterMs, double ListUpdateMs);

    private readonly Queue<ListingSample> _listingSamples = new();
    private readonly Queue<ViewSample> _viewSamples = new();

    private void ApplyRemoteDiagnostics()
    {
        if (_automation is not null) return;
        try
        {
            RemoteDiagnostics.Configure(_settings.EnableRemoteDiagnostics, _developmentMode);
        }
        catch (Exception exception)
        {
            _logger.Error($"Sentry initialization failed ({exception.GetType().Name})");
            MessageBox.Show(this, "无法启用远程诊断，请检查 Sentry DSN。仍可使用本地日志。",
                "远程诊断", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private static void RememberSample<T>(Queue<T> samples, T sample)
    {
        if (samples.Count == 100) samples.Dequeue();
        samples.Enqueue(sample);
    }

    private async Task ExportDiagnosticsAsync()
    {
        using var dialog = new SaveFileDialog
        {
            Title = "导出本地诊断报告（不含账号、对象路径和原始日志）",
            Filter = "JSON 文件 (*.json)|*.json",
            DefaultExt = "json",
            FileName = $"S3Explorer-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.json"
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        var path = dialog.FileName;
        var listings = _listingSamples.ToArray();
        var views = _viewSamples.ToArray();
        var snapshot = _transfers.Snapshot;
        // Explicitly select scalar settings. Profiles, log lines, exception text,
        // request identifiers and task records can contain user or service data.
        var settings = new
        {
            _settings.ObjectPageSize, _settings.ObjectCacheLimit, _settings.ListingTimeoutSeconds,
            _settings.ConcurrentTransfers, _settings.MultipartConcurrency, _settings.MultipartThresholdMb,
            _settings.PartSizeMb, _settings.RetryCount, _settings.RetryDelaySeconds,
            _settings.RequireFullObjectChecksum
        };
        try
        {
            await Task.Run(async () =>
            {
                var failures = snapshot.Tasks
                    .Where(task => task.State == TransferTaskState.Failed && task.Failure is not null)
                    .Select(task => task.Failure!);
                var report = new
                {
                    GeneratedAtUtc = DateTimeOffset.UtcNow,
                    AppVersion = DisplayVersion,
                    WindowsVersion = Environment.OSVersion.Version.ToString(),
                    Runtime = Environment.Version.ToString(),
                    Environment.Is64BitProcess,
                    Settings = settings,
                    Listings = listings,
                    Views = views,
                    Transfers = new
                    {
                        BatchCount = snapshot.Batches.Count,
                        TasksByState = snapshot.Tasks.GroupBy(task => task.State)
                            .ToDictionary(group => group.Key.ToString(), group => group.Count()),
                        RequiresReview = snapshot.Tasks.Count(task => task.Failure?.RequiresReview == true),
                        Failures = failures.GroupBy(failure => new { failure.Category, failure.HttpStatusCode })
                            .Select(group => new
                            {
                                Category = group.Key.Category.ToString(),
                                group.Key.HttpStatusCode,
                                Count = group.Count()
                            }).ToArray()
                    }
                };
                await using var stream = File.Create(path);
                await JsonSerializer.SerializeAsync(stream, report, new JsonSerializerOptions { WriteIndented = true });
            });
            _requestStatus.Text = "诊断报告已保存到本地";
        }
        catch (Exception exception)
        {
            ErrorDialog.ShowException(this, "保存失败", "导出诊断报告", exception, path);
        }
    }
}
