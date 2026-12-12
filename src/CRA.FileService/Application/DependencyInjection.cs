using CRA.Shared.Kernel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CRA.FileService.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddFileApplication(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSharedKernel(typeof(AssemblyReference).Assembly);
        services.TryAddSingleton(TimeProvider.System);
        return services;
    }
}
