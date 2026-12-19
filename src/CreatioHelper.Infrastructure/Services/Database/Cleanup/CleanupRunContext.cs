using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;

namespace CreatioHelper.Infrastructure.Services.Database.Cleanup;

public sealed class CleanupRunContext
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    private readonly ILookup<string, CleanupPlanStep> _steps;
    private readonly ILookup<string, CleanupPlanStep> _links;
    private readonly HashSet<string> _nullable;
    private readonly HashSet<string> _keptTables;
    private readonly Dictionary<string, string> _guards;

    public CleanupRunContext(
        ICleanupDbSession session,
        Guid runId,
        CleanupPlan plan,
        CleanupProfile profile,
        SchemaIntrospectionResult introspection,
        IReadOnlyDictionary<string, CleanupTableStay> stays,
        Guid? supervisor,
        Guid? supervisorUnit,
        Guid? ownCompany,
        int batchSize,
        IReadOnlyDictionary<string, long> lostToConflicts,
        List<string> notes)
    {
        Session = session;
        RunId = runId;
        Plan = plan;
        Profile = profile;
        Introspection = introspection;
        Stays = stays;
        Supervisor = supervisor;
        SupervisorUnit = supervisorUnit;
        OwnCompany = ownCompany;
        BatchSize = batchSize;
        LostToConflicts = new Dictionary<string, long>(lostToConflicts, Names);
        Notes = notes;
        SecondPassFrom = WhereTheSecondPassStarts(plan.Steps);
        _steps = plan.Steps.ToLookup(step => step.Table, Names);
        _links = plan.Steps
            .Where(step => step.Action == CleanupAction.DeleteLinkedRows && step.Column is not null && step.ParentTable is not null)
            .DistinctBy(step => (step.Table.ToUpperInvariant(), step.Column!.ToUpperInvariant(), step.ParentTable!.ToUpperInvariant(), step.FilterColumn, step.FilterValue))
            .ToLookup(step => step.ParentTable!, Names);
        _nullable = CleanupPlanner.NullableColumns(introspection);
        _keptTables = (plan.KeptTables ?? []).ToHashSet(Names);
        _guards = CleanupPlanner.GuardsOf(introspection);
        Waiting = plan.Steps
            .Where(step => CleanupSurvivors.DecidesWhatGoes(step.Action) && StayOf(step.Table).Kind != CleanupStayKind.EverythingStays)
            .Select(step => step.Table)
            .ToHashSet(Names);
    }

    public ICleanupDbSession Session { get; }

    public Guid RunId { get; }

    public CleanupPlan Plan { get; }

    public CleanupProfile Profile { get; }

    public SchemaIntrospectionResult Introspection { get; }

    public IReadOnlyDictionary<string, CleanupTableStay> Stays { get; }

    public CleanupEngineCapabilities Engine => Session.Engine ?? CleanupEngineCapabilities.Unknown;

    public Guid? Supervisor { get; }

    public Guid? SupervisorUnit { get; }

    public Guid? OwnCompany { get; }

    public int BatchSize { get; }

    public List<string> Notes { get; }

    public int SecondPassFrom { get; }

    public HashSet<string> Waiting { get; }

    public Dictionary<string, long> LostToConflicts { get; }

    public bool KeptRowsAreMissing { get; set; }

    public bool RowsThatShouldGoAreLeft { get; set; }

    public CleanupTableStay StayOf(string table)
    {
        return Stays.TryGetValue(table, out var stay) ? stay : new CleanupTableStay(table, CleanupStayKind.EverythingStays, HoldsKeptRows: _keptTables.Contains(table));
    }

    public IEnumerable<CleanupPlanStep> StepsOf(string table)
    {
        return _steps[table];
    }

    public IEnumerable<CleanupPlanStep> LinksTo(string table)
    {
        return _links[table];
    }

    public string? HierarchyOf(string table)
    {
        return _steps[table].Select(step => step.SelfReferenceColumn).FirstOrDefault(column => column is not null);
    }

    public bool LoopsCanBeOpened(string table)
    {
        string? hierarchy = HierarchyOf(table);
        return hierarchy is not null && !CanBeEmpty(table, hierarchy) && !IsGuarded(table, hierarchy);
    }

    public bool IsGuarded(string table, string column)
    {
        return _guards.ContainsKey(table + "." + column);
    }

    public bool CanBeEmpty(string table, string column)
    {
        return _nullable.Contains(table + "." + column);
    }

    public IReadOnlyList<string> DeleteTriggersOf(string table)
    {
        return Introspection.Triggers
            .Where(trigger => Names.Equals(trigger.Table, table) && trigger.FiresOnDelete && !trigger.IsDisabled
                && CleanupToolCatalog.MaySuspendTrigger(table, trigger.Name, Plan.TriggerDecisions)
                && CleanupTriggerSql.Covers(trigger, Plan.Steps))
            .Select(trigger => trigger.Name)
            .Distinct(Names)
            .ToList();
    }

    public async Task<IReadOnlyList<string>> HoldUpdateTriggersAsync(ICleanupSchemaRepository schema,
        ICleanupDbTransaction transaction, string table, CancellationToken cancellationToken)
    {
        return await schema.SuspendUpdateTriggersAsync(Session, transaction, table, cancellationToken);
    }

    private static int WhereTheSecondPassStarts(IReadOnlyList<CleanupPlanStep> steps)
    {
        static (string, CleanupAction, string?, string?, string?, string?) KeyOf(CleanupPlanStep step)
        {
            return (step.Table.ToUpperInvariant(), step.Action, step.Column, step.ParentTable, step.FilterColumn, step.FilterValue);
        }

        var first = new Dictionary<(string, CleanupAction, string?, string?, string?, string?), int>();
        for (int index = 0; index < steps.Count; index++)
        {
            first.TryAdd(KeyOf(steps[index]), index);
        }

        int start = steps.Count;
        while (start > 0 && CleanupSurvivors.DecidesWhatGoes(steps[start - 1].Action) && first[KeyOf(steps[start - 1])] < start - 1)
        {
            start--;
        }

        return start == steps.Count ? int.MaxValue : steps[start].Order;
    }
}
