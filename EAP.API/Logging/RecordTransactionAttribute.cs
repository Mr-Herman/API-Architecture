using EAP.Models.Common;
using Microsoft.AspNetCore.Mvc.Filters;

namespace EAP.Api.Logging;

[AttributeUsage(AttributeTargets.Method)]
public sealed class RecordTransactionAttribute : ActionFilterAttribute
{
    internal const string RequestItemKey = "EAP.TransactionRequest";

    public RecordTransactionAttribute(string apiName)
    {
        if (string.IsNullOrWhiteSpace(apiName))
        {
            throw new ArgumentException("API name is required.", nameof(apiName));
        }

        ApiName = apiName;
    }

    public string ApiName { get; }

    public override void OnActionExecuting(ActionExecutingContext context)
    {
        var request = context.ActionArguments.Values
            .OfType<ITransactionRequest>()
            .FirstOrDefault();

        if (request is not null)
        {
            context.HttpContext.Items[RequestItemKey] = request;
        }
    }
}
