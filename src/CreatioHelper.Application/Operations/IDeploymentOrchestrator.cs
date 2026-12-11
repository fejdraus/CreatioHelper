using CreatioHelper.Domain.Entities;

namespace CreatioHelper.Application.Operations;

public interface IDeploymentOrchestrator
{
    Task<DeploymentResult> RunAsync(
        DeploymentOptions options,
        IDeploymentUiCallbacks? ui = null,
        CancellationToken cancellationToken = default);

    Task<DeploymentResult> RestoreConfigurationAsync(
        RestoreConfigurationOptions options,
        IDeploymentUiCallbacks? ui = null,
        CancellationToken cancellationToken = default);

    Task StartAllIisAsync(IEnumerable<ServerInfo> servers, CancellationToken cancellationToken = default);
    Task StopAllIisAsync(IEnumerable<ServerInfo> servers, CancellationToken cancellationToken = default);

    Task<bool> StopLocalServerAsync(ServerInfo localServer, string sitePath, string? serviceName, CancellationToken cancellationToken = default);

    Task RestartLocalServerAsync(ServerInfo localServer, string sitePath, string? serviceName, CancellationToken cancellationToken = default);

    Task RestartAllIisAsync(IEnumerable<ServerInfo> servers, IDeploymentUiCallbacks? ui = null, CancellationToken cancellationToken = default);

    Task SetAppPoolStateAsync(ServerInfo server, bool start, CancellationToken cancellationToken = default);

    Task SetWebsiteStateAsync(ServerInfo server, bool start, CancellationToken cancellationToken = default);
}
