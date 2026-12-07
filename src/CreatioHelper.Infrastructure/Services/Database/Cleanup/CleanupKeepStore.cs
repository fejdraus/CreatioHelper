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

namespace CreatioHelper.Infrastructure.Services.Database.Cleanup;

public sealed partial class CleanupKeepStore : ICleanupKeepStore
{

    public async Task SaveAsync(string path, IReadOnlyList<CleanupKeepEntry> entries, CancellationToken cancellationToken)
    {
        var payload = entries
            .GroupBy(e => e.Table, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => g.GroupBy(e => e.Id).Select(x => new KeepRecord(
                    x.Key,
                    x.First().Name,
                    string.Join("; ", x.Select(e => e.Reason).Distinct(StringComparer.OrdinalIgnoreCase)),
                    true,
                    x.All(e => e.KeepLinkedData),
                    x.Any(e => e.RepointTarget))).ToList(),
                StringComparer.OrdinalIgnoreCase);
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(payload, KeepJson.Default.DictionaryStringListKeepRecord), cancellationToken);
    }

    public async Task<IReadOnlyList<CleanupKeepEntry>> LoadAsync(string path, CancellationToken cancellationToken)
    {
        var text = await File.ReadAllTextAsync(path, cancellationToken);
        var payload = JsonSerializer.Deserialize(text, KeepJson.Default.DictionaryStringListKeepRecord);
        var result = new List<CleanupKeepEntry>();
        if (payload is null)
        {
            return result;
        }

        foreach (var pair in payload)
        {
            foreach (var record in pair.Value.Where(r => r.Keep))
            {
                result.Add(new CleanupKeepEntry(pair.Key, record.Id, record.Name ?? string.Empty, record.Reason ?? "listed in the keep file", record.KeepLinkedData, false, record.RepointTarget));
            }
        }
        return result;
    }

    [JsonSourceGenerationOptions(WriteIndented = true)]
    [JsonSerializable(typeof(Dictionary<string, List<KeepRecord>>))]
    private sealed partial class KeepJson : JsonSerializerContext
    {
    }

    private sealed record KeepRecord(Guid Id, string? Name, string? Reason, bool Keep, bool KeepLinkedData = true, bool RepointTarget = false);
}
