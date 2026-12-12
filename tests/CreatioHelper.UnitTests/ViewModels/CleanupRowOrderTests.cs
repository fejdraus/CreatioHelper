using CreatioHelper.ViewModels;
using Xunit;

namespace CreatioHelper.Tests.ViewModels;

public sealed class CleanupRowOrderTests
{
    [Fact]
    public void EveryColumnTheTableListSortsByHasAComparer()
    {
        foreach (string column in new[]
        {
            nameof(CleanupTableRow.Table),
            nameof(CleanupTableRow.Rows),
            nameof(CleanupTableRow.SizeMb),
            nameof(CleanupTableRow.TableClass),
            nameof(CleanupTableRow.Rule),
            nameof(CleanupTableRow.PlannedAction),
            nameof(CleanupTableRow.Decision),
            nameof(CleanupTableRow.Planned),
            nameof(CleanupTableRow.KeepAtRisk),
            nameof(CleanupTableRow.FilterOperator),
            nameof(CleanupTableRow.FilterDate),
            nameof(CleanupTableRow.FilterMaxRows),
            nameof(CleanupTableRow.FilterKeepNewest),
        })
        {
            Assert.NotNull(CleanupTableRow.Order(column));
        }
    }

    [Fact]
    public void KeepNewestSortsByTheNumberAndPutsAnEmptyCellFirst()
    {
        var order = CleanupTableRow.Order(nameof(CleanupTableRow.FilterKeepNewest))!;
        var empty = Row(string.Empty);
        var nine = Row("9");
        var thousand = Row("1000");

        Assert.True(order(nine, thousand) < 0);
        Assert.True(order(thousand, nine) > 0);
        Assert.True(order(empty, nine) < 0);
        Assert.Equal(0, order(thousand, Row("1000")));
    }

    private static CleanupTableRow Row(string keepNewest)
    {
        return new CleanupTableRow("t", 0, 0, "business", "rule", "action") { FilterKeepNewest = keepNewest };
    }
}
