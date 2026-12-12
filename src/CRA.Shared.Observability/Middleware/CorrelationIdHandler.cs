using Microsoft.AspNetCore.Http;

namespace CRA.Shared.Observability.Middleware;

/// <summary>Propagates request correlation without forwarding arbitrary request headers.</summary>
internal sealed class CorrelationIdHandler(IHttpContextAccessor accessor) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var context = accessor.HttpContext;
        if (context is not null && CorrelationIdMiddleware.IsValid(context.TraceIdentifier))
        {
            request.Headers.Remove(CorrelationIdMiddleware.HeaderName);
            request.Headers.Add(CorrelationIdMiddleware.HeaderName, context.TraceIdentifier);
        }
        return base.SendAsync(request, cancellationToken);
    }
}
