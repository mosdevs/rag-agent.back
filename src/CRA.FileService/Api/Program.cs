using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using CRA.FileService.Api.Authentication;
using CRA.FileService.Api.Controllers;
using CRA.FileService.Application;
using CRA.FileService.Infrastructure;
using CRA.Shared.Messaging;
using CRA.Shared.Observability;
using Microsoft.AspNetCore.Mvc;

if (args.Length > 0 && args[0] == "--extract-file")
{
    Environment.ExitCode = await CRA.FileService.Infrastructure.Extraction.FileExtractionProcess.RunAsync(args).ConfigureAwait(false);
    return;
}

var builder = WebApplication.CreateBuilder(args);
builder.Services.PostConfigure<CRA.FileService.Infrastructure.Extraction.DocumentExtractionOptions>(options =>
    options.WorkerAssemblyPath = typeof(Program).Assembly.Location);
builder.Services.AddFileApplication();
builder.Services.AddFileInfrastructure(builder.Configuration);
builder.Services.AddSharedMessaging(builder.Configuration, CRA.FileService.Infrastructure.DependencyInjection.ConfigureFileConsumers);
builder.Services.AddSharedObservability(builder.Configuration, "CRA.FileService");
builder.Services.AddFileAuthentication(builder.Configuration);
builder.Services.AddHealthChecks().AddCheck<CRA.FileService.Api.Health.FileReadiness>("file-storage", tags: ["ready"]);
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
    options.SwaggerDoc("public-v1", new() { Title = "CRA File Service public API", Version = "v1" });
    options.DocInclusionPredicate((document, description) => document != "public-v1" ||
        !(description.RelativePath ?? string.Empty).StartsWith("api/files/internal/", StringComparison.OrdinalIgnoreCase));
    options.SwaggerDoc("v1", new() { Title = "CRA File Service", Version = "v1" });
    options.AddSecurityDefinition("Bearer", new() { Type = Microsoft.OpenApi.Models.SecuritySchemeType.Http, Scheme = "bearer", BearerFormat = "JWT" });
    options.AddSecurityRequirement(new() { [new() { Reference = new() { Type = Microsoft.OpenApi.Models.ReferenceType.SecurityScheme, Id = "Bearer" } }] = [] });
    var xml = Path.Combine(AppContext.BaseDirectory, "CRA.FileService.Api.xml");
    if (System.IO.File.Exists(xml)) options.IncludeXmlComments(xml);
});
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = 429;
    options.GlobalLimiter = PartitionedRateLimiter.CreateChained(
        PartitionedRateLimiter.Create<HttpContext, string>(_ => RateLimitPartition.GetConcurrencyLimiter("file-server",
            _ => new ConcurrencyLimiterOptions { PermitLimit = 8, QueueLimit = 0 })),
        PartitionedRateLimiter.Create<HttpContext, string>(context =>
            RateLimitPartition.GetTokenBucketLimiter(context.User.FindFirst("sub")?.Value ?? context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new TokenBucketRateLimiterOptions { TokenLimit = 60, TokensPerPeriod = 30, ReplenishmentPeriod = TimeSpan.FromMinutes(1), AutoReplenishment = true, QueueLimit = 0 })));
});
var origins = builder.Configuration.GetSection("File:AllowedOrigins").Get<string[]>() ?? [];
builder.Services.AddCors(options => options.AddPolicy("files", policy =>
{
    if (origins.Length > 0) policy.WithOrigins(origins).WithMethods("GET", "POST", "DELETE")
        .WithHeaders("Authorization", "Content-Type", "X-Correlation-ID").WithExposedHeaders("X-Correlation-ID", "Retry-After");
}));
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = FilesController.MaximumRequestBytes);
// File names, resource queries and credentials are excluded from routine request URL logging.
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
var app = builder.Build();
app.UseSharedApi();
if (!app.Environment.IsDevelopment()) app.UseHsts();
app.UseWhen(context => context.Request.Path != "/live" && context.Request.Path != "/ready", branch => branch.UseHttpsRedirection());
app.UseRouting();
app.UseCors("files");
app.UseAuthentication();
app.UseRateLimiter();
app.UseAuthorization();
if (app.Environment.IsDevelopment()) { app.UseSwagger(); app.UseSwaggerUI(); }
app.MapControllers();
app.MapHealthChecks("/live", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/ready", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions { Predicate = registration => registration.Tags.Contains("ready") });
app.Run();

public partial class Program;
