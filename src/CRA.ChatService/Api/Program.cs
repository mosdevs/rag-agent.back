using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using CRA.ChatService.Api.Authentication;
using CRA.ChatService.Api.Hubs;
using CRA.ChatService.Api.Health;
using CRA.ChatService.Application;
using CRA.ChatService.Application.Interfaces;
using CRA.ChatService.Infrastructure;
using CRA.ChatService.Infrastructure.Rag;
using CRA.Shared.Messaging;
using CRA.Shared.Observability;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args.Where(argument => argument != "--rebuild-chat-projections").ToArray());
builder.Services.AddChatApplication();
builder.Services.AddChatInfrastructure(builder.Configuration);
builder.Services.AddSharedMessaging(builder.Configuration, CRA.ChatService.Infrastructure.DependencyInjection.ConfigureChatConsumers);
builder.Services.AddSharedObservability(builder.Configuration, "CRA.ChatService");
builder.Services.AddChatAuthentication(builder.Configuration);
builder.Services.AddAuthorization();
builder.Services.AddHealthChecks().AddCheck<ChatReadiness>("chat-storage", tags: ["ready"]);
builder.Services.AddSignalR(options =>
{
    options.EnableDetailedErrors = false;
    options.MaximumReceiveMessageSize = 64 * 1024;
    // A long-running SendMessage must leave room for JoinSession, LeaveSession and typing.
    // MongoDB still enforces the generation lease across connections.
    options.MaximumParallelInvocationsPerClient = 3;
});
builder.Services.AddScoped<IChatHubContext, SignalRChatHubContext>();
var ragMode = builder.Configuration["Chat:Rag:Mode"] ?? "Python";
if (ragMode == "Python")
{
    builder.Services.AddOptions<PythonRagOptions>().Bind(builder.Configuration.GetSection("Chat:Rag:Python"))
        .Validate(PythonRagOptions.IsValid, "Configure absolute Python paths, a trusted File origin and a 30–300 second generation timeout.").ValidateOnStart();
    builder.Services.AddSingleton<PythonRagProcessLimiter>();
    builder.Services.AddHttpClient<FileAttachmentReader>((services, client) =>
    {
        client.BaseAddress = new Uri(services.GetRequiredService<IOptions<PythonRagOptions>>().Value.FileServiceBaseUrl);
        client.Timeout = TimeSpan.FromSeconds(20);
    }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
    builder.Services.AddScoped<PythonRagClient>();
    builder.Services.AddScoped<IRagClient>(services => services.GetRequiredService<PythonRagClient>());
    builder.Services.AddSingleton<PythonRagReadiness>();
    builder.Services.AddHealthChecks().AddCheck<PythonRagReadiness>("python-rag", tags: ["ready"]);
}
else if (ragMode == "Http")
{
    builder.Services.AddOptions<RagClientOptions>().Bind(builder.Configuration.GetSection("Chat:Rag"))
        .Validate(RagClientOptions.IsValid, "Chat:Rag:BaseUrl must be HTTPS (or loopback HTTP), with root path and no credentials.").ValidateOnStart();
    builder.Services.AddHttpClient<IRagClient, RagHttpClient>((services, client) =>
    {
        client.BaseAddress = new Uri(services.GetRequiredService<IOptions<RagClientOptions>>().Value.BaseUrl);
        client.Timeout = TimeSpan.FromMinutes(2);
    }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
}
else throw new InvalidOperationException("Chat:Rag:Mode must be Python or Http.");
builder.Services.AddSharedApi();
builder.Services.AddControllers().AddJsonOptions(options => options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.Configure<ApiBehaviorOptions>(options => options.InvalidModelStateResponseFactory = context =>
    new BadRequestObjectResult(new ValidationProblemDetails(new Dictionary<string, string[]> { ["request"] = ["The request is invalid."] })
    {
        Status = 400,
        Title = "Invalid request",
        Extensions = { ["traceId"] = context.HttpContext.TraceIdentifier, ["correlationId"] = context.HttpContext.TraceIdentifier }
    }));
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new() { Title = "CRA Chat Service", Version = "v1" });
    options.AddSecurityDefinition("Bearer", new() { Type = Microsoft.OpenApi.Models.SecuritySchemeType.Http, Scheme = "bearer", BearerFormat = "JWT" });
    options.AddSecurityRequirement(new() { [new() { Reference = new() { Type = Microsoft.OpenApi.Models.ReferenceType.SecurityScheme, Id = "Bearer" } }] = [] });
    var xml = Path.Combine(AppContext.BaseDirectory, "CRA.ChatService.Api.xml");
    if (File.Exists(xml)) options.IncludeXmlComments(xml);
});
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = 429;
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
        RateLimitPartition.GetTokenBucketLimiter(context.User.FindFirst("sub")?.Value ?? context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new TokenBucketRateLimiterOptions { TokenLimit = 120, TokensPerPeriod = 60, ReplenishmentPeriod = TimeSpan.FromMinutes(1), AutoReplenishment = true, QueueLimit = 0 }));
});
var origins = builder.Configuration.GetSection("Chat:AllowedOrigins").Get<string[]>() ?? [];
builder.Services.AddCors(options => options.AddPolicy("chat", policy =>
{
    if (origins.Length > 0) policy.WithOrigins(origins).WithMethods("GET", "POST", "PUT", "DELETE")
        .WithHeaders("Authorization", "Content-Type", "X-Correlation-ID", "X-SignalR-User-Agent")
        .WithExposedHeaders("X-Correlation-ID", "Retry-After").AllowCredentials();
}));
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 64 * 1024);
// Hub query credentials must not appear in request logs or automatic URL spans.
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);

var app = builder.Build();
if (args.Contains("--rebuild-chat-projections", StringComparer.Ordinal))
{
    var scope = app.Services.CreateAsyncScope();
    await using var scopeLifetime = scope.ConfigureAwait(false);
    await scope.ServiceProvider.GetRequiredService<CRA.ChatService.Infrastructure.Persistence.ChatMongoStore>()
        .InitializeAsync(CancellationToken.None).ConfigureAwait(false);
    await scope.ServiceProvider.GetRequiredService<CRA.ChatService.Infrastructure.Persistence.ChatProjectionUpdater>()
        .RebuildAsync(CancellationToken.None).ConfigureAwait(false);
    return;
}
app.UseSharedApi();
if (!app.Environment.IsDevelopment()) app.UseHsts();
app.UseWhen(context => context.Request.Path != "/live" && context.Request.Path != "/ready", branch => branch.UseHttpsRedirection());
app.UseRouting();
app.UseCors("chat");
// WebSockets bypass browser CORS, so check the configured Origin explicitly as well.
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/hubs/chat") && context.Request.Headers.Origin.Count > 0 &&
        !origins.Contains(context.Request.Headers.Origin.ToString(), StringComparer.Ordinal))
    {
        context.Response.StatusCode = 403;
        return;
    }
    await next(context).ConfigureAwait(false);
});
app.UseAuthentication();
app.UseRateLimiter();
app.UseAuthorization();
if (app.Environment.IsDevelopment()) { app.UseSwagger(); app.UseSwaggerUI(); }
app.MapControllers();
app.MapHub<ChatHub>("/hubs/chat", options => options.CloseOnAuthenticationExpiration = true);
app.MapHealthChecks("/live", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/ready", new HealthCheckOptions { Predicate = registration => registration.Tags.Contains("ready") });
app.Run();

public partial class Program;
