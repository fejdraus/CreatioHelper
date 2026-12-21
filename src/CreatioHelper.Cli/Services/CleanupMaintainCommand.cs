using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CreatioHelper.Application.Interfaces;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Shared.Interfaces;

namespace CreatioHelper.Cli.Services;

public static class CleanupMaintainCommand
{
    public static async Task<int> RunAsync(
        ICleanupExecutor executor,
        ICleanupDecisionStore decisionStore,
        IOutputWriter output,
        string? sitePath,
        string? connectionString,
        string? afterRunText,
        string? brokerText,
        CancellationToken cancellationToken)
    {
        string? resolved = connectionString;
        if (string.IsNullOrWhiteSpace(resolved) && !string.IsNullOrWhiteSpace(sitePath))
        {
            var configPath = Path.Combine(sitePath, "ConnectionStrings.config");
            if (!File.Exists(configPath))
            {
                output.WriteLine($"[ERROR] ConnectionStrings.config not found at '{configPath}'.");
                return 2;
            }

            resolved = CleanupRunCommand.ReadDbConnectionString(configPath);
        }

        if (string.IsNullOrWhiteSpace(resolved))
        {
            output.WriteLine("[ERROR] Provide --site <path> or --connection <connection string>.");
            return 2;
        }

        var stored = await decisionStore.LoadAsync(resolved, cancellationToken);
        if (CleanupMaintenanceArgs.Resolve(afterRunText, brokerText, stored.Options, output) is not { } choices)
        {
            return 2;
        }

        var (afterRun, broker) = choices;
        if (afterRun == CleanupAfterRun.Nothing)
        {
            output.WriteLine($"[ERROR] Nothing to run: pass --after-run with one of {string.Join(", ", CleanupMaintenanceChoices.AfterRunValues)}.");
            return 2;
        }

        output.WriteLine($"Running the steps after the cleanup: {CleanupMaintenanceChoices.NameOf(afterRun)}, Service Broker: {CleanupMaintenanceChoices.NameOf(broker)}");
        var result = await executor.MaintainAsync(resolved, afterRun, broker, line => output.WriteLine($"  {DateTime.Now:HH:mm:ss} {line}"), cancellationToken);
        output.WriteLine($"Steps after the cleanup: {result.Status}");
        foreach (var note in result.Notes)
        {
            output.WriteLine($"  note: {note}");
        }

        return result.Status == CleanupRunStatus.Done ? 0 : 1;
    }
}
