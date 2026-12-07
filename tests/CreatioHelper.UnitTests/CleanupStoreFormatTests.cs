using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;
using CreatioHelper.Infrastructure.Services.Database.Cleanup;
using Xunit;

namespace CreatioHelper.Tests;

public class CleanupStoreFormatTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ch-store-" + Guid.NewGuid().ToString("N"));

    public CleanupStoreFormatTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    [Fact]
    public async Task KeepEntriesSurviveSaveAndLoad()
    {
        var path = Path.Combine(_root, "keep.json");
        var store = new CleanupKeepStore();
        var id = Guid.Parse("410006E1-CA4E-4502-A9EC-E54D922D2C00");
        var entries = new[]
        {
            new CleanupKeepEntry("Contact", id, "Supervisor", "needed by the system", KeepLinkedData: false, RepointTarget: true)
        };

        await store.SaveAsync(path, entries, CancellationToken.None);
        var loaded = await store.LoadAsync(path, CancellationToken.None);

        var entry = Assert.Single(loaded);
        Assert.Equal("Contact", entry.Table);
        Assert.Equal(id, entry.Id);
        Assert.Equal("Supervisor", entry.Name);
        Assert.Equal("needed by the system", entry.Reason);
        Assert.False(entry.KeepLinkedData);
        Assert.True(entry.RepointTarget);
    }

    [Fact]
    public async Task KeepFileWrittenBeforeTheChangeIsStillRead()
    {
        var path = Path.Combine(_root, "legacy-keep.json");
        await File.WriteAllTextAsync(path, """
            {
              "Contact": [
                {
                  "Id": "410006e1-ca4e-4502-a9ec-e54d922d2c00",
                  "Name": "Supervisor",
                  "Reason": "listed by hand",
                  "Keep": true,
                  "KeepLinkedData": true,
                  "RepointTarget": false
                }
              ]
            }
            """);

        var loaded = await new CleanupKeepStore().LoadAsync(path, CancellationToken.None);

        var entry = Assert.Single(loaded);
        Assert.Equal("Supervisor", entry.Name);
        Assert.True(entry.KeepLinkedData);
    }

    [Fact]
    public async Task AnOverrideFileCarryingARowConditionKeepsIt()
    {
        var path = Path.Combine(_root, "overrides.json");
        await File.WriteAllTextAsync(path, """
            [
              {
                "Table": "SysProcessLog",
                "Class": "Log",
                "ClassOverride": "Log",
                "Rule": "log table",
                "Rows": 120000,
                "SizeMb": 48.5,
                "PlannedAction": "Empty",
                "Action": "Empty",
                "DateCondition": "Before",
                "Date": "2024-01-01",
                "MaxRows": 500
              }
            ]
            """);

        var loaded = await new CleanupOverrideStore().LoadAsync(path, CancellationToken.None);

        var single = Assert.Single(loaded);
        Assert.Equal("SysProcessLog", single.Table);
        Assert.Equal(CleanupOverrideAction.Empty, single.Action);
        Assert.Equal(CleanupTableClass.Log, single.Class);
        Assert.Equal(CleanupDateOperator.Before, single.RowFilter!.DateOperator);
        Assert.Equal(new DateTime(2024, 1, 1), single.RowFilter.Date);
        Assert.Equal(500, single.RowFilter.MaxRows);
    }

    [Fact]
    public async Task AnOverrideFileInTheShapeWrittenBeforeTheChangeLoadsWithoutARowCondition()
    {
        var path = Path.Combine(_root, "plain-overrides.json");
        await File.WriteAllTextAsync(path, """
            [
              {
                "Table": "Contact",
                "Class": "Business",
                "ClassOverride": "",
                "Rule": "",
                "Rows": 10,
                "SizeMb": 0.1,
                "PlannedAction": "Keep",
                "Action": "Keep"
              }
            ]
            """);

        var loaded = await new CleanupOverrideStore().LoadAsync(path, CancellationToken.None);

        var single = Assert.Single(loaded);
        Assert.Equal(CleanupOverrideAction.Keep, single.Action);
        Assert.Null(single.Class);
        Assert.Null(single.RowFilter);
    }
}
