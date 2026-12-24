using EAP.Api.LogViewer;
using Microsoft.Extensions.Logging.Abstractions;

namespace EAP.UnitTests.Api.LogViewer;

public sealed class LogRetentionServiceTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        "eap-log-retention-tests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public void DeleteExpiredLogs_DeletesOnlyRecognizedFilesOlderThanThirtyDays()
    {
        Directory.CreateDirectory(Path.Combine(_directory, "error"));
        Directory.CreateDirectory(Path.Combine(_directory, "payload"));

        var expiredMain = CreateFile("eap-api-2026-10-02.log");
        var expiredError = CreateFile(Path.Combine("error", "eap-api-error-2026-10-01_20261001_00.log"));
        var retainedPayload = CreateFile(Path.Combine("payload", "eap-api-payload-2026-10-03.log"));
        var unrelatedFile = CreateFile("application-2026-09-01.log");

        var service = new LogRetentionService(
            NullLogger<LogRetentionService>.Instance,
            _directory);

        service.DeleteExpiredLogs(new DateOnly(2026, 11, 1));

        Assert.False(File.Exists(expiredMain));
        Assert.False(File.Exists(expiredError));
        Assert.True(File.Exists(retainedPayload));
        Assert.True(File.Exists(unrelatedFile));
    }

    private string CreateFile(string relativePath)
    {
        var path = Path.Combine(_directory, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "test");
        return path;
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }
}

