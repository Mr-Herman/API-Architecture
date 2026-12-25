using System.Text.Json;
using EAP.Application.Interfaces;
using EAP.Application.Transactions;
using EAP.Models.Common;

namespace EAP.Api.Logging;

public sealed class TransactionLogRecorder
{
    private readonly ITransactionLogWriter _writer;
    private readonly ILogger<TransactionLogRecorder> _logger;

    public TransactionLogRecorder(ITransactionLogWriter writer, ILogger<TransactionLogRecorder> logger)
    {
        _writer = writer;
        _logger = logger;
    }

    public async Task WriteAsync(HttpContext context, string? requestBody, string? responseBody, DateTime startedAt, TimeSpan elapsed)
    {
        var attribute = context.GetEndpoint()?
            .Metadata
            .GetMetadata<RecordTransactionAttribute>();

        if (attribute is null || context.Items[RecordTransactionAttribute.RequestItemKey] is not ITransactionRequest request)
        {
            return;
        }

        try
        {
            var responseResult = ReadResponseResult(responseBody, context.Response.StatusCode);
            var entry = new TransactionLogEntry
            {
                TransactionId = request.TransactionId,
                TransactionTime = ReadTransactionTime(request) ?? startedAt,
                ApiName = attribute.ApiName,
                RequestUrl = $"{context.Request.PathBase}{context.Request.Path}{context.Request.QueryString}",
                RequestMethod = context.Request.Method,
                RequestJson = requestBody,
                ResponseJson = responseBody,
                Status = responseResult.Status,
                Message = responseResult.Message,
                StartTime = startedAt,
                EndTime = startedAt.Add(elapsed),
                DurationMilliseconds = Math.Max(0, (long)Math.Round(elapsed.TotalMilliseconds)),
                OperatorId = ReadStringProperty(request, "OperatorId")
                    ?? ReadStringProperty(request, "EmployeeId")
            };

            await _writer.WriteAsync(entry, CancellationToken.None);
        }
        catch (Exception exception)
        {
            _logger.LogError(
                exception,
                "[TRANSACTION_LOG_WRITE_FAILED] Api={ApiName} TransactionId={TransactionId} TraceId={TraceId}",
                attribute.ApiName,
                request.TransactionId,
                context.TraceIdentifier);
        }
    }

    private static TransactionResponseResult ReadResponseResult(string? responseBody, int httpStatusCode)
    {
        var status = httpStatusCode is >= 200 and < 300 ? 1 : 0;
        var message = $"HTTP {httpStatusCode}";

        if (string.IsNullOrWhiteSpace(responseBody) || responseBody[0] != '{')
        {
            return new TransactionResponseResult(status, message);
        }

        try
        {
            using var document = JsonDocument.Parse(responseBody);
            var root = document.RootElement;

            if (TryGetProperty(root, "Status", out var statusElement)
                && statusElement.TryGetInt32(out var responseStatus))
            {
                status = responseStatus;
            }

            if (TryGetProperty(root, "ReturnMessage", out var messageElement)
                && messageElement.ValueKind == JsonValueKind.String)
            {
                message = messageElement.GetString() ?? message;
            }
        }
        catch (JsonException)
        {
            // Keep the captured body even when result fields cannot be parsed.
        }

        return new TransactionResponseResult(status, message);
    }

    private static bool TryGetProperty(JsonElement element, string propertyName, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static DateTime? ReadTransactionTime(ITransactionRequest request)
    {
        var value = request.GetType()
            .GetProperty("TransactionTime")?
            .GetValue(request);

        return value is DateTime transactionTime && transactionTime != default
            ? transactionTime
            : null;
    }

    private static string? ReadStringProperty(ITransactionRequest request, string propertyName)
    {
        return request.GetType()
            .GetProperty(propertyName)?
            .GetValue(request) as string;
    }

    private sealed class TransactionResponseResult
    {
        public TransactionResponseResult(int status, string message)
        {
            Status = status;
            Message = message;
        }

        public int Status { get; }

        public string Message { get; }
    }
}
