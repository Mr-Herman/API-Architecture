namespace EAP.Api.LogViewer;

public sealed class LogViewerOptions
{
    public const string SectionName = "LogViewer";

    public const string LogDirectory = "logs";

    public const int PageSize = 50;

    public const int MaxSearchDays = 1;

    public const int RetentionDays = 30;

    public const int MaxConcurrentQueries = 2;

    public const int MaxRecordCharacters = 65536;

    public const int MaxPayloadBodyCharacters = 16 * 1024;

    public const int PayloadMatchWindowMinutes = 2;

    public const string LocalDebugDeviceId = "LOCAL_DEBUG";

    public bool Enabled { get; set; } = true;
}
