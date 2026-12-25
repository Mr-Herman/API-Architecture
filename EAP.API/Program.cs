using EAP.Api.Extensions;
using EAP.Api.Middlewares;
using EAP.Application;
using EAP.Infrastructure;
using EAP.DataAccess;
using EAP.Api.RateLimiting;
using NLog.Web;

var builder = WebApplication.CreateBuilder(args);

builder.AddSecuritySecrets();

var requireToken = builder.Configuration.GetValue<bool>("Security:RequireToken");
var authenticationRequired = !builder.Environment.IsDevelopment() || requireToken;

builder.Logging.ClearProviders();
builder.Host.UseNLog();

builder.Services.AddApiControllers();
builder.Services.AddApiLocalization();
builder.Services.AddApiDocumentation(authenticationRequired);
builder.Services.AddApiAuthentication(builder.Configuration, authenticationRequired);
builder.Services.AddApiRateLimiting(builder.Configuration);
builder.Services.AddApiLogViewer(builder.Configuration);
builder.Services.AddApiTransactionLogging();
builder.Services.AddApiHealthChecks(builder.Configuration);
builder.Services.AddApiConfigurationValidation(builder.Configuration, builder.Environment.ContentRootPath);
builder.Services.AddExternalHttpApiClient();
builder.Services.AddApplicationServices();
builder.Services.AddInfrastructureServices();
builder.Services.AddInfrastructureDataServices();

var app = builder.Build();

app.UseMiddleware<TraceIdMiddleware>();
app.UseMiddleware<RequestLoggingMiddleware>();
app.UseMiddleware<HttpPayloadLoggingMiddleware>();
app.UseMiddleware<GlobalExceptionMiddleware>();
app.UseRequestLocalization();
app.UseMiddleware<SecurityHeaderMiddleware>();
app.UseMiddleware<JwtUnauthorizedMiddleware>();

if (!app.Environment.IsDevelopment())
{
    app.UseHsts();
    app.UseHttpsRedirection();
}

app.UseApiStaticFiles();
app.UseApiDocumentation();

app.UseAuthentication();
app.UseMiddleware<EapClientRequestProtectionMiddleware>();
app.UseRateLimiter();
app.UseAuthorization();

app.MapApiHealthEndpoints();
app.MapControllers();

app.Run();

public partial class Program { }
