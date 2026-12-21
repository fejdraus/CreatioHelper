using System;
using System.Collections.Generic;
using System.Linq;

namespace CreatioHelper.Domain.Entities.Cleanup;

public enum CleanupAfterRun
{
    Nothing,
    RebuildIndexes,
    ShrinkThenRebuild,
    ShrinkRebuildShrink
}

public enum CleanupBrokerChoice
{
    Leave,
    CloseDeadConversations,
    Reset
}

public static class CleanupMaintenanceChoices
{
    public const string AfterRunOption = "AfterRun";

    public const string BrokerOption = "Broker";

    private static readonly Dictionary<CleanupAfterRun, string> AfterRunNames = new()
    {
        [CleanupAfterRun.Nothing] = "nothing",
        [CleanupAfterRun.RebuildIndexes] = "rebuild-indexes",
        [CleanupAfterRun.ShrinkThenRebuild] = "shrink-then-rebuild",
        [CleanupAfterRun.ShrinkRebuildShrink] = "shrink-rebuild-shrink"
    };

    private static readonly Dictionary<CleanupBrokerChoice, string> BrokerNames = new()
    {
        [CleanupBrokerChoice.Leave] = "leave",
        [CleanupBrokerChoice.CloseDeadConversations] = "close-dead-conversations",
        [CleanupBrokerChoice.Reset] = "reset"
    };

    public static IReadOnlyCollection<string> AfterRunValues => AfterRunNames.Values;

    public static IReadOnlyCollection<string> BrokerValues => BrokerNames.Values;

    public static string NameOf(CleanupAfterRun choice) => AfterRunNames[choice];

    public static string NameOf(CleanupBrokerChoice choice) => BrokerNames[choice];

    public static CleanupAfterRun? ParseAfterRun(string? text)
    {
        var found = AfterRunNames.FirstOrDefault(pair => string.Equals(pair.Value, text?.Trim(), StringComparison.OrdinalIgnoreCase));
        return found.Value is null ? null : found.Key;
    }

    public static CleanupBrokerChoice? ParseBroker(string? text)
    {
        var found = BrokerNames.FirstOrDefault(pair => string.Equals(pair.Value, text?.Trim(), StringComparison.OrdinalIgnoreCase));
        return found.Value is null ? null : found.Key;
    }

    public static bool Shrinks(CleanupAfterRun choice) => choice is CleanupAfterRun.ShrinkThenRebuild or CleanupAfterRun.ShrinkRebuildShrink;

    public static CleanupBrokerChoice EffectiveBroker(CleanupAfterRun afterRun, CleanupBrokerChoice broker) => Shrinks(afterRun) ? broker : CleanupBrokerChoice.Leave;
}
