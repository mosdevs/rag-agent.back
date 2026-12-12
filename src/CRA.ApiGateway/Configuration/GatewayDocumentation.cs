namespace CRA.ApiGateway.Configuration;

internal static class GatewayDocumentation
{
    // Only exact document GETs are published. Upstream Swagger middleware must
    // also be enabled in Development; private service APIs remain excluded.
    public static void AddGatewayDocumentationRoutes(this ConfigurationManager configuration)
    {
        var settings = new Dictionary<string, string?>();
        foreach (var service in new[] { "auth", "chat", "files" })
        {
            var prefix = $"ReverseProxy:Routes:docs-{service}";
            settings[$"{prefix}:ClusterId"] = service;
            settings[$"{prefix}:AuthorizationPolicy"] = "anonymous";
            settings[$"{prefix}:RateLimiterPolicy"] = "anonymous";
            settings[$"{prefix}:Match:Path"] = $"/docs/{service}/openapi.json";
            settings[$"{prefix}:Match:Methods:0"] = "GET";
            settings[$"{prefix}:Transforms:0:PathSet"] = service == "files"
                ? "/swagger/public-v1/swagger.json" : "/swagger/v1/swagger.json";
        }
        configuration.AddInMemoryCollection(settings);
    }
}
