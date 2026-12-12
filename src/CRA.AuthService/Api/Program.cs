using System.Text.Json.Serialization;
using CRA.AuthService.Api.Authentication;
using CRA.AuthService.Api.Middleware;
using CRA.AuthService.Api.RateLimiting;
using CRA.AuthService.Application;
using CRA.AuthService.Infrastructure;
using CRA.Shared.Messaging;
using CRA.Shared.Observability;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.OpenApi.Models;

var builder = WebApplication.CreateBuilder(args);

// Support the provider's environment variable names without storing credentials in source.
builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
{
    ["Auth:Sms:ApiKey"] = builder.Configuration["SMS_IR_API_KEY"] ?? builder.Configuration["Auth:Sms:ApiKey"],
    ["Auth:Sms:TemplateId"] = builder.Configuration["SMS_IR_TEMPLATE_ID"] ?? builder.Configuration["Auth:Sms:TemplateId"],
    ["Auth:Sms:BaseUrl"] = builder.Configuration["SMS_IR_BASE_URL"] ?? builder.Configuration["Auth:Sms:BaseUrl"]
});
builder.Services.AddAuthApplication();
builder.Services.AddAuthInfrastructure(builder.Configuration);
builder.Services.AddSharedMessaging(builder.Configuration);
builder.Services.AddSharedObservability(builder.Configuration, "CRA.AuthService");
builder.Services.AddAuthBearerAuthentication();
builder.Services.AddAuthRateLimiting();
builder.Services.AddAuthorization();
builder.Services.AddProblemDetails(options => options.CustomizeProblemDetails = context =>
    context.ProblemDetails.Extensions["traceId"] = context.HttpContext.TraceIdentifier);
builder.Services.AddExceptionHandler<AuthExceptionHandler>();
builder.Services.AddControllers()
    .AddJsonOptions(options => options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.Configure<ApiBehaviorOptions>(options =>
{
    options.InvalidModelStateResponseFactory = context => new BadRequestObjectResult(new ValidationProblemDetails(
        new Dictionary<string, string[]> { ["request"] = ["The request body is invalid."] })
    {
        Status = StatusCodes.Status400BadRequest,
        Title = "Invalid request",
        Extensions = { ["traceId"] = context.HttpContext.TraceIdentifier }
    });
});
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo { Title = "CRA Auth Service", Version = "v1" });
    options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        Description = "RS256 access token returned by OTP verification or refresh."
    });
    options.OperationFilter<BearerSecurityOperationFilter>();
    var xmlPath = Path.Combine(AppContext.BaseDirectory, "CRA.AuthService.Api.xml");
    if (File.Exists(xmlPath))
    {
        options.IncludeXmlComments(xmlPath);
    }
});
builder.Services.AddHealthChecks().AddNpgSql(
    services => services.GetRequiredService<IConfiguration>().GetConnectionString("AuthDatabase")
        ?? throw new InvalidOperationException("ConnectionStrings:AuthDatabase is required."),
    name: "auth-postgres", tags: ["ready"]);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 16 * 1024);

var app = builder.Build();

app.UseExceptionHandler();
app.UseStatusCodePages();
if (!app.Environment.IsDevelopment())
{
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseRouting();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.MapControllers();
app.MapHealthChecks("/live", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/ready", new HealthCheckOptions { Predicate = registration => registration.Tags.Contains("ready") });

app.Run();

// Exposes the real entry point to the API's in-process integration harness.
public partial class Program;
