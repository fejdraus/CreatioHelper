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
            nameof(CleanupTableRow.FilterOperator),
            nameof(CleanupTableRow.FilterDate),
            nameof(CleanupTableRow.FilterMaxRows),
            nameof(CleanupTableRow.FilterKeepNewest),
            nameof(CleanupTableRow.FilterLinkedData),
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

    [Fact]
    public void TheLinkedDataOfATableIsChosenOnlyWhileAConditionHoldsItsRows()
    {
        var row = Row(string.Empty);
        row.FilterMaxRows = "10";
        Assert.False(row.CanSetLinkedData);

        row.FilterKeepNewest = "10";
        Assert.True(row.CanSetLinkedData);

        row.FilterKeepNewest = string.Empty;
        row.FilterOperator = CleanupRowFilterText.Before;
        Assert.False(row.CanSetLinkedData);

        row.FilterDate = DateTimeOffset.UnixEpoch;
        Assert.True(row.CanSetLinkedData);

        row.FilterOperator = CleanupRowFilterText.None;
        Assert.False(row.CanSetLinkedData);
    }

    [Fact]
    public void AListThatLosesItsSelectionDoesNotLoseTheChoice()
    {
        var row = Row("10");
        row.FilterLinkedData = CleanupKeepText.DropData;

        row.FilterLinkedData = null!;

        Assert.Equal(CleanupKeepText.DropData, row.FilterLinkedData);
    }

    [Theory]
    [InlineData("10", "", true)]
    [InlineData("", "10", false)]
    public void TheChoiceIsStoredOnlyWithAConditionThatHoldsRows(string keepNewest, string maxRows, bool dropData)
    {
        Assert.Equal(dropData, CleanupRowFilterText.Build(CleanupRowFilterText.None, null, maxRows, keepNewest, CleanupKeepText.DropData)!.DropData);
    }

    private static CleanupTableRow Row(string keepNewest)
    {
        return new CleanupTableRow("t", 0, 0, "business", "rule", "action") { FilterKeepNewest = keepNewest };
    }
}
