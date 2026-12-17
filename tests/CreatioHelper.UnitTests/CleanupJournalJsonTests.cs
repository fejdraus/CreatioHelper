using System.Text.Json;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;
using CreatioHelper.Domain.Serialization;
using Xunit;

namespace CreatioHelper.Tests;

public class CleanupJournalJsonTests
{
    private static readonly JsonSerializerOptions Reflection = new() { WriteIndented = false };

    private static CleanupProfile SampleProfile() => new(
        "AstanaMotors",
        new[] { "Contact", "Account" },
        new Dictionary<string, IReadOnlyList<string>>
        {
            ["Contact"] = new[] { "410006E1-CA4E-4502-A9EC-E54D922D2C00" }
        },
        new Dictionary<string, IReadOnlyList<string>>
        {
            ["Account"] = new[] { "57412FAD-53E6-DF11-971B-001D60E938C6" }
        },
        new Dictionary<string, CleanupTableOverride>
        {
            ["SysProcessLog"] = new(
                "SysProcessLog",
                CleanupTableClass.Log,
                CleanupOverrideAction.Empty,
                new CleanupRowFilter(CleanupDateOperator.Before, new DateTime(2024, 1, 1), 500))
        },
        EmptyLogTables: true,
        EmptyStateTables: false,
        CollectOrphans: true,
        UnusedBlobMinBytes: 4096,
        RepointTargets: new Dictionary<string, string> { ["Activity"] = "Supervisor" },
        DeclaredLogTables: new[] { "SysProcessLog" },
        SettingsProfileId: Guid.Parse("BC6924D1-0000-0000-0000-000000000003"));

    private static CleanupPlanNotes SampleNotes() => new(
        new[] { new CleanupTriggerDecision("TR_Contact", "Contact", true, false, true, "disable", "step 3") },
        new[] { "the limit cannot be honoured" },
        new[] { "Contact -> Account" },
        new[] { "Activity" },
        new[] { new CleanupDataLink("Reminding", "EntityId", "Contact", "EntitySchemaName", "Contact") },
        new[] { "Invoice" },
        new[] { new CleanupDataLink("Invoice", "OrderId", "Order") });

    [Fact]
    public void ProfileWrittenByReflectionIsReadByTheGeneratedContext()
    {
        var json = JsonSerializer.Serialize(SampleProfile(), Reflection);

        var restored = JsonSerializer.Deserialize(json, CleanupJournalJsonContext.Default.CleanupProfile);

        var original = SampleProfile();
        Assert.NotNull(restored);
        Assert.Equal(original.Name, restored!.Name);
        Assert.Equal(original.Roots, restored.Roots);
        Assert.Equal(original.KeepIds["Contact"], restored.KeepIds["Contact"]);
        Assert.Equal(original.KeepRecordDropDataIds["Account"], restored.KeepRecordDropDataIds["Account"]);
        Assert.Equal(original.Overrides["SysProcessLog"], restored.Overrides["SysProcessLog"]);
        Assert.Equal(original.EmptyLogTables, restored.EmptyLogTables);
        Assert.Equal(original.CollectOrphans, restored.CollectOrphans);
        Assert.Equal(original.UnusedBlobMinBytes, restored.UnusedBlobMinBytes);
        Assert.Equal(original.RepointTargets!["Activity"], restored.RepointTargets!["Activity"]);
        Assert.Equal(original.DeclaredLogTables, restored.DeclaredLogTables);
        Assert.Equal(original.SettingsProfileId, restored.SettingsProfileId);
    }

    [Fact]
    public void AProfileWrittenWhenThereWasAConditionForEveryTableIsStillRead()
    {
        string json = JsonSerializer.Serialize(SampleProfile(), Reflection);
        string old = json.Replace("\"KeepNewest\"", "\"Unrestricted\":true,\"KeepNewest\"", StringComparison.Ordinal)[..^1] + ",\"RowFilter\":{\"MaxRows\":7,\"Unrestricted\":false}}";

        var restored = JsonSerializer.Deserialize(old, CleanupJournalJsonContext.Default.CleanupProfile);

        Assert.Contains("Unrestricted\":true", old, StringComparison.Ordinal);
        Assert.Equal(SampleProfile().Overrides["SysProcessLog"], restored!.Overrides["SysProcessLog"]);
    }

    [Fact]
    public void ProfileJsonIsIdenticalToReflection()
    {
        var profile = SampleProfile();

        Assert.Equal(
            JsonSerializer.Serialize(profile, Reflection),
            JsonSerializer.Serialize(profile, CleanupJournalJsonContext.Default.CleanupProfile));
    }

    [Fact]
    public void PlanNotesSurviveTheRoundTrip()
    {
        var notes = SampleNotes();

        var json = JsonSerializer.Serialize(notes, CleanupJournalJsonContext.Default.CleanupPlanNotes);
        var restored = JsonSerializer.Deserialize(json, CleanupJournalJsonContext.Default.CleanupPlanNotes);

        Assert.NotNull(restored);
        Assert.Equal(notes.TriggerDecisions, restored!.TriggerDecisions);
        Assert.Equal(notes.Warnings, restored.Warnings);
        Assert.Equal(notes.StopEdges, restored.StopEdges);
        Assert.Equal(notes.MissingRepointTargets, restored.MissingRepointTargets);
        Assert.Equal(notes.NamingLinks, restored.NamingLinks);
        Assert.Equal(notes.DataLinks, restored.DataLinks);
        Assert.Equal(notes.KeptTables, restored.KeptTables);
        Assert.Equal(JsonSerializer.Serialize(notes, Reflection), json);
    }

    [Fact]
    public void InvariantResultsSurviveTheRoundTrip()
    {
        var invariants = new List<CleanupInvariantResult>
        {
            new("orphans", true, "0", "0"),
            new("row count", false, "less than 100", "173")
        };

        var json = JsonSerializer.Serialize(invariants, CleanupJournalJsonContext.Default.ListCleanupInvariantResult);
        var restored = JsonSerializer.Deserialize(json, CleanupJournalJsonContext.Default.ListCleanupInvariantResult);

        Assert.Equal(invariants, restored);
        Assert.Equal(JsonSerializer.Serialize(invariants, Reflection), json);
    }

    [Fact]
    public void ProfileWithoutOptionalPartsRoundTrips()
    {
        var bare = new CleanupProfile(
            "bare",
            Array.Empty<string>(),
            new Dictionary<string, IReadOnlyList<string>>(),
            new Dictionary<string, IReadOnlyList<string>>(),
            new Dictionary<string, CleanupTableOverride>(),
            false, false, false, 0);

        var json = JsonSerializer.Serialize(bare, CleanupJournalJsonContext.Default.CleanupProfile);
        var restored = JsonSerializer.Deserialize(json, CleanupJournalJsonContext.Default.CleanupProfile);

        Assert.NotNull(restored);
        Assert.Null(restored!.SettingsProfileId);
        Assert.Equal(JsonSerializer.Serialize(bare, Reflection), json);
    }
}
