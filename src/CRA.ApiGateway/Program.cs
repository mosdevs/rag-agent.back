using CRA.ApiGateway.Authentication;
using CRA.ApiGateway.Configuration;
using CRA.ApiGateway.Health;
using CRA.ApiGateway.RateLimiting;
using CRA.Shared.Observability;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Yarp.ReverseProxy.Transforms;

var builder = WebApplication.CreateBuilder(args);
if (builder.Environment.IsDevelopment())
    builder.Configuration.AddGatewayDocumentationRoutes();
builder.Services.AddSharedApi();
builder.Services.AddSharedObservability(builder.Configuration, "CRA.ApiGateway");
builder.Services.AddOptions<GatewayOptions>().Bind(builder.Configuration.GetSection("Gateway"))
    .Validate(GatewayOptions.IsValid, "Configure explicit frontend origins and bounded gateway rate limits.").ValidateOnStart();
builder.Services.AddGatewayAuthentication(builder.Configuration);
builder.Services.AddGatewayRateLimiting();
builder.Services.AddCors(options => options.AddPolicy("frontend", policy =>
{
    var origins = builder.Configuration.GetSection("Gateway:AllowedOrigins").Get<string[]>() ?? [];
    if (origins.Length > 0)
        policy.WithOrigins(origins).WithMethods("GET", "POST", "PUT", "PATCH", "DELETE", "OPTIONS")
            .WithHeaders("Authorization", "Content-Type", "X-Correlation-ID", "X-SignalR-User-Agent", "X-Requested-With")
            .WithExposedHeaders("X-Correlation-ID", "Retry-After").AllowCredentials();
}));
builder.Services.AddReverseProxy()
    .LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"))
    .AddTransforms(transforms => transforms.AddRequestTransform(context =>
    {
        context.ProxyRequest.Headers.Remove("X-Correlation-ID");
        context.ProxyRequest.Headers.TryAddWithoutValidation("X-Correlation-ID", context.HttpContext.TraceIdentifier);
        // A validated browser transport credential travels upstream in a header.
        if (context.HttpContext.Items.TryGetValue(GatewayAuthentication.QueryTokenKey, out var token) && token is string credential)
        {
            context.ProxyRequest.Headers.Authorization = new("Bearer", credential);
        }
        // Query credentials have no application meaning and must never reach downstream URLs.
        context.Query.Collection.Remove("access_token");
        context.ProxyRequest.Headers.Remove("X-User-ID");
        return ValueTask.CompletedTask;
    }));
builder.Services.AddHttpClient("gateway-health", client => client.Timeout = TimeSpan.FromSeconds(20))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
builder.Services.AddHealthChecks().AddCheck<GatewayReadiness>("downstream-services", tags: ["ready"]);
// Diagnostic URLs can contain SignalR credentials; application logs omit request URLs.
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
builder.Logging.AddFilter("Yarp.ReverseProxy", LogLevel.Warning);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 51 * 1024 * 1024);

var app = builder.Build();
app.UseSharedApi();
if (!app.Environment.IsDevelopment()) app.UseHsts();
app.UseWhen(context => context.Request.Path != "/live" && context.Request.Path != "/ready", branch => branch.UseHttpsRedirection());
app.UseRouting();
app.UseCors("frontend");
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api/files/internal"))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }
    if (context.Request.Path.StartsWithSegments("/hubs/chat") && context.Request.Headers.Origin.Count > 0 &&
        !context.RequestServices.GetRequiredService<IOptions<GatewayOptions>>().Value.AllowedOrigins
            .Contains(context.Request.Headers.Origin.ToString(), StringComparer.Ordinal))
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }
    await next(context).ConfigureAwait(false);
});
app.UseWebSockets();
app.UseAuthentication();
app.UseRateLimiter();
app.UseAuthorization();
if (app.Environment.IsDevelopment())
{
    app.UseSwaggerUI(options =>
    {
        options.SwaggerEndpoint("/docs/auth/openapi.json", "Auth v1");
        options.SwaggerEndpoint("/docs/chat/openapi.json", "Chat v1");
        options.SwaggerEndpoint("/docs/files/openapi.json", "Files v1");
    });
}
app.MapHealthChecks("/live", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/ready", new HealthCheckOptions { Predicate = registration => registration.Tags.Contains("ready") });
app.MapReverseProxy();
app.Run();

public partial class Program;
