using System.Text.Json;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Serialization;
using Xunit;

namespace CreatioHelper.Tests;

public class CleanupProfileJsonTests
{
    private static CleanupSettingsProfile Sample() => new(
        "Full Clear 2",
        new DateTimeOffset(2026, 11, 25, 22, 30, 15, TimeSpan.FromHours(2)),
        new[] { "Contact", "Account" },
        new Dictionary<string, string>
        {
            ["RowFilter"] = "before|20240101",
            ["ChosenProfile"] = "bc6924d1-0000-0000-0000-000000000001"
        },
        new[] { "Leads" },
        new[] { "SysProcessLog" },
        new[] { "SysProcessLog", "SysProcessElementLog" },
        new[]
        {
            new CleanupSettingsTableDecision("Contact", "DeleteLinkedRows", "before", "20240101", 500),
            new CleanupSettingsTableDecision("Account", "SetNull")
        },
        new[] { new CleanupSettingsKeepRecord("Contact", "410006E1-CA4E-4502-A9EC-E54D922D2C00", "Keep", true) },
        new[] { new CleanupSettingsRecordRef("Account", "57412FAD-53E6-DF11-971B-001D60E938C6") },
        Guid.Parse("979AD216-0000-0000-0000-000000000002"));

    [Fact]
    public void ProfileSurvivesTheRoundTripThroughTheGeneratedContext()
    {
        var original = Sample();

        var json = JsonSerializer.Serialize(original, CleanupJsonContext.Default.CleanupSettingsProfile);
        var restored = JsonSerializer.Deserialize(json, CleanupJsonContext.Default.CleanupSettingsProfile);

        Assert.NotNull(restored);
        Assert.Equal(original.Name, restored!.Name);
        Assert.Equal(original.SavedOn, restored.SavedOn);
        Assert.Equal(original.Id, restored.Id);
        Assert.Equal(original.Roots, restored.Roots);
        Assert.Equal(original.KeptSections, restored.KeptSections);
        Assert.Equal(original.KeptLogTables, restored.KeptLogTables);
        Assert.Equal(original.DeclaredLogTables, restored.DeclaredLogTables);
        Assert.Equal(original.Options.Count, restored.Options.Count);
        Assert.Equal("before|20240101", restored.Options["RowFilter"]);
        Assert.Equal(original.TableDecisions, restored.TableDecisions);
        Assert.Equal(original.KeptRecords, restored.KeptRecords);
        Assert.Equal(original.ReleasedRecords, restored.ReleasedRecords);
    }

    [Fact]
    public void GeneratedContextWritesTheSameJsonAsReflection()
    {
        var original = Sample();
        var options = new JsonSerializerOptions { WriteIndented = true };

        var generated = JsonSerializer.Serialize(original, CleanupJsonContext.Default.CleanupSettingsProfile);
        var reflected = JsonSerializer.Serialize(original, options);

        Assert.Equal(reflected, generated);
    }

    [Fact]
    public void ProfileWrittenByReflectionIsReadByTheGeneratedContext()
    {
        var original = Sample();
        var json = JsonSerializer.Serialize(original, new JsonSerializerOptions { WriteIndented = true });

        var restored = JsonSerializer.Deserialize(json, CleanupJsonContext.Default.CleanupSettingsProfile);

        Assert.NotNull(restored);
        Assert.Equal(original.TableDecisions, restored!.TableDecisions);
        Assert.Equal(original.Id, restored.Id);
    }
}
