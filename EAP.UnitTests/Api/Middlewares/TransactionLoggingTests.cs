using System.Text;
using System.Text.Json;
using EAP.Api.Controllers;
using EAP.Api.Logging;
using EAP.Api.Middlewares;
using EAP.Application.Interfaces;
using EAP.Application.Transactions;
using EAP.Models.Requests.Production;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging.Abstractions;

namespace EAP.UnitTests.Api.Middlewares;

public sealed class TransactionLoggingTests
{
    [Fact]
    public async Task InvokeAsync_RecordedEndpoint_WritesFinalRequestAndResponse()
    {
        var request = new TrackInRequest
        {
            TransactionId = "transaction-1",
            TransactionTime = new DateTime(2026, 12, 25, 8, 30, 0),
            EquipmentId = "equipment-1",
            RecipeName = "recipe-1",
            EmployeeId = "operator-1"
        };
        var attribute = new RecordTransactionAttribute("TrackIn");
        var context = CreateHttpContext(request, attribute);
        CaptureActionRequest(context, request, attribute);
        var writer = new RecordingTransactionLogWriter();
        var middleware = new HttpPayloadLoggingMiddleware(
            WriteSuccessfulResponseAsync,
            NullLoggerFactory.Instance);

        await middleware.InvokeAsync(context, new HttpPayloadSanitizer(), CreateRecorder(writer));

        Assert.NotNull(writer.Entry);
        Assert.Equal("transaction-1", writer.Entry.TransactionId);
        Assert.Equal("TrackIn", writer.Entry.ApiName);
        Assert.Equal("/fis/Production/TrackIn", writer.Entry.RequestUrl);
        Assert.Equal("operator-1", writer.Entry.OperatorId);
        Assert.Equal(1, writer.Entry.Status);
        Assert.Equal("TrackIn succeeded.", writer.Entry.Message);
        Assert.Contains("\"TransactionId\":\"transaction-1\"", writer.Entry.RequestJson);
        Assert.Contains("\"Status\":1", writer.Entry.ResponseJson);
    }

    [Fact]
    public async Task InvokeAsync_UnmarkedEndpoint_DoesNotWriteTransactionLog()
    {
        var request = new TrackInRequest
        {
            TransactionId = "transaction-2",
            EquipmentId = "equipment-1",
            RecipeName = "recipe-1"
        };
        var context = CreateHttpContext(request, attribute: null);
        var writer = new RecordingTransactionLogWriter();
        var middleware = new HttpPayloadLoggingMiddleware(
            WriteSuccessfulResponseAsync,
            NullLoggerFactory.Instance);

        await middleware.InvokeAsync(context, new HttpPayloadSanitizer(), CreateRecorder(writer));

        Assert.Null(writer.Entry);
    }

    [Fact]
    public void ProductionTransactionEndpoints_AreExplicitlyMarked()
    {
        var actualApiNames = typeof(ProductionController)
            .GetMethods()
            .Select(method => method
                .GetCustomAttributes(typeof(RecordTransactionAttribute), inherit: true)
                .OfType<RecordTransactionAttribute>()
                .FirstOrDefault()?.ApiName)
            .Where(apiName => apiName is not null)
            .OrderBy(apiName => apiName)
            .ToArray();

        var expectedApiNames = new[] { "TrackIn", "TrackOut" };

        Assert.Equal(expectedApiNames.OrderBy(apiName => apiName), actualApiNames);
    }

    private static DefaultHttpContext CreateHttpContext(TrackInRequest request, RecordTransactionAttribute? attribute)
    {
        var context = new DefaultHttpContext();
        var requestJson = JsonSerializer.Serialize(request);
        var requestBytes = Encoding.UTF8.GetBytes(requestJson);

        context.Request.Method = HttpMethods.Post;
        context.Request.Path = "/fis/Production/TrackIn";
        context.Request.ContentType = "application/json";
        context.Request.ContentLength = requestBytes.Length;
        context.Request.Body = new MemoryStream(requestBytes);
        context.Response.Body = new MemoryStream();

        if (attribute is not null)
        {
            context.SetEndpoint(new Endpoint(
                requestDelegate: null,
                new EndpointMetadataCollection(attribute),
                "TrackIn"));
        }

        return context;
    }

    private static void CaptureActionRequest(HttpContext httpContext, TrackInRequest request, RecordTransactionAttribute attribute)
    {
        var actionContext = new ActionContext(httpContext, new RouteData(), new ActionDescriptor());
        var filterContext = new ActionExecutingContext(
            actionContext,
            new List<IFilterMetadata>(),
            new Dictionary<string, object?> { ["request"] = request },
            new object());

        attribute.OnActionExecuting(filterContext);
    }

    private static async Task WriteSuccessfulResponseAsync(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(
            "{\"Status\":1,\"ReturnMessage\":\"TrackIn succeeded.\",\"Data\":null}");
    }

    private static TransactionLogRecorder CreateRecorder(ITransactionLogWriter writer)
    {
        return new TransactionLogRecorder(writer, NullLogger<TransactionLogRecorder>.Instance);
    }

    private sealed class RecordingTransactionLogWriter : ITransactionLogWriter
    {
        public TransactionLogEntry? Entry { get; private set; }

        public Task WriteAsync(TransactionLogEntry entry, CancellationToken cancellationToken)
        {
            Entry = entry;
            return Task.CompletedTask;
        }
    }
}
