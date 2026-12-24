using System.Data.SqlTypes;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;

namespace CreatioHelper.Tests.Database;

internal sealed record MatrixPick(string Table, int Number, bool KeepsData);

internal sealed class MatrixSettings
{
    public required string Name { get; init; }

    public string[] Roots { get; set; } = ["Account", "Contact"];

    public List<MatrixPick> Kept { get; } = [];

    public Dictionary<string, int> Targets { get; } = new() { ["Account"] = 1, ["Contact"] = 1, ["SysAdminUnit"] = 1 };

    public Dictionary<string, CleanupOverrideAction> Actions { get; } = [];

    public Dictionary<string, CleanupRowFilter> Filters { get; } = [];

    public bool EmptyLogs { get; set; }

    public bool EmptyState { get; set; }

    public bool CollectOrphans { get; set; }

    public bool DeclaresTheTraceAsLog { get; set; }

    public MatrixRowsBeside Beside { get; set; }

    public List<string> Labels { get; } = [];

    public void Finish()
    {
        foreach (var (table, number) in new[] { ("Account", 1), ("Contact", 1), ("SysAdminUnit", 1) })
        {
            if (!Kept.Any(pick => pick.Table == table && pick.Number == number))
            {
                Kept.Add(new MatrixPick(table, number, true));
            }
        }
    }

    public CleanupRowFilter? FilterOf(string table)
    {
        return Filters.TryGetValue(table, out var chosen) && !chosen.IsEmpty ? chosen : null;
    }

    public CleanupOverrideAction ActionOf(string table)
    {
        if (Actions.TryGetValue(table, out var action) && action != CleanupOverrideAction.Auto)
        {
            return action;
        }

        return MatrixSchema.ByName[table].Kind switch
        {
            MatrixKind.SystemCleanedByTheProduct => CleanupOverrideAction.Clean,
            MatrixKind.Localization => ActionOf("Order") == CleanupOverrideAction.Auto ? CleanupOverrideAction.Clean : ActionOf("Order"),
            _ => CleanupOverrideAction.Auto
        };
    }

    public CleanupProfile Profile(IReadOnlyDictionary<string, List<MatrixRow>> rows)
    {
        string IdOf(string table, int number) => rows[table].Single(row => row.Number == number).Id!.Value.ToString();
        IReadOnlyDictionary<string, IReadOnlyList<string>> Picks(IEnumerable<MatrixPick> picks) => picks
            .GroupBy(pick => pick.Table)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<string>)group.Select(pick => IdOf(pick.Table, pick.Number)).ToList(), StringComparer.OrdinalIgnoreCase);
        var overrides = Actions.Keys.Union(Filters.Keys).ToDictionary(
            table => table,
            table => new CleanupTableOverride(table, null, Actions.GetValueOrDefault(table), Filters.GetValueOrDefault(table)),
            StringComparer.OrdinalIgnoreCase);
        return new CleanupProfile("matrix", Roots, Picks(Kept), Picks(Kept.Where(pick => !pick.KeepsData)), overrides, EmptyLogs, EmptyState, CollectOrphans, 1_048_576,
            Targets.ToDictionary(pair => pair.Key, pair => IdOf(pair.Key, pair.Value), StringComparer.OrdinalIgnoreCase),
            DeclaresTheTraceAsLog ? ["ImportTrace"] : []);
    }

    public string Describe()
    {
        var parts = new List<string>
        {
            "roots " + string.Join("+", Roots),
            "kept " + string.Join(", ", Kept.Select(pick => $"{pick.Table}#{pick.Number}{(pick.KeepsData ? string.Empty : " without data")}")),
            "targets " + string.Join(", ", Targets.Select(pair => $"{pair.Key}#{pair.Value}"))
        };
        parts.AddRange(Actions.Where(pair => pair.Value != CleanupOverrideAction.Auto).Select(pair => $"{pair.Key} {pair.Value}"));
        parts.AddRange(Filters.Select(pair => $"{pair.Key}: {pair.Value.Describe()}"));
        parts.Add($"logs {EmptyLogs}, state {EmptyState}, orphans {CollectOrphans}, declared log {DeclaresTheTraceAsLog}");
        return string.Join("; ", parts);
    }
}

internal enum MatrixOutcome
{
    Done,
    NoRepointTarget,
    PlanRefused
}

internal sealed class MatrixExpectedRow(MatrixRow source)
{
    public MatrixRow Source { get; } = source;

    public bool Goes { get; set; }

    public bool LosesData { get; set; }

    public bool KeptWithData { get; set; }

    public bool KeptWithoutData { get; set; }

    public bool PickedByHand { get; set; }

    public bool Named { get; set; }

    public bool Above { get; set; }

    public string Reason { get; set; } = "nothing it is linked to goes";

    public Dictionary<string, Guid?> Links { get; } = new(source.Links);

    public bool Held => KeptWithData || KeptWithoutData;
}

internal sealed record MatrixNaming(string Holder, string Column, string Parent, IReadOnlySet<int> Numbers);

internal sealed class MatrixExpectation
{
    private readonly MatrixSettings _settings;
    private readonly List<MatrixTable> _tables;
    private readonly Dictionary<string, MatrixTable> _byName;
    private readonly Dictionary<string, List<MatrixExpectedRow>> _rows;
    private readonly Dictionary<string, ILookup<Guid, MatrixExpectedRow>> _byId;
    private readonly HashSet<string> _scope = [];
    private readonly Dictionary<string, HashSet<MatrixExpectedRow>> _taken = [];
    private readonly Dictionary<string, MatrixExpectedRow?> _lastTaken = [];

    private MatrixExpectation(MatrixSettings settings, Dictionary<string, List<MatrixRow>> rows)
    {
        _settings = settings;
        _tables = MatrixSchema.Tables
            .Select(table => table with { Links = table.Links.Where(link => link.KindColumn is null || rows[table.Name].Any(row => (string?)row.Extra[link.KindColumn] == link.Parent)).ToArray() })
            .ToList();
        _byName = _tables.ToDictionary(table => table.Name);
        _rows = rows.ToDictionary(pair => pair.Key, pair => pair.Value.Select(row => new MatrixExpectedRow(row)).ToList());
        _byId = _rows.ToDictionary(pair => pair.Key, pair => pair.Value.Where(row => row.Source.Id is not null).ToLookup(row => row.Source.Id!.Value));
    }

    private enum Mode
    {
        Belongs,
        Released,
        Author,
        Self
    }

    public MatrixOutcome Outcome { get; private set; } = MatrixOutcome.Done;

    public string OutcomeReason { get; private set; } = string.Empty;

    public IReadOnlyDictionary<string, List<MatrixExpectedRow>> Rows => _rows;

    public SortedSet<string> Belonging { get; } = new(StringComparer.Ordinal);

    public List<MatrixNaming> Naming { get; } = [];

    public SortedSet<string> Released { get; } = new(StringComparer.Ordinal);

    public SortedSet<string> EmptiedWhole { get; } = new(StringComparer.Ordinal);

    public SortedSet<string> OrphansDeleted { get; } = new(StringComparer.Ordinal);

    public SortedSet<string> OrphansCleared { get; } = new(StringComparer.Ordinal);

    public static MatrixExpectation Of(MatrixSettings settings, Dictionary<string, List<MatrixRow>> rows)
    {
        var expectation = new MatrixExpectation(settings, rows);
        expectation.Calculate();
        return expectation;
    }

    public CleanupStrategy? WayOf(string table)
    {
        var rows = _rows[table];
        int going = rows.Count(row => row.Goes);
        int staying = rows.Count - going;
        if (going == 0)
        {
            return null;
        }

        if (table is "Opportunity" or "AccountCommunication" or "AccountAddress" || rows.Any(row => row.Above))
        {
            return CleanupStrategy.Batches;
        }

        bool cannotBePutBack = _byName[table].Links.Any(link => link.Key == MatrixKey.Untrusted
            && rows.Any(row => !row.Goes && row.Links[link.Column] is { } id && !_byId[link.Parent][id].Any()));
        return cannotBePutBack ? CleanupStrategy.Batches : staying == 0 ? CleanupStrategy.Truncate : staying * 2 <= rows.Count ? CleanupStrategy.Carry : CleanupStrategy.Batches;
    }

    private static bool IsRights(MatrixTable table) => table.Kind == MatrixKind.Rights;

    private bool IsKeptWhole(string table) => _settings.ActionOf(table) == CleanupOverrideAction.Keep;

    private bool KeepsItsRows(MatrixTable table)
    {
        return table.Kind == MatrixKind.System && _settings.ActionOf(table.Name) == CleanupOverrideAction.Auto;
    }

    private Mode ModeOf(MatrixTable table, MatrixLink link)
    {
        if (link.IsAuthor)
        {
            return Mode.Author;
        }

        if (table.Name == link.Parent)
        {
            return Mode.Self;
        }

        if (IsRights(table) && link.Column == "RecordId")
        {
            return Mode.Belongs;
        }

        if (IsKeptWhole(table.Name) || KeepsItsRows(table) || (table.Kind == MatrixKind.Lookup && !IsRoot(link.Parent)))
        {
            return Mode.Released;
        }

        return Mode.Belongs;
    }

    private bool IsDataOfItsParent(MatrixTable table, MatrixLink link)
    {
        return !link.IsAuthor && table.Name != link.Parent && !KeepsItsRows(table) && (table.Kind != MatrixKind.Lookup || IsRoot(link.Parent));
    }

    private bool HasAReplacement(string parent) => parent is "Contact" or "SysAdminUnit" || _settings.Targets.ContainsKey(parent);

    private bool IsRoot(string table) => _settings.Roots.Contains(table) && !IsKeptWhole(table);

    private bool IsEmptiedWhole(MatrixTable table)
    {
        if (table.Rows == 0 || IsKeptWhole(table.Name))
        {
            return false;
        }

        return IsRoot(table.Name)
            || _settings.ActionOf(table.Name) == CleanupOverrideAction.Empty
            || (table.Kind == MatrixKind.Log && _settings.EmptyLogs)
            || (table.Kind == MatrixKind.State && _settings.EmptyState)
            || (table.Name == "ImportTrace" && _settings.EmptyLogs && _settings.DeclaresTheTraceAsLog);
    }

    private bool? DeletesOrphans(MatrixTable table, MatrixLink link)
    {
        if (!_settings.CollectOrphans || link.IsAuthor || table.Name == link.Parent || table.Rows == 0 || !table.HasId
            || table.Kind is MatrixKind.Lookup or MatrixKind.Collected && table.Name != "LDAPUserInGroup"
            || KeepsItsRows(table) || IsKeptWhole(table.Name) || IsRoot(table.Name))
        {
            return null;
        }

        return !(link.Nullable && !IsRoot(link.Parent) && table.HasContent && link.KindColumn is null);
    }

    private static bool Applies(MatrixLink link, MatrixExpectedRow row, string table)
    {
        if (link.KindColumn is not null)
        {
            return (string?)row.Source.Extra[link.KindColumn] == link.Parent;
        }

        return table != "SysAdminUnit" || link.Column != "ContactId" || (int)row.Source.Extra["SysAdminUnitTypeValue"]! is 4 or 5;
    }

    private void Calculate()
    {
        FindTheScope();
        foreach (var root in _settings.Kept.Select(pick => pick.Table).Distinct().Where(table => table is not ("Contact" or "SysAdminUnit")))
        {
            if (!_settings.Targets.ContainsKey(root) && _scope.Contains(root) && _tables.Any(table => table.Links.Any(link => link.Parent == root && link.Nullable && KeepsTheReference(table, link))))
            {
                Refuse(MatrixOutcome.NoRepointTarget, $"{root} keeps records and none is the target");
                return;
            }
        }

        var unfit = _tables.FirstOrDefault(table => _settings.FilterOf(table.Name) is not null && (table.Kind == MatrixKind.Collected || !table.HasId));
        if (unfit is not null)
        {
            Refuse(MatrixOutcome.PlanRefused, $"{unfit.Name} cannot be under a condition");
            return;
        }

        Hold();
        Spread();
        NameTheRecordsAbove();
        Close();
        foreach (var table in TablesFromTheTop().Where(table => LimitOf(table) is not null))
        {
            Take(table);
            Close();
        }

        KeepTheRowsAbove();
        Collect();
        ChangeLinks();
        CountTheNamed();
    }

    private bool KeepsTheReference(MatrixTable table, MatrixLink link)
    {
        return ModeOf(table, link) is Mode.Released or Mode.Self || (ModeOf(table, link) == Mode.Belongs && _settings.Kept.Any(pick => pick.Table == table.Name));
    }

    private void Refuse(MatrixOutcome outcome, string reason)
    {
        if (Outcome == MatrixOutcome.Done)
        {
            Outcome = outcome;
            OutcomeReason = reason;
        }
    }

    private void FindTheScope()
    {
        foreach (var table in _tables)
        {
            if (IsEmptiedWhole(table))
            {
                EmptiedWhole.Add(table.Name);
                _scope.Add(table.Name);
            }

            foreach (var link in table.Links)
            {
                if (DeletesOrphans(table, link) is { } deletes)
                {
                    (deletes ? OrphansDeleted : OrphansCleared).Add($"{table.Name}.{link.Column} -> {link.Parent}");
                    if (deletes)
                    {
                        _scope.Add(table.Name);
                    }
                }
            }
        }

        bool grows = true;
        while (grows)
        {
            grows = false;
            foreach (var table in _tables)
            {
                foreach (var link in table.Links.Where(link => _scope.Contains(link.Parent)))
                {
                    if (ModeOf(table, link) == Mode.Belongs)
                    {
                        grows |= _scope.Add(table.Name);
                    }
                }
            }
        }

        if (_scope.Contains("SysAdminUnit") && !IsKeptWhole("SysAdminUnit"))
        {
            EmptiedWhole.Add("SysAdminUnit");
        }

        foreach (var table in _tables)
        {
            foreach (var link in table.Links.Where(link => _scope.Contains(link.Parent)))
            {
                var mode = ModeOf(table, link);
                if (mode == Mode.Belongs)
                {
                    Belonging.Add($"{table.Name}.{link.Column} -> {link.Parent}");
                }
                else if (mode == Mode.Released && link.Nullable)
                {
                    Released.Add($"{table.Name}.{link.Column} -> {link.Parent}");
                }
            }
        }
    }

    private void Hold()
    {
        foreach (var pick in _settings.Kept)
        {
            var row = _rows[pick.Table].Single(row => row.Source.Number == pick.Number);
            row.PickedByHand = true;
            row.KeptWithData = pick.KeepsData;
            row.KeptWithoutData = !pick.KeepsData;
            row.Reason = pick.KeepsData ? "kept by hand with its data" : "kept by hand without its data";
        }

        foreach (var table in _tables)
        {
            string name = table.Name;
            if (!table.HasCreatedOn || _settings.FilterOf(name) is not { HoldsRowsBack: true } filter)
            {
                continue;
            }

            foreach (var row in _rows[name].Where(row => HoldsTheRow(filter, row, _rows[name])))
            {
                if (row.PickedByHand)
                {
                    continue;
                }

                row.KeptWithData = !filter.DropData;
                row.KeptWithoutData = filter.DropData;
                row.Reason = filter.DropData ? "held by the condition without its data" : "held by the condition with its data";
            }
        }
    }

    private static bool HoldsTheRow(CleanupRowFilter filter, MatrixExpectedRow row, List<MatrixExpectedRow> all)
    {
        if (row.Source.CreatedOn is not { } created)
        {
            return true;
        }

        if (filter.HasDate)
        {
            var day = filter.Date!.Value.Date;
            bool selected = filter.DateOperator switch
            {
                CleanupDateOperator.Before => created < day,
                CleanupDateOperator.After => created >= day.AddDays(1),
                _ => created >= day && created < day.AddDays(1)
            };
            if (!selected)
            {
                return true;
            }
        }

        if (!filter.HasKeepNewest)
        {
            return false;
        }

        var dated = all.Where(other => other.Source.CreatedOn is not null).OrderByDescending(other => other.Source.CreatedOn).ToList();
        int count = (int)filter.KeepNewest!.Value;
        if (dated.Count > count && dated[count - 1].Source.CreatedOn == dated[count].Source.CreatedOn)
        {
            throw new InvalidOperationException($"the newest {count} rows end between rows of one date, and the contract does not say which of them stays");
        }

        return dated.Take(count).Contains(row);
    }

    private void Spread()
    {
        bool grows = true;
        while (grows)
        {
            grows = false;
            foreach (var table in _tables)
            {
                string name = table.Name;
                foreach (var link in table.Links.Where(link => IsDataOfItsParent(table, link)))
                {
                    foreach (var row in _rows[name].Where(row => !row.KeptWithData && Applies(link, row, name)))
                    {
                        if (Parents(link, row).Any(parent => parent.KeptWithData))
                        {
                            row.KeptWithData = true;
                            row.Reason = $"the data of a kept row of {link.Parent}";
                            grows = true;
                        }
                    }
                }

                foreach (var row in _rows[name].Where(row => !row.KeptWithData && row.Source.Id is not null))
                {
                    if (_byId[name][row.Source.Id!.Value].Any(twin => twin.KeptWithData))
                    {
                        row.KeptWithData = true;
                        grows = true;
                    }
                }
            }
        }

        foreach (string name in _scope)
        {
            foreach (var row in _rows[name].Where(row => !row.Held && row.Source.Id is { } id && _byId[name][id].Any(twin => twin.KeptWithoutData)).ToList())
            {
                row.KeptWithoutData = true;
                row.Reason = "another row with the same Id is held";
            }
        }
    }

    private bool CannotLetGo(MatrixTable table, MatrixLink link)
    {
        return !link.Nullable && !HasAReplacement(link.Parent) && !(IsRights(table) && link.Column == "RecordId");
    }

    private IEnumerable<MatrixExpectedRow> NamedBy(MatrixTable table, MatrixLink link)
    {
        return _rows[table.Name].Where(row => row.Held || IsKeptWhole(table.Name)).SelectMany(row => Parents(link, row)).Distinct();
    }

    private void NameTheRecordsAbove()
    {
        bool grows = true;
        while (grows)
        {
            grows = false;
            foreach (var table in _tables)
            {
                foreach (var link in table.Links.Where(link => CannotLetGo(table, link)))
                {
                    foreach (var parent in NamedBy(table, link).Where(parent => !parent.Held).ToList())
                    {
                        parent.Named = true;
                        parent.KeptWithoutData = true;
                        parent.Reason = $"a row of {table.Name} that stays has to name it in {link.Column}";
                        grows = true;
                    }
                }
            }
        }
    }

    private void CountTheNamed()
    {
        foreach (var table in _tables)
        {
            foreach (var link in table.Links.Where(link => link.Parent != table.Name && !IsKeptWhole(link.Parent) && CannotLetGo(table, link)))
            {
                var named = NamedBy(table, link).Where(parent => parent.Named).ToList();
                if (named.Any(parent => parent.LosesData))
                {
                    Naming.Add(new MatrixNaming(table.Name, link.Column, link.Parent, new HashSet<int> { named.Count, named.Count(parent => parent.LosesData) }));
                }
            }
        }
    }

    private IEnumerable<MatrixExpectedRow> Parents(MatrixLink link, MatrixExpectedRow row)
    {
        return row.Source.Links[link.Column] is { } id ? _byId[link.Parent][id] : [];
    }

    private long? LimitOf(string table)
    {
        return _scope.Contains(table) && !IsKeptWhole(table) && _byName[table].HasUniqueId && _settings.FilterOf(table) is { HasLimit: true } filter ? filter.MaxRows : null;
    }

    private bool IsTakenWhole(string table, MatrixExpectedRow row)
    {
        return EmptiedWhole.Contains(table) && (table != "SysAdminUnit" || IsRoot(table) || _settings.ActionOf(table) == CleanupOverrideAction.Empty || (int)row.Source.Extra["SysAdminUnitTypeValue"]! is 4 or 5);
    }

    private bool HangsOnAParentWithoutItsData(MatrixTable table, MatrixExpectedRow row)
    {
        return !table.IsSystemName && table.Links.Any(link => ModeOf(table, link) == Mode.Belongs && _scope.Contains(link.Parent) && Applies(link, row, table.Name)
            && Parents(link, row).Any(parent => parent.LosesData && !parent.Goes));
    }

    private string? WhyItGoes(MatrixTable table, MatrixExpectedRow row)
    {
        foreach (var link in table.Links)
        {
            if (DeletesOrphans(table, link) == true && Applies(link, row, table.Name) && row.Source.Links[link.Column] is not null && !Parents(link, row).Any())
            {
                return $"{link.Column} names a record that does not exist";
            }

            if (ModeOf(table, link) == Mode.Belongs && _scope.Contains(link.Parent) && Applies(link, row, table.Name) && Parents(link, row).Any(parent => parent.Goes))
            {
                return $"{link.Column} points at a deleted row of {link.Parent}";
            }
        }

        return null;
    }

    private string? WhyItWouldGo(MatrixTable table, MatrixExpectedRow row)
    {
        string? certain = WhyItGoes(table, row);
        if (certain is not null)
        {
            return certain;
        }

        bool whole = IsTakenWhole(table.Name, row);
        bool hangs = HangsOnAParentWithoutItsData(table, row);
        if (!whole && !hangs)
        {
            return null;
        }

        if (LimitOf(table.Name) is not null)
        {
            if (!_taken.TryGetValue(table.Name, out var taken))
            {
                return null;
            }

            bool reached = taken.Contains(row) || (row.Held && (_lastTaken[table.Name] is not { } last || Order(row, last) <= 0));
            return reached ? "among the oldest rows up to the limit" : null;
        }

        return whole ? "the table is emptied" : "its record stays without its data";
    }

    private static int Order(MatrixExpectedRow one, MatrixExpectedRow other)
    {
        int byDate = Nullable.Compare(one.Source.CreatedOn, other.Source.CreatedOn);
        return byDate != 0 ? byDate : new SqlGuid(one.Source.Id!.Value).CompareTo(new SqlGuid(other.Source.Id!.Value));
    }

    private void Take(string table)
    {
        var schema = _byName[table];
        var candidates = _rows[table]
            .Where(row => !row.Goes && !row.Held && (IsTakenWhole(table, row) || HangsOnAParentWithoutItsData(schema, row)))
            .ToList();
        candidates.Sort(Order);
        int limit = (int)LimitOf(table)!.Value;
        _taken[table] = candidates.Take(limit).ToHashSet();
        _lastTaken[table] = candidates.Count >= limit ? candidates[limit - 1] : null;
    }

    private IEnumerable<string> TablesFromTheTop()
    {
        var left = new List<string>(_scope);
        while (left.Count > 0)
        {
            var free = left.Where(name => !_byName[name].Links.Any(link => link.Parent != name
                && left.Contains(link.Parent)
                && ModeOf(_byName[name], link) == Mode.Belongs)).ToList();
            if (free.Count == 0)
            {
                free = left.Where(name => name is "Case" or "Problem").ToList();
            }

            foreach (string name in free)
            {
                left.Remove(name);
                yield return name;
            }
        }
    }

    private void Close()
    {
        bool grows = true;
        while (grows)
        {
            grows = false;
            foreach (string name in _scope)
            {
                var table = _byName[name];
                foreach (var row in _rows[name].Where(row => !row.Goes))
                {
                    string? reason = IsRights(table) && Parents(table.Links[0], row).Any(record => record.Goes)
                        ? "rights on a deleted record go always"
                        : !row.Held && !IsKeptWhole(name)
                            ? WhyItWouldGo(table, row)
                            : null;
                    if (reason is not null)
                    {
                        row.Goes = true;
                        row.Reason = reason;
                        grows = true;
                    }
                    else if (IsKeptWhole(name))
                    {
                        continue;
                    }
                    else if (row.KeptWithoutData && !row.LosesData && WhyItWouldGo(table, row) is not null)
                    {
                        row.LosesData = true;
                        grows = true;
                    }
                    else if (!row.Held && row.Source.Id is { } id && _byId[name][id].Any(twin => twin.Goes))
                    {
                        row.Goes = true;
                        row.Reason = "another row with the same Id goes";
                        grows = true;
                    }
                }
            }
        }
    }

    private void KeepTheRowsAbove()
    {
        const string chart = "AccountOrganizationChart";
        bool grows = true;
        while (grows)
        {
            grows = false;
            foreach (var row in _rows[chart].Where(row => !row.Goes).ToList())
            {
                foreach (var parent in _byId[chart][row.Source.Links["ParentId"]!.Value].Where(parent => parent.Goes))
                {
                    parent.Goes = false;
                    parent.Above = true;
                    parent.Reason = "a row that stays hangs on it and the link cannot be emptied";
                    grows = true;
                }
            }
        }
    }

    private void Collect()
    {
        if (_scope.Contains("Contact"))
        {
            foreach (var image in _rows["SysImage"])
            {
                bool loses = _rows["Contact"].Any(row => row.Goes && row.Source.Links["PhotoId"] == image.Source.Id);
                bool held = _rows["Contact"].Any(row => !row.Goes && row.Source.Links["PhotoId"] == image.Source.Id)
                    || _rows["Account"].Any(row => !row.Goes && row.Source.Links["LogoId"] == image.Source.Id);
                image.Goes = loses && !held;
                image.Reason = held ? "a row that stays points at it" : loses ? "only deleted rows point at it" : "no deleted row points at it";
            }
        }

        if (!_scope.Contains("SysAdminUnit"))
        {
            return;
        }

        foreach (var entry in _rows["LDAPElement"])
        {
            var owners = _rows["SysAdminUnit"].Where(row => row.Source.Links["LDAPElementId"] == entry.Source.Id).ToList();
            entry.Goes = owners.Count > 0 && owners.All(row => row.Goes);
            entry.Reason = entry.Goes ? "its user goes" : "no deleted user owns it alone";
        }

        foreach (var member in _rows["LDAPUserInGroup"].Where(row => Parents(_byName["LDAPUserInGroup"].Links[0], row).Any(entry => entry.Goes)))
        {
            member.Goes = true;
            member.Reason = "it points at an entry that goes with its user";
        }
    }

    private void ChangeLinks()
    {
        foreach (var table in _tables)
        {
            foreach (var row in _rows[table.Name].Where(row => !row.Goes))
            {
                foreach (var link in table.Links.Where(link => row.Source.Links[link.Column] is not null))
                {
                    if (link.KindColumn is not null && !Applies(link, row, table.Name))
                    {
                        continue;
                    }

                    var parents = Parents(link, row).ToList();
                    if (parents.Any(parent => parent.Goes))
                    {
                        var target = _settings.Targets.TryGetValue(link.Parent, out int number) ? _rows[link.Parent].Single(kept => kept.Source.Number == number) : null;
                        row.Links[link.Column] = target is null ? BuiltIn(link.Parent) : target.Source.Id;
                    }
                    else if (parents.Count == 0 && _settings.CollectOrphans && !IsKeptWhole(table.Name) && !row.PickedByHand)
                    {
                        if (link.IsAuthor)
                        {
                            row.Links[link.Column] = _rows["Contact"].Single(kept => kept.Source.Number == _settings.Targets.GetValueOrDefault("Contact", 1)).Source.Id;
                        }
                        else if (DeletesOrphans(table, link) == false)
                        {
                            row.Links[link.Column] = null;
                        }
                    }
                }
            }
        }
    }

    private static Guid? BuiltIn(string parent)
    {
        return parent switch
        {
            "Contact" => MatrixSchema.SupervisorContact,
            "SysAdminUnit" => MatrixSchema.SupervisorUser,
            _ => null
        };
    }
}
