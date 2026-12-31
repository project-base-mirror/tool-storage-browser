using System.Reflection;
using S3Explorer.Core;
using Sentry;
using Sentry.Protocol;

namespace S3Explorer.App;

internal static class RemoteDiagnostics
{
    // A Sentry public client DSN can be supplied by the release build or locally
    // at startup. Never use the account's API token or any storage credentials.
    private static readonly string? Dsn = Environment.GetEnvironmentVariable("S3EXPLORER_SENTRY_DSN")
        ?? typeof(Program).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == "S3Explorer.SentryDsn")?.Value;
    private static IDisposable? _sdk;
    public static bool IsConfigured => !string.IsNullOrWhiteSpace(Dsn);

    public static void Configure(bool enabled, bool development)
    {
        if (!enabled || !IsConfigured)
        {
            Close();
            return;
        }
        if (_sdk is not null) return;

        _sdk = SentrySdk.Init(options =>
        {
            options.Dsn = Dsn;
            options.Release = $"s3-explorer@{Application.ProductVersion}";
            options.Environment = development ? "development" : "production";
            options.SendDefaultPii = false;
            options.IsEnvironmentUser = false;
            options.AutoSessionTracking = false;
            options.MaxBreadcrumbs = 0;
            options.DisableFileWrite = true;
            options.ShutdownTimeout = TimeSpan.FromSeconds(2);

            // S3 puts bucket names in hosts and object keys in paths. Do not
            // instrument HTTP, propagate trace headers or collect system meters.
            options.CaptureFailedRequests = false;
            options.DisableSentryHttpMessageHandler = true;
            options.TracePropagationTargets = [];
            options.DisableDiagnosticSourceIntegration();
            options.DisableSystemDiagnosticsMetricsIntegration();
            // Program already handles WinForms and AppDomain exceptions.
            options.DisableAppDomainUnhandledExceptionCapture();
            options.SetBeforeSend(SanitizeError);
        });
    }

    // Build a new event from code symbols only. SDK contexts, Exception.Data,
    // messages, request details, file paths and breadcrumbs must stay local.
    private static SentryEvent? SanitizeError(SentryEvent source)
    {
        if (source.Exception is OperationCanceledException || source.SentryExceptions is null) return null;
        var exceptions = new List<SentryException>();
        foreach (var exception in source.SentryExceptions)
        {
            var stack = new SentryStackTrace();
            if (exception.Stacktrace is { } original)
                foreach (var frame in original.Frames)
                    stack.Frames.Add(new SentryStackFrame
                    {
                        Module = frame.Module,
                        Function = frame.Function,
                        InApp = frame.InApp
                    });
            exceptions.Add(new SentryException
            {
                Type = exception.Type,
                Module = exception.Module,
                Stacktrace = stack
            });
        }
        if (exceptions.Count == 0) return null;
        return new SentryEvent
        {
            Release = source.Release,
            Environment = source.Environment,
            Level = source.Level,
            SentryExceptions = exceptions
        };
    }

    public static void RecordError(Exception exception)
    {
        if (_sdk is not null && exception is not OperationCanceledException)
            SentrySdk.CaptureException(exception);
    }

    public static void RecordListing(string operation, string outcome, bool cached, int pages,
        int items, double requestMs, double totalMs)
    {
        if (_sdk is null) return;
        var attributes = new Dictionary<string, object>
        {
            ["operation"] = operation, ["outcome"] = outcome, ["cache_hit"] = cached
        };
        SentrySdk.Metrics.EmitDistribution("folder.request", requestMs, MeasurementUnit.Duration.Millisecond, attributes);
        SentrySdk.Metrics.EmitDistribution("folder.total", totalMs, MeasurementUnit.Duration.Millisecond, attributes);
        SentrySdk.Logger.LogInfo(log =>
        {
            log.SetAttribute("operation", operation);
            log.SetAttribute("outcome", outcome);
            log.SetAttribute("cache_hit", cached);
            log.SetAttribute("pages", pages);
            log.SetAttribute("items", items);
            log.SetAttribute("request_ms", requestMs);
            log.SetAttribute("total_ms", totalMs);
        }, "Folder listing");
    }

    public static void RecordView(bool preview, bool virtualMode, bool filtered, double sortMs, double updateMs)
    {
        if (_sdk is null) return;
        var attributes = new Dictionary<string, object>
        {
            ["cached_preview"] = preview, ["virtual_mode"] = virtualMode, ["filtered"] = filtered
        };
        SentrySdk.Metrics.EmitDistribution("folder.sort_filter", sortMs, MeasurementUnit.Duration.Millisecond, attributes);
        SentrySdk.Metrics.EmitDistribution("folder.list_update", updateMs, MeasurementUnit.Duration.Millisecond, attributes);
    }

    public static void RecordTransfer(TransferDirection direction, TransferTaskState state, TransferFailureInfo? failure)
    {
        if (_sdk is null) return;
        SentrySdk.Metrics.EmitCounter("transfer.finished", 1, new Dictionary<string, object>
        {
            ["direction"] = direction.ToString(), ["state"] = state.ToString()
        });
        if (state != TransferTaskState.Failed) return;
        SentrySdk.Logger.LogWarning(log =>
        {
            log.SetAttribute("direction", direction.ToString());
            log.SetAttribute("category", (failure?.Category ?? TransferFailureCategory.Unknown).ToString());
            if (failure?.HttpStatusCode is int status) log.SetAttribute("http_status", status);
        }, "Transfer failed");
    }

    public static void FlushFatalError()
    {
        if (_sdk is not null) SentrySdk.Flush(TimeSpan.FromSeconds(2));
    }

    public static void Close() => Interlocked.Exchange(ref _sdk, null)?.Dispose();
}
