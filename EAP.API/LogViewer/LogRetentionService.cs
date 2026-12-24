using System.Globalization;
using System.Text.RegularExpressions;

namespace EAP.Api.LogViewer;

internal sealed class LogRetentionService : BackgroundService
{
    private static readonly Regex LogDatePattern = new(
        "^eap-api(?:-error|-payload)?-(?<date>\\d{4}-\\d{2}-\\d{2})(?:_|\\.log$)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly TimeSpan CleanupInterval = TimeSpan.FromHours(6);
    private readonly ILogger<LogRetentionService> _logger;
    private readonly string _logDirectory;

    public LogRetentionService(ILogger<LogRetentionService> logger)
        : this(logger, Path.Combine(AppContext.BaseDirectory, LogViewerOptions.LogDirectory))
    {
    }

    internal LogRetentionService(ILogger<LogRetentionService> logger, string logDirectory)
    {
        _logger = logger;
        _logDirectory = Path.GetFullPath(logDirectory);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            DeleteExpiredLogs(DateOnly.FromDateTime(DateTime.Today));

            try
            {
                await Task.Delay(CleanupInterval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    internal void DeleteExpiredLogs(DateOnly today)
    {
        if (!Directory.Exists(_logDirectory))
        {
            return;
        }

        var cutoffDate = today.AddDays(1 - LogViewerOptions.RetentionDays);
        var deletedCount = 0;

        foreach (var filePath in Directory.EnumerateFiles(_logDirectory, "*.log", SearchOption.AllDirectories))
        {
            var match = LogDatePattern.Match(Path.GetFileName(filePath));
            if (!match.Success
                || !DateOnly.TryParseExact(
                    match.Groups["date"].Value,
                    "yyyy-MM-dd",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var logDate)
                || logDate >= cutoffDate)
            {
                continue;
            }

            try
            {
                File.Delete(filePath);
                deletedCount++;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(
                    "[LOG_RETENTION_DELETE_FAILED] File={FilePath} Error={Error}",
                    filePath,
                    exception.Message);
            }
        }

        if (deletedCount > 0)
        {
            _logger.LogInformation(
                "[LOG_RETENTION_COMPLETED] Deleted={DeletedCount} RetentionDays={RetentionDays}",
                deletedCount,
                LogViewerOptions.RetentionDays);
        }
    }
}

