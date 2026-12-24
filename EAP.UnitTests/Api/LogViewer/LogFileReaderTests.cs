using EAP.Api.LogViewer;

namespace EAP.UnitTests.Api.LogViewer;

public sealed class LogFileReaderTests : IDisposable
{
    private readonly string _directory;

    public LogFileReaderTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "eap-log-viewer-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    [Fact]
    public async Task TryQueryAsync_ReturnsNewestMatchingEntriesFirstAndPagesResults()
    {
        var date = new DateOnly(2026, 10, 17);
        var started = new DateTime(2026, 10, 17, 9, 0, 0);
        var log = string.Join(
            Environment.NewLine,
            Enumerable.Range(0, 51).Select(index =>
                $"{started.AddMinutes(index):yyyy-MM-dd HH:mm:ss.fff} | INFO | [REQUEST] GET /api/item-{index:00} | Status=200 | Total=10.0ms | Pipeline | Trace=trace-{index:00}"));
        await File.WriteAllTextAsync(
            Path.Combine(_directory, "eap-api-2026-10-17.log"),
            log + Environment.NewLine);

        using var reader = CreateReader();
        var page = await reader.TryQueryAsync(
            new LogQueryRequest
            {
                StartDate = date,
                EndDate = date,
                Page = 1
            },
            CancellationToken.None);

        Assert.NotNull(page);
        Assert.Equal(LogViewerOptions.PageSize, page.Items.Count);
        Assert.Equal("/api/item-50", page.Items[0].Path);
        Assert.Equal("/api/item-01", page.Items[^1].Path);
        Assert.True(page.HasNext);

        var secondPage = await reader.TryQueryAsync(
            new LogQueryRequest
            {
                StartDate = date,
                EndDate = date,
                Page = 2
            },
            CancellationToken.None);

        Assert.NotNull(secondPage);
        Assert.Single(secondPage.Items);
        Assert.Equal("/api/item-00", secondPage.Items[0].Path);
        Assert.False(secondPage.HasNext);
    }

    [Fact]
    public async Task TryQueryAsync_DuplicateEntriesDoNotEndPaginationEarly()
    {
        var date = new DateOnly(2026, 10, 17);
        var started = new DateTime(2026, 10, 17, 9, 0, 0);
        var lines = Enumerable.Range(0, 55)
            .Select(index =>
                $"{started.AddSeconds(index):yyyy-MM-dd HH:mm:ss.fff} | INFO | [REQUEST] GET /api/item-{index:00} | Status=200 | Total=10.0ms | Pipeline | Trace=trace-{index:00}")
            .SelectMany(line => new[] { line, line });
        await File.WriteAllTextAsync(
            Path.Combine(_directory, "eap-api-2026-10-17.log"),
            string.Join(Environment.NewLine, lines) + Environment.NewLine);

        using var reader = CreateReader();
        var firstPage = await reader.TryQueryAsync(
            new LogQueryRequest { StartDate = date, EndDate = date, Page = 1 },
            CancellationToken.None);
        var secondPage = await reader.TryQueryAsync(
            new LogQueryRequest { StartDate = date, EndDate = date, Page = 2 },
            CancellationToken.None);

        Assert.NotNull(firstPage);
        Assert.Equal(LogViewerOptions.PageSize, firstPage.Items.Count);
        Assert.True(firstPage.HasNext);
        Assert.NotNull(secondPage);
        Assert.Equal(5, secondPage.Items.Count);
        Assert.False(secondPage.HasNext);
    }

    [Fact]
    public async Task TryQueryAsync_FiltersByLevelAndKeyword()
    {
        var date = new DateOnly(2026, 10, 17);
        await File.WriteAllTextAsync(
            Path.Combine(_directory, "eap-api-2026-10-17.log"),
            "2026-10-17 10:00:00.000 | WARN | [REQUEST_FAILED] POST /fis/Production/TrackOut | Status=400 | Total=20.0ms | Pipeline | Trace=trace-02" + Environment.NewLine);

        using var reader = CreateReader();
        var page = await reader.TryQueryAsync(
            new LogQueryRequest
            {
                StartDate = date,
                EndDate = date,
                Level = "WARN",
                Keyword = "TrackOut"
            },
            CancellationToken.None);

        Assert.NotNull(page);
        Assert.Single(page.Items);
        Assert.Equal("WARN", page.Items[0].Level);
    }

    [Fact]
    public async Task TryQueryAsync_AttachesSuccessfulPayloadByTraceId()
    {
        var date = new DateOnly(2026, 10, 17);
        await File.WriteAllTextAsync(
            Path.Combine(_directory, "eap-api-2026-10-17.log"),
            "2026-10-17 10:00:00.000 | INFO | [REQUEST] POST /fis/test | Status=200 | Total=20.0ms | Pipeline | Trace=trace-payload" + Environment.NewLine);

        var payloadDirectory = Path.Combine(_directory, "payload");
        Directory.CreateDirectory(payloadDirectory);
        await File.WriteAllTextAsync(
            Path.Combine(payloadDirectory, "eap-api-payload-2026-10-17.log"),
            "2026-10-17 10:00:00.001 | [HTTP_PAYLOAD] {\"LoggedAt\":\"2026-10-17T10:00:00.001\",\"TraceId\":\"trace-payload\",\"Method\":\"POST\",\"Path\":\"/fis/test\",\"StatusCode\":200,\"RequestBody\":\"{\\\"LotId\\\":\\\"LOT-1\\\"}\",\"ResponseBody\":\"{\\\"Status\\\":1}\"}" + Environment.NewLine);

        using var reader = CreateReader();
        var page = await reader.TryQueryAsync(
            new LogQueryRequest { StartDate = date, EndDate = date },
            CancellationToken.None);

        Assert.NotNull(page);
        Assert.Single(page.Items);
        Assert.Contains("LOT-1", page.Items[0].RequestBody);
        Assert.Contains("Status", page.Items[0].ResponseBody);
    }

    [Fact]
    public async Task TryQueryAsync_FiltersAndDisplaysDeviceId()
    {
        var date = new DateOnly(2026, 10, 17);
        var log = string.Join(
            Environment.NewLine,
            "2026-10-17 10:00:00.000 | INFO | [REQUEST] POST /fis/test | Status=200 | Total=20.0ms | DeviceId=NCL02-0667 | Pipeline | Trace=trace-device-1",
            "2026-10-17 10:01:00.000 | INFO | [REQUEST] POST /fis/test | Status=200 | Total=20.0ms | DeviceId=NCL02-0999 | Pipeline | Trace=trace-device-2");
        await File.WriteAllTextAsync(
            Path.Combine(_directory, "eap-api-2026-10-17.log"),
            log + Environment.NewLine);

        using var reader = CreateReader();
        var page = await reader.TryQueryAsync(
            new LogQueryRequest
            {
                StartDate = date,
                EndDate = date,
                DeviceId = "NCL02-0667"
            },
            CancellationToken.None);

        Assert.NotNull(page);
        Assert.Single(page.Items);
        Assert.Equal("NCL02-0667", page.Items[0].DeviceId);
        Assert.Equal("trace-device-1", page.Items[0].TraceId);
    }

    [Fact]
    public async Task TryQueryAsync_SearchesRotatedFileAfterLargeCurrentFile()
    {
        var date = new DateOnly(2026, 10, 17);
        var archivePath = Path.Combine(_directory, "eap-api-2026-10-17_20261017_00.log");
        await File.WriteAllTextAsync(
            archivePath,
            "2026-10-17 10:00:00.000 | INFO | [REQUEST] POST /fis/Production/TrackInBatch | Status=200 | Total=3.4ms | DeviceId=EQ-1 | Pipeline | Trace=trace-in-archive" + Environment.NewLine);

        var currentPath = Path.Combine(_directory, "eap-api-2026-10-17.log");
        var currentLog = string.Join(
            Environment.NewLine,
            Enumerable.Range(0, 50001).Select(index =>
                $"2026-10-17 11:00:00.000 | INFO | [REQUEST] GET /api/current-{index} | Status=200 | Total=1.0ms | Pipeline | Trace=current-{index}"));
        await File.WriteAllTextAsync(currentPath, currentLog + Environment.NewLine);
        File.SetLastWriteTimeUtc(archivePath, DateTime.UtcNow.AddMinutes(-1));
        File.SetLastWriteTimeUtc(currentPath, DateTime.UtcNow);

        using var reader = CreateReader();
        var page = await reader.TryQueryAsync(
            new LogQueryRequest
            {
                StartDate = date,
                EndDate = date,
                TraceId = "trace-in-archive"
            },
            CancellationToken.None);

        Assert.NotNull(page);
        Assert.Single(page.Items);
        Assert.Equal("trace-in-archive", page.Items[0].TraceId);
        Assert.False(page.Truncated);
    }

    [Fact]
    public async Task TryQueryAsync_SearchesKeywordInPayloadAndReturnsMainEntry()
    {
        var date = new DateOnly(2026, 10, 17);
        await File.WriteAllTextAsync(
            Path.Combine(_directory, "eap-api-2026-10-17.log"),
            "2026-10-17 10:00:00.000 | INFO | [REQUEST] POST /fis/Production/TrackInBatch | Status=200 | Total=3.4ms | DeviceId=EQ-1 | Pipeline | Trace=trace-payload-search" + Environment.NewLine);

        var payloadDirectory = Path.Combine(_directory, "payload");
        Directory.CreateDirectory(payloadDirectory);
        await using (var writer = new StreamWriter(
            Path.Combine(payloadDirectory, "eap-api-payload-2026-10-17.log")))
        {
            for (var index = 0; index < 55000; index++)
            {
                await writer.WriteLineAsync(
                    $"2026-10-17 09:00:00.000 | [HTTP_PAYLOAD] {{\"TraceId\":\"unrelated-{index}\",\"RequestBody\":\"unrelated\"}}");
            }

            await writer.WriteLineAsync(
                "2026-10-17 10:00:00.001 | [HTTP_PAYLOAD] {\"LoggedAt\":\"2026-10-17T10:00:00.001\",\"TraceId\":\"trace-payload-search\",\"Method\":\"POST\",\"Path\":\"/fis/Production/TrackInBatch\",\"StatusCode\":200,\"DeviceId\":\"EQ-1\",\"RequestBody\":\"{\\\"TransactionId\\\":\\\"01945d0b-c245-4560-bd0e-f7d06d287459\\\"}\",\"ResponseBody\":\"{\\\"Status\\\":0,\\\"ReturnMessage\\\":\\\"No database record was changed.\\\"}\"}");
        }

        using var reader = CreateReader();
        var page = await reader.TryQueryAsync(
            new LogQueryRequest
            {
                StartDate = date,
                EndDate = date,
                Keyword = "01945d0b-c245-4560-bd0e-f7d06d287459"
            },
            CancellationToken.None);

        Assert.NotNull(page);
        Assert.Single(page.Items);
        Assert.Equal("trace-payload-search", page.Items[0].TraceId);
        Assert.Contains("01945d0b-c245-4560-bd0e-f7d06d287459", page.Items[0].RequestBody);
        Assert.Contains("No database record was changed", page.Items[0].ResponseBody);
    }

    [Fact]
    public async Task TryQueryAsync_TraceLookupPreservesMultilineErrorDetails()
    {
        var date = new DateOnly(2026, 10, 17);
        var log = string.Join(
            Environment.NewLine,
            "2026-10-17 10:00:00.000 | ERROR | [UNHANDLED_ERROR] POST /fis/test | Status=500 | Total=20.0ms | Pipeline | Trace=trace-error",
            "System.InvalidOperationException: Original database error.",
            "   at EAP.DataAccess.TestRepository.ExecuteAsync()");
        await File.WriteAllTextAsync(
            Path.Combine(_directory, "eap-api-2026-10-17.log"),
            log + Environment.NewLine);

        using var reader = CreateReader();
        var page = await reader.TryQueryAsync(
            new LogQueryRequest
            {
                StartDate = date,
                EndDate = date,
                TraceId = "trace-error"
            },
            CancellationToken.None);

        Assert.NotNull(page);
        Assert.Single(page.Items);
        Assert.Contains("Original database error", page.Items[0].RawText);
        Assert.Contains("TestRepository.ExecuteAsync", page.Items[0].RawText);
    }

    [Fact]
    public async Task TryQueryAsync_HidesTechnicalRequestsFromExistingLogFiles()
    {
        var date = new DateOnly(2026, 10, 17);
        var log = string.Join(
            Environment.NewLine,
            "2026-10-17 10:00:00.000 | INFO | [REQUEST] GET / | Status=302 | Total=1.0ms | Pipeline | Trace=trace-root",
            "2026-10-17 10:00:01.000 | WARN | [REQUEST_FAILED] GET /ops/logs/api | Status=404 | Total=1.0ms | Pipeline | Trace=trace-viewer",
            "2026-10-17 10:00:02.000 | INFO | [REQUEST] GET /swagger/index.html | Status=200 | Total=1.0ms | Pipeline | Trace=trace-swagger",
            "2026-10-17 10:00:02.100 | WARN | [REQUEST_FAILED] GET /unknown | Status=404 | Total=1.0ms | Pipeline | Trace=trace-unknown",
            "2026-10-17 10:00:02.200 | INFO | Application service started.",
            "2026-10-17 10:00:03.000 | INFO | [REQUEST] POST /fis/Equipment/GetEqpStatus | Status=200 | Total=20.0ms | Pipeline | Trace=trace-business");
        await File.WriteAllTextAsync(
            Path.Combine(_directory, "eap-api-2026-10-17.log"),
            log + Environment.NewLine);

        using var reader = CreateReader();
        var page = await reader.TryQueryAsync(
            new LogQueryRequest { StartDate = date, EndDate = date },
            CancellationToken.None);

        Assert.NotNull(page);
        Assert.Single(page.Items);
        Assert.Equal("/fis/Equipment/GetEqpStatus", page.Items[0].Path);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, true);
        }
    }

    private LogFileReader CreateReader()
    {
        return new LogFileReader(new LogEntryParser(), _directory);
    }
}
