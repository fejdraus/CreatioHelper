using System;
using System.Collections.Generic;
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

public sealed class CleanupOverrideStore : ICleanupOverrideStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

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
                return new OverrideRecord(
                    t.Name,
                    cls?.Class.ToString() ?? "Unknown",
                    decided?.Class?.ToString() ?? string.Empty,
                    cls?.Rule ?? string.Empty,
                    t.Rows,
                    Math.Round(t.SizeMb, 1),
                    touched,
                    decided is null ? "auto" : decided.Action.ToString().ToLowerInvariant());
            })
            .ToList();

        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(records, Options), cancellationToken);
    }

    public async Task<IReadOnlyList<CleanupTableOverride>> LoadAsync(string path, CancellationToken cancellationToken)
    {
        var text = await File.ReadAllTextAsync(path, cancellationToken);
        var records = JsonSerializer.Deserialize<List<OverrideRecord>>(text, Options) ?? new List<OverrideRecord>();
        var result = new List<CleanupTableOverride>();
        foreach (var record in records)
        {
            CleanupTableClass? cls = Enum.TryParse<CleanupTableClass>(record.ClassOverride, true, out var parsed) ? parsed : null;
            var action = Enum.TryParse<CleanupOverrideAction>(record.Action, true, out var parsedAction) ? parsedAction : CleanupOverrideAction.Auto;
            result.Add(new CleanupTableOverride(record.Table, cls, action));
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

    private sealed record OverrideRecord(
        string Table,
        string Class,
        string ClassOverride,
        string Rule,
        long Rows,
        double SizeMb,
        string PlannedAction,
        string Action);
}
