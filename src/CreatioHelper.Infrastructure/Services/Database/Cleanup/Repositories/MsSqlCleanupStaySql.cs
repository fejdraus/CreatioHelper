using System.Globalization;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;

namespace CreatioHelper.Infrastructure.Services.Database.Cleanup.Repositories;

internal static class MsSqlCleanupStaySql
{
    private const string StayPrefix = MsSqlCleanupWorkingTables.Stay;
    private const string KeepPrefix = MsSqlCleanupWorkingTables.Keep;
    private const string Never = "1 = 0";
    private const string Always = "1 = 1";

    public static string RowGoes(CleanupTableStay stay, string alias)
    {
        return stay.Kind switch
        {
            CleanupStayKind.EverythingStays => Never,
            CleanupStayKind.NothingStays => Always,
            CleanupStayKind.ByCondition => RowGoes(stay.Condition!, alias),
            _ => $"({alias}.Id IS NOT NULL AND NOT EXISTS (SELECT 1 FROM {Quote(StayPrefix + stay.Table)} s WHERE s.Id = {alias}.Id){OrGoesWithoutAnId(stay.Condition, alias)})"
        };
    }

    private static string OrGoesWithoutAnId(CleanupStayRules? rules, string alias)
    {
        return rules is null ? string.Empty : $" OR ({alias}.Id IS NULL AND {RowGoes(rules, alias)})";
    }

    public static string RowStays(CleanupTableStay stay, string alias)
    {
        return $"NOT ({RowGoes(stay, alias)})";
    }

    public static string ParentRowGoes(CleanupTableStay parent, string value)
    {
        return ParentIs(parent, value, rules => RowGoes(rules, "p"), string.Empty);
    }

    public static string ParentDataGoes(CleanupTableStay parent, string value)
    {
        return ParentIs(parent, value, rules => RowDataGoes(rules, "p"), " AND k.DropsData = 0");
    }

    private static string ParentIs(CleanupTableStay parent, string value, Func<CleanupStayRules, string> condition, string stayingRow)
    {
        string exists = $"SELECT 1 FROM {Quote(parent.Table)} p WHERE p.Id = {value}";
        return parent.Kind switch
        {
            CleanupStayKind.EverythingStays => Never,
            CleanupStayKind.NothingStays => $"EXISTS ({exists})",
            CleanupStayKind.ByCondition => $"EXISTS ({exists} AND {condition(parent.Condition!)})",
            _ => $"(EXISTS ({exists}) AND NOT EXISTS (SELECT 1 FROM {Quote(StayPrefix + parent.Table)} k WHERE k.Id = {value}{stayingRow}))"
        };
    }

    public static string RowGoes(CleanupStayRules rules, string alias)
    {
        string spared = HoldsRowsWithoutData(rules) ? $" AND NOT {HeldWithoutData(rules, alias)}" : string.Empty;
        return $"(({Reasons(rules, alias)} AND NOT {Held(rules, alias)}{spared}) OR {MustGo(rules, alias)})";
    }

    public static string RowDataGoes(CleanupStayRules rules, string alias)
    {
        return $"(({Reasons(rules, alias)} AND NOT {Held(rules, alias)}) OR {MustGo(rules, alias)})";
    }

    public static string RowDropsItsData(CleanupStayRules rules, string alias)
    {
        return $"({HeldWithoutData(rules, alias)} AND {Reasons(rules, alias)} AND NOT {Held(rules, alias)})";
    }

    public static bool HoldsRowsWithoutData(CleanupStayRules rules)
    {
        return rules.DropDataIds.Count > 0 || rules.HasWithoutDataSet || (rules.RowFilter is { DropData: true } && HeldByTheCondition(rules, string.Empty) is not null);
    }

    private static string HeldWithoutData(CleanupStayRules rules, string alias)
    {
        return rules.RowFilter is { DropData: true } && HeldByTheCondition(rules, alias) is { } held
            ? $"({ListedWithoutData(rules, alias)} OR {held})"
            : ListedWithoutData(rules, alias);
    }

    private static string? HeldByTheCondition(CleanupStayRules rules, string alias)
    {
        if (rules is { HasId: false, RowFilter.HoldsRowsBack: true })
        {
            return MsSqlCleanupWorkingSetRepository.SurvivesWithoutAnId(rules.RowFilter, alias, rules.Table);
        }

        return rules.RowFilter is { HasDate: true } ? MsSqlCleanupWorkingSetRepository.SurvivesTheDate(rules.RowFilter, alias) : null;
    }

    public static string ListedWithoutData(CleanupStayRules rules, string alias)
    {
        return rules.HasWithoutDataSet
            ? $"({IdIsIn(rules.DropDataIds, alias)} OR {IsInTheSetWithoutData(rules, alias)})"
            : IdIsIn(rules.DropDataIds, alias);
    }

    public static string IsInTheSetWithoutData(CleanupStayRules rules, string alias)
    {
        return rules.HasWithoutDataSet
            ? $"EXISTS (SELECT 1 FROM {Quote(MsSqlCleanupWorkingTables.KeepWithoutData + rules.Table)} o WHERE o.Id = {alias}.Id)"
            : "(" + Never + ")";
    }

    public static string Held(CleanupStayRules rules, string alias)
    {
        var held = new List<string>();
        if (rules.HasId && rules.ProtectedIds.Count > 0)
        {
            held.Add(IdIsIn(rules.ProtectedIds, alias));
        }

        if (rules.RemovableUnitTypes is not null)
        {
            held.Add($"NOT ({alias}.SysAdminUnitTypeValue IS NOT NULL AND {alias}.SysAdminUnitTypeValue IN ({string.Join(", ", rules.RemovableUnitTypes)}))");
        }

        if (rules.RowFilter is { DropData: false } && HeldByTheCondition(rules, alias) is { } byCondition)
        {
            string byHand = rules.DropDataIds.Count == 0 ? string.Empty : $" AND NOT {IdIsIn(rules.DropDataIds, alias)}";
            held.Add($"(({byCondition}){byHand})");
        }

        held.AddRange((rules.HoldingLinks ?? []).Select(link =>
            $"EXISTS (SELECT 1 FROM {Quote(KeepPrefix + link.ParentTable)} h WHERE h.Id = {alias}.{Quote(link.Column)}{Filter(link.FilterColumn, link.FilterValue, alias)})"));

        if (rules.HasKeepSet)
        {
            held.Add($"EXISTS (SELECT 1 FROM {Quote(KeepPrefix + rules.Table)} h WHERE h.Id = {alias}.Id)");
        }

        return Any(held);
    }

    public static string PointsAtDeletedRow(CleanupStayLink link, string alias)
    {
        return "(" + ParentRowGoes(link.Parent, alias + "." + Quote(link.Column)) + Filter(link.FilterColumn, link.FilterValue, alias) + ")";
    }

    private static string GoesWithParent(CleanupStayRules rules, CleanupStayLink link, string alias)
    {
        if (!link.SharesTheLimit)
        {
            return LosesItsParentsData(link, alias);
        }

        string deleted = PointsAtDeletedRow(link, alias);
        return link.Limit is null
            ? deleted
            : $"({deleted} OR ({LosesItsParentsData(link, alias)}{UpTo(link.Limit.Border, rules.Table, rules.IdIsUnique, alias)}))";
    }

    private static string LosesItsParentsData(CleanupStayLink link, string alias)
    {
        if (!link.BelongsToParent)
        {
            return PointsAtDeletedRow(link, alias);
        }

        return "(" + ParentDataGoes(link.Parent, alias + "." + Quote(link.Column)) + Filter(link.FilterColumn, link.FilterValue, alias) + ")";
    }

    public static string IsSelected(CleanupStaySelection selection, string table, bool idIsUnique, string alias)
    {
        return $"({Always}{Filter(selection.FilterColumn, selection.FilterValue, alias)}{UpTo(selection.Border, table, idIsUnique, alias)})";
    }

    private static string UpTo(CleanupStayBorder? border, string table, bool idIsUnique, string alias)
    {
        if (border is null)
        {
            return string.Empty;
        }

        string upToId = $"({alias}.Id IS NOT NULL AND {alias}.Id <= '{border.Id}')";
        if (!border.OrderedByDate)
        {
            return $" AND {upToId}";
        }

        string created = idIsUnique
            ? $"CONVERT(datetime2(7), {alias}.CreatedOn)"
            : $"(SELECT CONVERT(datetime2(7), MIN(m.CreatedOn)) FROM {Quote(table)} m WHERE m.Id = {alias}.Id)";
        if (border.CreatedOn is null)
        {
            return $" AND {created} IS NULL AND {upToId}";
        }

        string day = $"CONVERT(datetime2(7), '{border.CreatedOn}', 126)";
        return $" AND ({created} IS NULL OR {created} < {day} OR ({created} = {day} AND {upToId}))";
    }

    public static string IdIsIn(IReadOnlyList<string> ids, string alias)
    {
        return ids.Count == 0 ? "(" + Never + ")" : $"({alias}.Id IS NOT NULL AND {alias}.Id IN ({IdList(ids)}))";
    }

    private static string MustGo(CleanupStayRules rules, string alias)
    {
        var links = rules.Links.Where(link => link.CannotLetGo).Select(link => PointsAtDeletedRow(link, alias)).ToList();
        return links.Count == 0 || rules.RemovableUnitTypes is null
            ? GoesWithItsRecord(rules, alias)
            : $"(({Any(links)} AND NOT {Marked(rules, alias)}) OR {GoesWithItsRecord(rules, alias)})";
    }

    public static string Marked(CleanupStayRules rules, string alias)
    {
        return $"({Held(rules with { RemovableUnitTypes = null }, alias)} OR {HeldWithoutData(rules, alias)})";
    }

    public static string GoesWithItsRecord(CleanupStayRules rules, string alias)
    {
        return Any(rules.Links.Where(link => link.GoesWithTheRecord).Select(link => PointsAtDeletedRow(link, alias)).ToList());
    }

    private static string Reasons(CleanupStayRules rules, string alias)
    {
        var reasons = rules.Selections.Select(selection => IsSelected(selection, rules.Table, rules.IdIsUnique, alias))
            .Concat(rules.Orphans.Select(orphan => ParentIsMissing(orphan, alias)))
            .Concat(rules.Links.Select(link => GoesWithParent(rules, link, alias)))
            .ToList();
        if (rules.Owners.Count > 0)
        {
            reasons.Add(OwnerGoes(rules, alias));
        }

        return Any(reasons);
    }

    public static string ParentIsMissing(CleanupStayOrphan orphan, string alias)
    {
        string column = alias + "." + Quote(orphan.Column);
        return $"({column} IS NOT NULL AND NOT EXISTS (SELECT 1 FROM {Quote(orphan.ParentTable)} p WHERE p.Id = {column}){Filter(orphan.FilterColumn, orphan.FilterValue, alias)})";
    }

    private static string OwnerGoes(CleanupStayRules rules, string alias)
    {
        string going = Any(rules.Owners
            .Select(owner => $"EXISTS (SELECT 1 FROM {Quote(owner.Table.Table)} w WHERE w.{Quote(owner.Column)} = {alias}.Id AND {RowGoes(owner.Table, "w")})")
            .ToList());
        var staying = rules.Holders
            .Select(holder => $"SELECT w.{Quote(holder.Column)} AS Id FROM {Quote(holder.Table.Table)} w WHERE w.{Quote(holder.Column)} IS NOT NULL AND NOT ({RowGoes(holder.Table, "w")})")
            .ToList();
        string held = staying.Count == 0
            ? string.Empty
            : $" AND NOT EXISTS (SELECT 1 FROM ({string.Join(" UNION ALL ", staying)}) refs WHERE refs.Id = {alias}.Id)";
        return $"({going}{held})";
    }

    private static string Filter(string? column, string? value, string alias)
    {
        return column is null || value is null
            ? string.Empty
            : $" AND {alias}.{Quote(column)} IS NOT NULL AND {alias}.{Quote(column)} = '{value.Replace("'", "''")}'";
    }

    private static string Any(IReadOnlyCollection<string> conditions)
    {
        return conditions.Count == 0 ? "(" + Never + ")" : "(" + string.Join(" OR ", conditions) + ")";
    }

    private static string IdList(IReadOnlyCollection<string> ids)
    {
        return string.Join(", ", ids.Select(id => "'" + id.Replace("'", "''") + "'"));
    }

    private static string Quote(string identifier)
    {
        return "[" + identifier.Replace("]", "]]") + "]";
    }
}
