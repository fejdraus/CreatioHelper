using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;

namespace CreatioHelper.Tests.Database;

internal static class CleanupMatrixSettings
{
    private const int Seed = 20261217;

    private sealed record Value(string Name, Action<MatrixSettings> Apply);

    private sealed record Factor(string Name, params Value[] Values);

    private static readonly DateTime Border = MatrixSchema.Border;

    private static readonly CleanupRowFilter Before = new(CleanupDateOperator.Before, Border);
    private static readonly CleanupRowFilter BeforeWithoutData = Before with { DropData = true };
    private static readonly CleanupRowFilter After = new(CleanupDateOperator.After, Border);
    private static readonly CleanupRowFilter OnTheDay = new(CleanupDateOperator.OnDay, Border.AddDays(20));

    private static readonly string[] OtherTables =
        ["SysAdminUnit", "SysContactRight", "Lead", "Opportunity", "Case", "Reminding", "ContactCareer", "AccountAddress", "IntegrationLog"];

    private static readonly Factor[] Factors =
    [
        new("roots",
            new Value("Account+Contact", _ => { }),
            new Value("Account", settings => settings.Roots = ["Account"]),
            new Value("Contact+Order", settings => settings.Roots = ["Contact", "Order"])),
        new("own records", new Value("with data", _ => { }), new Value("without data", settings =>
        {
            settings.Kept.Add(new("Account", 1, false));
            settings.Kept.Add(new("Contact", 1, false));
            settings.Kept.Add(new("SysAdminUnit", 1, false));
        })),
        Picks("Account", 3),
        new("account target", new Value("own company", _ => { }), new Value("another kept account", settings =>
        {
            settings.Kept.Add(new("Account", 2, true));
            settings.Targets["Account"] = 2;
        })),
        Picks("Contact", 5),
        new("contact target", new Value("Supervisor", _ => { }), new Value("another kept contact", settings =>
        {
            settings.Kept.Add(new("Contact", 9, true));
            settings.Targets["Contact"] = 9;
        })),
        new("Order by hand", new Value("none", _ => { }), Pick("Order", 7, true), Pick("Order", 7, false)),
        new("Activity by hand", new Value("none", _ => { }), Pick("Activity", 11, true), Pick("Activity", 11, false)),
        new("user by hand", new Value("none", _ => { }), Pick("SysAdminUnit", 6, true), Pick("SysAdminUnit", 6, false)),
        Filter("Account", ("before", Before), ("before without data", BeforeWithoutData), ("on the day", OnTheDay), ("newest 3", new(KeepNewest: 3)),
            ("newest 3 without data", new(KeepNewest: 3, DropData: true)), ("at most 5", new(MaxRows: 5)), ("newest 3 without data, at most 5", new(KeepNewest: 3, DropData: true, MaxRows: 5))),
        Filter("Contact", ("before", Before), ("after without data", After with { DropData = true }), ("newest 10", new(KeepNewest: 10)), ("newest 10 without data", new(KeepNewest: 10, DropData: true)),
            ("at most 20", new(MaxRows: 20)), ("before, at most 20", Before with { MaxRows = 20 })),
        Filter("Activity", ("before", Before), ("after", After), ("newest 250 without data", new(KeepNewest: 250, DropData: true)), ("at most 60", new(MaxRows: 60)),
            ("newest 40, at most 30", new(KeepNewest: 40, MaxRows: 30))),
        Filter("ActivityFile", ("at most 15", new(MaxRows: 15))),
        Filter("Order", ("before without data", BeforeWithoutData), ("newest 30", new(KeepNewest: 30)), ("at most 25", new(MaxRows: 25))),
        Filter("SysAccountRight", ("newest 60", new(KeepNewest: 60)), ("at most 10", new(MaxRows: 10))),
        new("conditions of the other tables", new Value("none", _ => { }),
            OnTheOthers("before", Before),
            OnTheOthers("before without data", BeforeWithoutData),
            OnTheOthers("after", After),
            OnTheOthers("at most 40", new(MaxRows: 40)),
            OnTheOthers("before without data, at most 12", BeforeWithoutData with { MaxRows = 12 })),
        Action("SysAccountRight", CleanupOverrideAction.Keep, CleanupOverrideAction.Empty),
        Action("Activity", CleanupOverrideAction.Keep, CleanupOverrideAction.Empty, CleanupOverrideAction.Clean),
        Action("Opportunity", CleanupOverrideAction.Keep, CleanupOverrideAction.Empty),
        Action("SysCalendar", CleanupOverrideAction.Clean, CleanupOverrideAction.Empty, CleanupOverrideAction.Keep),
        Action("AccountCategoryRule", CleanupOverrideAction.Empty, CleanupOverrideAction.Keep),
        Action("IntegrationLog", CleanupOverrideAction.Keep),
        Action("Lead", CleanupOverrideAction.Keep),
        new("orphans", new Value("off", _ => { }), new Value("on", settings => settings.CollectOrphans = true)),
        new("logs", new Value("stay", _ => { }), new Value("emptied", settings => settings.EmptyLogs = true)),
        new("state", new Value("stays", _ => { }), new Value("emptied", settings => settings.EmptyState = true)),
        new("declared log", new Value("no", _ => { }), new Value("yes", settings => settings.DeclaresTheTraceAsLog = true))
    ];

    private static readonly (string Name, Action<MatrixSettings> Apply)[] Named =
    [
        ("nothing but the roots", _ => { }),
        ("every switch on", settings =>
        {
            settings.CollectOrphans = settings.EmptyLogs = settings.EmptyState = settings.DeclaresTheTraceAsLog = true;
        }),
        ("drop, max rows and conditions of the other tables", settings =>
        {
            settings.Kept.Add(new("Account", 3, false));
            settings.Filters["Account"] = new(KeepNewest: 5, DropData: true);
            settings.Filters["Activity"] = new(MaxRows: 12);
            settings.On(Before, "Contact", "Order");
            settings.On(Before, OtherTables);
        }),
        ("drop, max rows on every child", settings =>
        {
            settings.Roots = ["Account"];
            settings.Kept.Add(new("Contact", 5, false));
            settings.Filters["Account"] = new(KeepNewest: 8, DropData: true);
            settings.On(new(MaxRows: 6), "Order", "Activity", "ActivityFile", "Invoice", "AccountCommunication", "AccountCategoryRule");
            settings.On(new(MaxRows: 6), OtherTables);
        }),
        ("kept without data by hand, with data by the condition, the second parent goes", settings =>
        {
            settings.Kept.Add(new("Account", 12, false));
            settings.Kept.Add(new("Account", 13, false));
            settings.Filters["Account"] = Before;
        }),
        ("kept with data by hand, without data by the condition, the second parent goes", settings =>
        {
            settings.Kept.Add(new("Account", 12, true));
            settings.Kept.Add(new("Account", 13, true));
            settings.Filters["Account"] = BeforeWithoutData;
        }),
        ("kept rights table, condition and kept user", settings =>
        {
            settings.Actions["SysAccountRight"] = CleanupOverrideAction.Keep;
            settings.Filters["SysAccountRight"] = new(KeepNewest: 100);
            settings.Kept.Add(new("SysAdminUnit", 6, true));
            settings.Kept.Add(new("SysAdminUnit", 7, true));
        }),
        ("both rights tables kept", settings =>
        {
            settings.Actions["SysAccountRight"] = CleanupOverrideAction.Keep;
            settings.Actions["SysContactRight"] = CleanupOverrideAction.Keep;
            settings.Kept.Add(new("Contact", 5, true));
        }),
        ("rights table with a mandatory user kept", settings => settings.Actions["SysContactRight"] = CleanupOverrideAction.Keep),
        ("a limit beside a record kept by hand without its data", settings =>
        {
            settings.Kept.Add(new("Account", 1, false));
            settings.Filters["Account"] = new(MaxRows: 5);
        }),
        ("a target chosen by hand and the data of a kept record", settings =>
        {
            settings.Kept.Add(new("Account", 3, true));
            settings.Kept.Add(new("Contact", 9, true));
            settings.Targets["Contact"] = 9;
        }),
        ("rights held by conditions", settings =>
        {
            settings.On(new(KeepNewest: 30), "Account", "Contact", "Order", "SysAdminUnit", "SysAccountRight", "SysContactRight");
            settings.Kept.Add(new("SysAdminUnit", 6, true));
        }),
        ("rights held by conditions without data", settings =>
        {
            settings.On(new(KeepNewest: 30, DropData: true), "Account", "Contact", "Order", "SysAdminUnit", "SysAccountRight", "SysContactRight");
            settings.Kept.Add(new("SysAdminUnit", 6, false));
        }),
        ("keep newest on a parent and its child", settings =>
        {
            settings.Filters["Account"] = new(KeepNewest: 4);
            settings.Filters["Activity"] = new(KeepNewest: 30);
        }),
        ("keep newest on a parent without data and its child with data", settings =>
        {
            settings.Filters["Account"] = new(KeepNewest: 4, DropData: true);
            settings.Filters["Activity"] = new(KeepNewest: 30);
        }),
        ("keep newest on a parent with data and its child without data", settings =>
        {
            settings.Filters["Account"] = new(KeepNewest: 4);
            settings.Filters["Activity"] = new(KeepNewest: 30, DropData: true);
        }),
        ("date and a mandatory link", settings =>
        {
            settings.Beside = MatrixRowsBeside.Contracts;
            settings.Filters["Contract"] = Before;
        }),
        ("newest without data and a mandatory link", settings =>
        {
            settings.Beside = MatrixRowsBeside.Contracts;
            settings.Filters["Contract"] = new(KeepNewest: 2, DropData: true);
        }),
        ("kept by hand and a mandatory link", settings =>
        {
            settings.Beside = MatrixRowsBeside.Contracts;
            settings.Kept.Add(new("Contract", 2, true));
            settings.Targets["Contract"] = 2;
        }),
        ("kept by hand without data and a mandatory link", settings =>
        {
            settings.Beside = MatrixRowsBeside.Contracts;
            settings.Kept.Add(new("Contract", 2, false));
            settings.Targets["Contract"] = 2;
        }),
        ("data of a kept record and a mandatory link", settings =>
        {
            settings.Beside = MatrixRowsBeside.Contracts;
            settings.Kept.Add(new("Account", 3, true));
        }),
        ("repoint and drop", settings =>
        {
            settings.Kept.Add(new("Account", 2, false));
            settings.Kept.Add(new("Contact", 9, false));
            settings.Kept.Add(new("SysAdminUnit", 6, false));
            settings.Targets["Account"] = 2;
            settings.Targets["Contact"] = 9;
            settings.Targets["SysAdminUnit"] = 6;
            settings.Filters["Activity"] = new(KeepNewest: 60);
        }),
        ("repoint of orders and held children", settings =>
        {
            settings.Kept.Add(new("Order", 7, true));
            settings.Targets["Order"] = 7;
            settings.Beside = MatrixRowsBeside.RemindersOfOrders;
            settings.Filters["Reminding"] = new(KeepNewest: 60);
        }),
        ("held rows that name their record without a key", settings =>
        {
            settings.Beside = MatrixRowsBeside.RemindersOfOrders;
            settings.Filters["Reminding"] = new(KeepNewest: 60);
            settings.Filters["Lead"] = new(KeepNewest: 60);
        }),
        ("data of a kept record that names another one without a key", settings => settings.Beside = MatrixRowsBeside.RemindersOfOrders),
        ("rows with an empty identifier", settings => settings.Beside = MatrixRowsBeside.EmptyIdentifiers),
        ("data of a kept record in a table without identifiers", settings => settings.Beside = MatrixRowsBeside.SecondLinksOfATableWithoutId),
        ("no target for contacts and users", settings =>
        {
            settings.Targets.Remove("Contact");
            settings.Targets.Remove("SysAdminUnit");
        }),
        ("kept orders without a target", settings =>
        {
            settings.Kept.Add(new("Order", 7, true));
            settings.Targets.Remove("Order");
        }),
        ("a condition on images", settings => settings.Filters["SysImage"] = Before),
        ("a condition on a table without identifiers", settings => settings.Filters["ContactInFolder"] = new(MaxRows: 5)),
        ("kept chart row under deleted ones", settings =>
        {
            settings.Kept.Add(new("AccountOrganizationChart", 60, true));
            settings.Targets["AccountOrganizationChart"] = 60;
            settings.Actions["AccountOrganizationChart"] = CleanupOverrideAction.Empty;
        }),
        ("chart emptied whole", settings => settings.Actions["AccountOrganizationChart"] = CleanupOverrideAction.Empty),
        ("chart with a limit", settings =>
        {
            settings.Actions["AccountOrganizationChart"] = CleanupOverrideAction.Empty;
            settings.Filters["AccountOrganizationChart"] = new(MaxRows: 30);
        }),
        ("types of accounts emptied", settings =>
        {
            settings.Roots = ["Contact"];
            settings.Actions["AccountType"] = CleanupOverrideAction.Empty;
            settings.Filters["Account"] = new(KeepNewest: 6);
        }),
        ("orphans and kept tables", settings =>
        {
            settings.CollectOrphans = true;
            settings.Actions["Lead"] = CleanupOverrideAction.Keep;
            settings.Actions["Invoice"] = CleanupOverrideAction.Keep;
            settings.Roots = ["Contact"];
            settings.Actions["Order"] = CleanupOverrideAction.Keep;
        }),
        ("orphans beside a record kept by hand", settings =>
        {
            settings.CollectOrphans = true;
            settings.Kept.Add(new("Lead", 16, true));
            settings.Targets["Lead"] = 16;
        }),
        ("orphans held by a condition", settings =>
        {
            settings.CollectOrphans = true;
            settings.Filters["Lead"] = new(KeepNewest: 60);
            settings.Filters["Reminding"] = Before;
        }),
        ("users with conditions", settings =>
        {
            settings.Filters["SysAdminUnit"] = new(KeepNewest: 20, DropData: true);
            settings.Kept.Add(new("SysAdminUnit", 6, true));
        }),
        ("users with a limit", settings => settings.Filters["SysAdminUnit"] = new(MaxRows: 7)),
        ("users kept whole", settings => settings.Actions["SysAdminUnit"] = CleanupOverrideAction.Keep),
        ("a limit above the number of rows", settings =>
        {
            settings.Filters["Account"] = new(MaxRows: 1000, KeepNewest: 3, DropData: true);
            settings.Filters["Contact"] = new(MaxRows: 1000);
        }),
        ("loops between tables held without data", settings =>
        {
            settings.Filters["Case"] = new(KeepNewest: 30, DropData: true);
            settings.Filters["Problem"] = new(KeepNewest: 12);
        }),
        ("a limit inside a cycle of tables", settings =>
        {
            settings.Filters["Account"] = new(KeepNewest: 12, DropData: true);
            settings.Filters["Case"] = new(MaxRows: 9);
        }),
        ("shared limits down a chain", settings =>
        {
            settings.Filters["Account"] = new(KeepNewest: 12, DropData: true);
            settings.Filters["Order"] = new(MaxRows: 20);
            settings.Filters["Invoice"] = new(MaxRows: 4);
            settings.Filters["InvoiceProduct"] = new(MaxRows: 3);
        }),
        ("a child held under a parent without its data", settings =>
        {
            settings.Filters["Account"] = new(KeepNewest: 12, DropData: true);
            settings.Filters["Order"] = new(KeepNewest: 50, DropData: true);
            settings.Filters["Activity"] = Before with { MaxRows = 25 };
        }),
        ("a kept table whose rows must point at a deleted record", settings => settings.Actions["AccountCommunication"] = CleanupOverrideAction.Keep),
        ("kept tables whose links may be empty", settings =>
        {
            settings.Actions["Opportunity"] = CleanupOverrideAction.Keep;
            settings.Actions["SysCalendar"] = CleanupOverrideAction.Keep;
            settings.Actions["AccountCategoryRule"] = CleanupOverrideAction.Keep;
        }),
        ("a kept table with nowhere to move a mandatory link", settings => settings.Actions["Invoice"] = CleanupOverrideAction.Keep),
        ("kept tables with nowhere to move mandatory links, one under another", settings =>
        {
            settings.Actions["Invoice"] = CleanupOverrideAction.Keep;
            settings.Actions["InvoiceProduct"] = CleanupOverrideAction.Keep;
            settings.Actions["ActivityParticipant"] = CleanupOverrideAction.Keep;
            settings.Filters["Order"] = Before;
        }),
        ("targets chosen by hand and kept tables", settings =>
        {
            settings.ChooseTargets();
            settings.Actions["Invoice"] = CleanupOverrideAction.Keep;
            settings.Actions["Opportunity"] = CleanupOverrideAction.Keep;
            settings.Actions["SysCalendar"] = CleanupOverrideAction.Keep;
            settings.Actions["AccountCommunication"] = CleanupOverrideAction.Keep;
            settings.Actions["SysContactRight"] = CleanupOverrideAction.Keep;
        }),
        ("targets chosen by hand and held rows", settings =>
        {
            settings.ChooseTargets();
            settings.Beside = MatrixRowsBeside.Contracts | MatrixRowsBeside.RemindersOfOrders;
            settings.Filters["Activity"] = new(KeepNewest: 60);
            settings.Filters["Reminding"] = new(KeepNewest: 60);
            settings.Filters["Contract"] = Before;
        }),
        ("a limit on a root whose rows also go with another root", settings =>
        {
            settings.Filters["Contact"] = new(MaxRows: 12);
            settings.Filters["Order"] = new(MaxRows: 10);
            settings.Roots = ["Account", "Contact", "Order"];
        }),
        ("data of a kept record in an emptied table", settings =>
        {
            settings.Kept.Add(new("Account", 3, true));
            settings.Actions["Order"] = CleanupOverrideAction.Empty;
            settings.Actions["Activity"] = CleanupOverrideAction.Empty;
        }),
        ("data of a kept record whose table is outside the plan", settings =>
        {
            settings.Roots = ["Contact", "Order"];
            settings.Kept.Add(new("Account", 3, true));
            settings.Actions["Opportunity"] = CleanupOverrideAction.Empty;
        }),
        ("data of a record kept in a table marked to keep", settings =>
        {
            settings.Actions["Activity"] = CleanupOverrideAction.Keep;
            settings.Kept.Add(new("Activity", 11, true));
            settings.Targets["Activity"] = 11;
        }),
        ("rows with an empty identifier in a table emptied whole", settings =>
        {
            settings.Beside = MatrixRowsBeside.EmptyIdentifiers;
            settings.Actions["ContactCareer"] = CleanupOverrideAction.Empty;
            settings.Kept.Add(new("Account", 1, false));
            settings.Kept.Add(new("Contact", 1, false));
        }),
        ("rows with an empty identifier under a condition", settings =>
        {
            settings.Beside = MatrixRowsBeside.EmptyIdentifiers;
            settings.Filters["ContactCareer"] = Before;
        }),
        ("orphans in a kept table with authors that do not exist", settings =>
        {
            settings.CollectOrphans = true;
            settings.Actions["Lead"] = CleanupOverrideAction.Keep;
        }),
        ("a condition on a table outside the plan", settings =>
        {
            settings.Roots = ["Contact", "Order"];
            settings.Filters["Account"] = new(KeepNewest: 3);
        }),
        ("a condition without data on a table outside the plan", settings =>
        {
            settings.Roots = ["Contact", "Order"];
            settings.Filters["Account"] = new(KeepNewest: 3, DropData: true);
        }),
        ("a condition on a table marked to keep", settings =>
        {
            settings.Actions["Activity"] = CleanupOverrideAction.Keep;
            settings.Filters["Activity"] = Before;
        }),
        ("a record kept by hand in a kept table and a mandatory link", settings =>
        {
            settings.Beside = MatrixRowsBeside.Contracts;
            settings.Actions["Contract"] = CleanupOverrideAction.Keep;
            settings.Kept.Add(new("Contract", 2, true));
            settings.Targets["Contract"] = 2;
        }),
        ("links of records kept by hand that name nothing", settings =>
        {
            settings.Roots = ["Contact"];
            settings.CollectOrphans = true;
            foreach (int number in new[] { 12, 16, 21 })
            {
                settings.Kept.Add(new("Lead", number, number != 16));
            }

            settings.Kept.Add(new("Invoice", 5, true));
            settings.Targets["Lead"] = 12;
            settings.Targets["Invoice"] = 5;
        }),
        ("a chain of mandatory links above a record kept by hand, in a root", settings =>
        {
            settings.Roots = ["Account", "Contact", "Order"];
            settings.Kept.Add(new("InvoiceProductTax", 10, true));
        }),
        ("a chain of mandatory links above a record kept by hand without its data, in emptied tables", settings =>
        {
            settings.Actions["Order"] = CleanupOverrideAction.Empty;
            settings.Actions["Invoice"] = CleanupOverrideAction.Empty;
            settings.Kept.Add(new("InvoiceProductTax", 10, false));
        }),
        ("records named by rows that stay are not counted by a limit", settings =>
        {
            settings.Roots = ["Order"];
            settings.Filters["Order"] = new(MaxRows: 10);
            settings.Filters["Contract"] = Before;
            settings.Beside = MatrixRowsBeside.Contracts;
        }),
        ("a target that must name a record of its own", settings =>
        {
            settings.Kept.Add(new("Invoice", 10, true));
            settings.Targets["Invoice"] = 10;
            settings.Actions["InvoiceProduct"] = CleanupOverrideAction.Keep;
        }),
        ("a root marked to keep", settings =>
        {
            settings.Roots = ["Account", "Order"];
            settings.Actions["Order"] = CleanupOverrideAction.Keep;
        }),
        ("localization follows an emptied table", settings =>
        {
            settings.Roots = ["Contact"];
            settings.Actions["Order"] = CleanupOverrideAction.Empty;
        }),
        ("most rows stay", settings =>
        {
            settings.Roots = ["Account"];
            settings.Filters["Account"] = new(KeepNewest: 13);
            settings.On(new(CleanupDateOperator.Before, Border.AddDays(-200)), "Contact", "Order", "Activity", "AccountCommunication");
            settings.On(new(CleanupDateOperator.Before, Border.AddDays(-200)), OtherTables);
        }),
        ("a few rows on one day", settings =>
        {
            settings.On(OnTheDay, "Account", "Contact", "Order", "Activity", "AccountCommunication", "SysAccountRight");
            settings.On(OnTheDay, OtherTables);
        }),
        ("not unique identifiers under a condition", settings => settings.Filters["ContactCareer"] = new(KeepNewest: 25)),
        ("not unique identifiers under a kept contact", settings =>
        {
            settings.Filters["Contact"] = new(KeepNewest: 25);
            settings.Filters["ContactCareer"] = Before with { DropData = true };
        }),
        ("logs held by a condition", settings =>
        {
            settings.EmptyLogs = true;
            settings.Filters["IntegrationLog"] = new(KeepNewest: 90);
            settings.Filters["Opportunity"] = new(KeepNewest: 100);
        }),
        ("temporal and triggered tables keep most rows", settings =>
        {
            settings.Filters["AccountAddress"] = new(KeepNewest: 110);
            settings.Filters["AccountCommunication"] = new(KeepNewest: 140);
            settings.Filters["Opportunity"] = new(KeepNewest: 90);
        })
    ];

    private static readonly Lazy<(List<MatrixSettings> Sets, int Pairs)> Built = new(Build);

    public static IReadOnlyList<MatrixSettings> Sets => Built.Value.Sets;

    public static string Coverage
    {
        get
        {
            var sets = Built.Value.Sets;
            return $"{sets.Count} sets: {Named.Length} named and {sets.Count - Named.Length} generated with the seed {Seed}; {Factors.Length} settings with {Factors.Sum(factor => factor.Values.Length)} values, {Built.Value.Pairs} pairs of values, every pair is met at least once";
        }
    }

    public static (int Expected, int Met) CountPairs()
    {
        var met = new HashSet<string>();
        foreach (var labels in Sets.Select(settings => settings.Labels).Where(labels => labels.Count > 0))
        {
            for (int one = 0; one < labels.Count; one++)
            {
                for (int other = one + 1; other < labels.Count; other++)
                {
                    met.Add(labels[one] + " & " + labels[other]);
                }
            }
        }

        int expected = 0;
        for (int one = 0; one < Factors.Length; one++)
        {
            for (int other = one + 1; other < Factors.Length; other++)
            {
                expected += Factors[one].Values.Length * Factors[other].Values.Length;
            }
        }

        return (expected, met.Count);
    }

    private static void ChooseTargets(this MatrixSettings settings)
    {
        settings.Kept.Add(new("Account", 2, true));
        settings.Kept.Add(new("Contact", 9, true));
        settings.Kept.Add(new("Order", 7, true));
        settings.Targets["Account"] = 2;
        settings.Targets["Contact"] = 9;
        settings.Targets["Order"] = 7;
    }

    private static Value Pick(string table, int number, bool keepsData)
    {
        return new Value(keepsData ? "with data" : "without data", settings =>
        {
            settings.Kept.Add(new(table, number, keepsData));
            settings.Targets.TryAdd(table, number);
        });
    }

    private static Factor Picks(string table, int number)
    {
        return new Factor(table + " by hand", new Value("none", _ => { }), Pick(table, number, true), Pick(table, number, false));
    }

    private static Factor Filter(string table, params (string Name, CleanupRowFilter Filter)[] filters)
    {
        return new Factor("condition of " + table, [new Value("none", _ => { }), .. filters.Select(filter => new Value(filter.Name, settings => settings.Filters[table] = filter.Filter))]);
    }

    private static Value OnTheOthers(string name, CleanupRowFilter filter)
    {
        return new Value(name, settings => settings.On(filter, OtherTables));
    }

    private static void On(this MatrixSettings settings, CleanupRowFilter filter, params string[] tables)
    {
        foreach (string table in tables)
        {
            settings.Filters[table] = filter;
        }
    }

    private static Factor Action(string table, params CleanupOverrideAction[] actions)
    {
        return new Factor("decision of " + table, [new Value("auto", _ => { }), .. actions.Select(action => new Value(action.ToString(), settings => settings.Actions[table] = action))]);
    }

    private static (List<MatrixSettings> Sets, int Pairs) Build()
    {
        var sets = new List<MatrixSettings>();
        foreach (var (name, apply) in Named)
        {
            var settings = new MatrixSettings { Name = name };
            apply(settings);
            settings.Finish();
            sets.Add(settings);
        }

        var left = new HashSet<(int Factor, int Value, int OtherFactor, int OtherValue)>();
        for (int one = 0; one < Factors.Length; one++)
        {
            for (int other = one + 1; other < Factors.Length; other++)
            {
                for (int value = 0; value < Factors[one].Values.Length; value++)
                {
                    for (int otherValue = 0; otherValue < Factors[other].Values.Length; otherValue++)
                    {
                        left.Add((one, value, other, otherValue));
                    }
                }
            }
        }

        int pairs = left.Count;
        var random = new Random(Seed);
        while (left.Count > 0)
        {
            int[]? best = null;
            int bestCount = -1;
            for (int attempt = 0; attempt < 30; attempt++)
            {
                int[] row = Candidate(left, random);
                int count = PairsOf(row).Count(left.Contains);
                if (count > bestCount)
                {
                    (best, bestCount) = (row, count);
                }
            }

            foreach (var pair in PairsOf(best!))
            {
                left.Remove(pair);
            }

            var settings = new MatrixSettings { Name = "pairs " + (sets.Count - Named.Length + 1) };
            for (int factor = 0; factor < Factors.Length; factor++)
            {
                var value = Factors[factor].Values[best![factor]];
                value.Apply(settings);
                settings.Labels.Add($"{Factors[factor].Name}: {value.Name}");
            }

            settings.Finish();

            sets.Add(settings);
        }

        return (sets, pairs);
    }

    private static int[] Candidate(HashSet<(int Factor, int Value, int OtherFactor, int OtherValue)> left, Random random)
    {
        var row = Enumerable.Repeat(-1, Factors.Length).ToArray();
        var start = left.ElementAt(random.Next(Math.Min(left.Count, 50)));
        row[start.Factor] = start.Value;
        row[start.OtherFactor] = start.OtherValue;
        foreach (int factor in Enumerable.Range(0, Factors.Length).Where(factor => row[factor] < 0).OrderBy(_ => random.Next()).ToList())
        {
            int best = 0;
            int bestCount = -1;
            foreach (int value in Enumerable.Range(0, Factors[factor].Values.Length).OrderBy(_ => random.Next()))
            {
                int count = Enumerable.Range(0, Factors.Length).Count(other => row[other] >= 0
                    && left.Contains(other < factor ? (other, row[other], factor, value) : (factor, value, other, row[other])));
                if (count > bestCount)
                {
                    (best, bestCount) = (value, count);
                }
            }

            row[factor] = best;
        }

        return row;
    }

    private static IEnumerable<(int, int, int, int)> PairsOf(int[] row)
    {
        for (int one = 0; one < row.Length; one++)
        {
            for (int other = one + 1; other < row.Length; other++)
            {
                yield return (one, row[one], other, row[other]);
            }
        }
    }
}
