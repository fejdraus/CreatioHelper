using System.Diagnostics;
using CreatioHelper.Application.Interfaces;
using CreatioHelper.Domain.Entities;
using CreatioHelper.Shared.Utils;

namespace CreatioHelper.Infrastructure.Services.Iis;

public sealed class AppCmdIisReader : IIisConfigurationReader
{
    private static readonly string AppCmdPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.System),
        "inetsrv",
        "appcmd.exe");

    public bool IsAvailable() => OperatingSystem.IsWindows() && File.Exists(AppCmdPath);

    public async Task<IReadOnlyList<IisSite>> ReadSitesAsync(CancellationToken cancellationToken = default)
    {
        if (!IsAvailable())
        {
            throw new InvalidOperationException($"IIS is not installed on this computer: {AppCmdPath} is missing.");
        }

        var sites = await RunAsync("list site /xml", cancellationToken).ConfigureAwait(false);
        var applications = await RunAsync("list app /xml", cancellationToken).ConfigureAwait(false);
        var directories = await RunAsync("list vdir /xml", cancellationToken).ConfigureAwait(false);

        return AppCmdOutputParser.Parse(sites, applications, directories);
    }

    public Task<string> ReadSiteStateAsync(string siteName, CancellationToken cancellationToken = default) =>
        ReadStateAsync("site", siteName, cancellationToken);

    public Task<string> ReadAppPoolStateAsync(string poolName, CancellationToken cancellationToken = default) =>
        ReadStateAsync("apppool", poolName, cancellationToken);

    private async Task<string> ReadStateAsync(string kind, string name, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(name) || !IsAvailable())
        {
            return string.Empty;
        }

        var output = await RunAsync($"list {kind} \"{name}\" /text:state", cancellationToken).ConfigureAwait(false);
        return output.Trim();
    }

    private static async Task<string> RunAsync(string arguments, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = AppCmdPath,
            Arguments = arguments
        };

        var result = await ShellRunner.RunAsync(startInfo, cancellationToken).ConfigureAwait(false);
        if (result is null)
        {
            throw new InvalidOperationException($"Could not start {AppCmdPath}.");
        }

        if (result.ExitCode != 0)
        {
            var reason = string.IsNullOrWhiteSpace(result.Error) ? result.Output.Trim() : result.Error.Trim();
            throw new InvalidOperationException($"appcmd {arguments} failed: {reason}");
        }

        return result.Output;
    }
}
