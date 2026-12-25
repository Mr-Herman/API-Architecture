using EAP.Api.Logging;

namespace EAP.Api.Extensions;

public static class TransactionLoggingExtensions
{
    public static IServiceCollection AddApiTransactionLogging(this IServiceCollection services)
    {
        services.AddScoped<TransactionLogRecorder>();
        return services;
    }
}
