using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using CreatioHelper.Application.Interfaces;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;

namespace CreatioHelper.Infrastructure.Services.Database.Cleanup;

public sealed partial class CleanupOverrideStore : ICleanupOverrideStore
{
    public async Task SaveAsync(
        string path,
        SchemaIntrospectionResult introspection,
        IReadOnlyList<CleanupTableClassification> classes,
        CleanupPlan plan,
        IReadOnlyDictionary<string, CleanupTableOverride> current,
        CancellationToken cancellationToken)
    {
        var classByTable = classes.ToDictionary(c => c.Table, c => c, StringComparer.OrdinalIgnoreCase);
        var planned = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var wholesale = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var step in plan.Steps)
        {
            if (step.Action is not (CleanupAction.DeleteLinkedRows or CleanupAction.DeleteAllRows or CleanupAction.DeleteOrphans or CleanupAction.ReverseGarbageCollect))
            {
                continue;
            }
            planned.TryGetValue(step.Table, out long known);
            planned[step.Table] = Math.Max(known, step.TableRows);
            if (step.Action == CleanupAction.DeleteAllRows)
            {
                wholesale.Add(step.Table);
            }
        }

        var records = introspection.Tables
            .Where(t => t.Rows > 0)
            .OrderByDescending(t => t.Rows)
            .Select(t =>
            {
                var cls = classByTable.TryGetValue(t.Name, out var found) ? found : null;
                string touched = wholesale.Contains(t.Name)
                    ? "emptied whole"
                    : planned.ContainsKey(t.Name)
                        ? "rows linked to deleted records"
                        : cls?.Class == CleanupTableClass.Unknown
                            ? "AWAITING YOUR DECISION: not classified, nothing refers to it, left untouched"
                            : cls?.Class == CleanupTableClass.Business
                                ? "AWAITING YOUR DECISION: business data the closure never reaches, it survives whole"
                                : "not touched";
                current.TryGetValue(t.Name, out var decided);
                var filter = decided?.RowFilter;
                return new OverrideRecord(
                    t.Name,
                    cls?.Class.ToString() ?? "Unknown",
                    decided?.Class?.ToString() ?? string.Empty,
                    cls?.Rule ?? string.Empty,
                    t.Rows,
                    Math.Round(t.SizeMb, 1),
                    touched,
                    decided is null ? "auto" : decided.Action.ToString().ToLowerInvariant(),
                    filter is null
                        ? string.Empty
                        : filter.Unrestricted
                            ? CleanupRowFilter.UnrestrictedMarker
                            : filter.HasDate
                                ? filter.DateOperator.ToString()
                                : string.Empty,
                    filter is null || !filter.HasDate
                        ? string.Empty
                        : filter.Date!.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    filter is null || !filter.HasLimit ? 0 : filter.MaxRows!.Value,
                    filter is null || !filter.HasKeepNewest ? 0 : filter.KeepNewest!.Value,
                    filter is null || !filter.IsSet
                        ? string.Empty
                        : "a build older than this one reads Action from this row but not the condition next to it, so it would delete every row this action reaches instead of the ones the condition names");
            })
            .ToList();

        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(records, OverrideJson.Default.ListOverrideRecord), cancellationToken);
    }

    public async Task<IReadOnlyList<CleanupTableOverride>> LoadAsync(string path, CancellationToken cancellationToken)
    {
        var text = await File.ReadAllTextAsync(path, cancellationToken);
        var records = JsonSerializer.Deserialize(text, OverrideJson.Default.ListOverrideRecord) ?? new List<OverrideRecord>();
        var result = new List<CleanupTableOverride>();
        var problems = new List<string>();
        foreach (var record in records)
        {
            CleanupTableClass? cls = ReadWord<CleanupTableClass>(record.Table, "class", record.ClassOverride, problems);
            var action = ReadWord<CleanupOverrideAction>(record.Table, "action", record.Action, problems)
                ?? CleanupOverrideAction.Auto;
            var filter = ReadFilter(record, out var problem);
            if (problem is not null)
            {
                problems.Add(problem);
            }

            result.Add(new CleanupTableOverride(record.Table, cls, action, filter));
        }

        if (problems.Count > 0)
        {
            throw new InvalidOperationException($"{problems.Count} decision(s) in {path} cannot be read, and a cleanup must not run with a decision it does not understand: " + string.Join("; ", problems));
        }

        var contradicting = result
            .GroupBy(o => o.Table, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Select(o => o.Action).Distinct().Count() > 1)
            .Select(g => g.Key + ": " + string.Join(" and ", g.Select(o => o.Action.ToString().ToLowerInvariant()).Distinct()))
            .ToList();
        if (contradicting.Count > 0)
        {
            throw new InvalidOperationException($"{contradicting.Count} table(s) are listed more than once with different decisions in {path}: " + string.Join("; ", contradicting));
        }

        return result;
    }

    private static bool IsNumber(string text)
    {
        return long.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out _);
    }

    private static TEnum? ReadWord<TEnum>(string table, string what, string text, List<string> problems)
        where TEnum : struct, Enum
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        if (IsNumber(text) || !Enum.TryParse<TEnum>(text, true, out var parsed) || !Enum.IsDefined(parsed))
        {
            problems.Add($"{table}: the {what} \"{text}\" is not one this cleanup knows, and it reads only the words it writes itself: "
                + string.Join(", ", Enum.GetNames<TEnum>()));
            return null;
        }

        return parsed;
    }

    private static CleanupRowFilter? ReadFilter(OverrideRecord record, out string? problem)
    {
        problem = null;
        if (string.Equals(record.DateCondition, CleanupRowFilter.UnrestrictedMarker, StringComparison.OrdinalIgnoreCase))
        {
            return new CleanupRowFilter(CleanupDateOperator.None, null, null, true);
        }

        var dateOperator = CleanupDateOperator.None;
        DateTime? date = null;
        if (!string.IsNullOrWhiteSpace(record.DateCondition))
        {
            if (IsNumber(record.DateCondition)
                || !Enum.TryParse<CleanupDateOperator>(record.DateCondition, true, out var parsedOperator)
                || !Enum.IsDefined(parsedOperator)
                || parsedOperator == CleanupDateOperator.None)
            {
                problem = $"{record.Table}: the date condition \"{record.DateCondition}\" is not one this cleanup knows";
                return null;
            }

            if (!DateTime.TryParse(record.Date, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedDate))
            {
                problem = $"{record.Table}: the date condition \"{record.DateCondition}\" carries no readable date (\"{record.Date}\")";
                return null;
            }

            dateOperator = parsedOperator;
            date = parsedDate.Date;
        }

        if (record.MaxRows < 0)
        {
            problem = $"{record.Table}: the row limit {record.MaxRows} is below zero";
            return null;
        }

        if (record.KeepNewest < 0)
        {
            problem = $"{record.Table}: the number of newest rows to keep, {record.KeepNewest}, is below zero";
            return null;
        }

        var filter = new CleanupRowFilter(dateOperator, date, record.MaxRows > 0 ? record.MaxRows : null, false, record.KeepNewest > 0 ? record.KeepNewest : null);
        return filter.IsSet ? filter : null;
    }

    [JsonSourceGenerationOptions(WriteIndented = true)]
    [JsonSerializable(typeof(List<OverrideRecord>))]
    private sealed partial class OverrideJson : JsonSerializerContext
    {
    }

    private sealed record OverrideRecord(
        string Table,
        string Class,
        string ClassOverride,
        string Rule,
        long Rows,
        double SizeMb,
        string PlannedAction,
        string Action,
        string DateCondition = "",
        string Date = "",
        long MaxRows = 0,
        long KeepNewest = 0,
        string OlderBuildsIgnoreTheCondition = "");
}
