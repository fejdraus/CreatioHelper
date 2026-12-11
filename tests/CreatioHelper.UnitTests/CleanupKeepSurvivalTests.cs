using CreatioHelper.Domain.Entities.Cleanup;
using Xunit;

namespace CreatioHelper.Tests;

public class CleanupKeepSurvivalTests
{
    private static CleanupKeepEntry Entry(
        string table,
        string name,
        string reason = "picked by the owner",
        bool mandatory = false,
        bool repointTarget = false)
    {
        return new CleanupKeepEntry(table, Guid.NewGuid(), name, reason, true, mandatory, repointTarget);
    }

    private static HashSet<string> Released(params CleanupKeepEntry[] entries)
    {
        return entries
            .Select(entry => CleanupKeepSurvival.Key(entry.Table, entry.Id))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_released_ordinary_record_is_dropped()
    {
        var ordinary = Entry("Contact", "Someone");
        var kept = CleanupKeepSurvival.Keep(new[] { ordinary }, Released(ordinary));
        Assert.Empty(kept);
    }

    [Fact]
    public void A_released_repoint_target_stays()
    {
        var target = Entry("Account", "Our company", repointTarget: true);
        var other = Entry("Account", "Another company");
        var kept = CleanupKeepSurvival.Keep(new[] { target, other }, Released(target));
        Assert.Contains(target, kept);
    }

    [Fact]
    public void A_released_mandatory_record_stays()
    {
        var supervisor = Entry("SysAdminUnit", "Supervisor", mandatory: true);
        var kept = CleanupKeepSurvival.Keep(new[] { supervisor }, Released(supervisor));
        Assert.Contains(supervisor, kept);
    }

    [Fact]
    public void A_released_record_held_by_a_system_setting_stays()
    {
        var held = Entry("Contact", "Вьюнник Марина", "the account named by system setting TsiEntityOperationUser");
        var kept = CleanupKeepSurvival.Keep(new[] { held }, Released(held));
        Assert.Contains(held, kept);
    }

    [Fact]
    public void The_last_account_stays_even_when_released()
    {
        var onlyAccount = Entry("Account", "Our company");
        var contact = Entry("Contact", "Someone");
        var kept = CleanupKeepSurvival.Keep(new[] { onlyAccount, contact }, Released(onlyAccount, contact));
        Assert.Contains(onlyAccount, kept);
        Assert.DoesNotContain(contact, kept);
    }

    [Fact]
    public void A_released_account_goes_when_another_account_remains()
    {
        var first = Entry("Account", "Our company");
        var second = Entry("Account", "Another company");
        var kept = CleanupKeepSurvival.Keep(new[] { first, second }, Released(first));
        Assert.DoesNotContain(first, kept);
        Assert.Contains(second, kept);
    }

    [Fact]
    public void Nothing_is_dropped_when_nothing_was_released()
    {
        var entries = new[] { Entry("Account", "Our company"), Entry("Contact", "Someone") };
        var kept = CleanupKeepSurvival.Keep(entries, new HashSet<string>());
        Assert.Equal(entries.Length, kept.Count);
    }
}
