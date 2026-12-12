namespace CRA.ApiGateway.Configuration;

public sealed class GatewayOptions
{
    public string[] AllowedOrigins { get; set; } = [];
    public GatewayRateLimitOptions RateLimiting { get; set; } = new();

    public static bool IsValid(GatewayOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.AllowedOrigins.All(origin => Uri.TryCreate(origin, UriKind.Absolute, out var uri) &&
            uri.Scheme is "https" or "http" && string.IsNullOrEmpty(uri.UserInfo) &&
            uri.AbsolutePath == "/" && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment) &&
            origin == uri.GetLeftPart(UriPartial.Authority)) &&
            options.RateLimiting.PermitLimit is >= 1 and <= 10000 &&
            options.RateLimiting.AnonymousPermitLimit is >= 1 and <= 1000 &&
            options.RateLimiting.WindowSeconds is >= 1 and <= 3600;
    }
}

public sealed class GatewayRateLimitOptions
{
    public int PermitLimit { get; set; } = 60;
    public int AnonymousPermitLimit { get; set; } = 10;
    public int WindowSeconds { get; set; } = 60;
}
