using CreatioHelper.Application.Operations;
using Microsoft.Extensions.DependencyInjection;

// Provides registration helpers for application layer services

namespace CreatioHelper.Application.Extensions;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        services.AddTransient<IDeploymentOrchestrator, DeploymentOrchestrator>();
        return services;
    }
}
