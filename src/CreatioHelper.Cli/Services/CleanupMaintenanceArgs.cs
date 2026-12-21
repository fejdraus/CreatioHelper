using System.Collections.Generic;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Shared.Interfaces;

namespace CreatioHelper.Cli.Services;

public static class CleanupMaintenanceArgs
{
    public static (CleanupAfterRun AfterRun, CleanupBrokerChoice Broker)? Resolve(string? afterRunText, string? brokerText, IReadOnlyDictionary<string, string>? saved, IOutputWriter output)
    {
        string? savedAfterRun = null;
        string? savedBroker = null;
        saved?.TryGetValue(CleanupMaintenanceChoices.AfterRunOption, out savedAfterRun);
        saved?.TryGetValue(CleanupMaintenanceChoices.BrokerOption, out savedBroker);

        var afterRun = CleanupMaintenanceChoices.ParseAfterRun(afterRunText ?? savedAfterRun);
        if (afterRun is null && afterRunText is not null)
        {
            output.WriteLine($"[ERROR] --after-run takes one of: {string.Join(", ", CleanupMaintenanceChoices.AfterRunValues)}.");
            return null;
        }

        var broker = CleanupMaintenanceChoices.ParseBroker(brokerText ?? savedBroker);
        if (broker is null && brokerText is not null)
        {
            output.WriteLine($"[ERROR] --broker takes one of: {string.Join(", ", CleanupMaintenanceChoices.BrokerValues)}.");
            return null;
        }

        var chosenAfterRun = afterRun ?? CleanupAfterRun.Nothing;
        var chosenBroker = broker ?? CleanupBrokerChoice.Leave;
        if (brokerText is not null && chosenBroker != CleanupBrokerChoice.Leave && !CleanupMaintenanceChoices.Shrinks(chosenAfterRun))
        {
            output.WriteLine("[ERROR] --broker works only together with a shrink: pass --after-run shrink-then-rebuild or shrink-rebuild-shrink.");
            return null;
        }

        return (chosenAfterRun, CleanupMaintenanceChoices.EffectiveBroker(chosenAfterRun, chosenBroker));
    }
}
