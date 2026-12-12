using CRA.Shared.Kernel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CRA.ChatService.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddChatApplication(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSharedKernel(AssemblyReference.Assembly);
        services.TryAddSingleton(TimeProvider.System);
        return services;
    }
}
