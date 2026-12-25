namespace EAP.Application.Transactions;

public sealed class TransactionLogEntry
{
    public string TransactionId { get; set; } = string.Empty;

    public DateTime TransactionTime { get; set; }

    public string ApiName { get; set; } = string.Empty;

    public string RequestUrl { get; set; } = string.Empty;

    public string RequestMethod { get; set; } = string.Empty;

    public string? RequestJson { get; set; }

    public string? ResponseJson { get; set; }

    public int Status { get; set; }

    public string Message { get; set; } = string.Empty;

    public DateTime StartTime { get; set; }

    public DateTime EndTime { get; set; }

    public long DurationMilliseconds { get; set; }

    public string? OperatorId { get; set; }
}
