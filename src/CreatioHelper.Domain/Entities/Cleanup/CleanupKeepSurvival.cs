using System;
using System.Collections.Generic;
using System.Linq;

namespace CreatioHelper.Domain.Entities.Cleanup;

public static class CleanupKeepSurvival
{
    public const string AccountTable = "Account";

    public static string Key(string table, Guid id) => table + "|" + id;

    public static List<CleanupKeepEntry> Keep(
        IReadOnlyCollection<CleanupKeepEntry> candidates,
        IReadOnlySet<string> released)
    {
        bool accountStandsAlone = candidates.Count(IsAccount) <= 1;
        return candidates
            .Where(entry => Survives(entry, accountStandsAlone) || !released.Contains(Key(entry.Table, entry.Id)))
            .ToList();
    }

    public static List<CleanupKeepEntry> Merge(IEnumerable<CleanupKeepEntry> entries)
    {
        return entries
            .GroupBy(entry => Key(entry.Table, entry.Id), StringComparer.OrdinalIgnoreCase)
            .Select(record => record.First() with
            {
                Reason = string.Join("; ", record.Select(entry => entry.Reason).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(reason => HeldByConfiguration(reason) ? 0 : 1)),
                KeepLinkedData = record.All(entry => entry.KeepLinkedData),
                Mandatory = record.Any(entry => entry.Mandatory),
                RepointTarget = record.Any(entry => entry.RepointTarget)
            })
            .ToList();
    }

    public static List<CleanupKeepEntry> WithMandatory(
        IReadOnlyCollection<CleanupKeepEntry> chosen,
        IEnumerable<CleanupKeepEntry> resolved)
    {
        var present = chosen.Select(entry => Key(entry.Table, entry.Id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return chosen.Concat(resolved.Where(entry => entry.Mandatory && present.Add(Key(entry.Table, entry.Id)))).ToList();
    }

    public static bool Survives(CleanupKeepEntry entry, bool accountStandsAlone)
    {
        return entry.Mandatory
            || entry.RepointTarget
            || HeldByConfiguration(entry.Reason)
            || (accountStandsAlone && IsAccount(entry));
    }

    public static bool HeldByConfiguration(string? reason)
    {
        return reason is not null
            && (reason.Contains("system setting", StringComparison.OrdinalIgnoreCase)
                || reason.Contains("configuration table", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsAccount(CleanupKeepEntry entry)
    {
        return string.Equals(entry.Table, AccountTable, StringComparison.OrdinalIgnoreCase);
    }
}
