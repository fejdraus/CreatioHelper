using CreatioHelper.Domain.Enums;

namespace CreatioHelper.Domain.Entities.Cleanup;

public enum CleanupToolKind { Truncate, Carry, DeleteById, DeleteTop }

public sealed record CleanupToolInfo(CleanupToolKind Kind, CleanupStrategy Strategy, string Name, string Requirements, string Cost);

public enum CleanupSqlFeature { TemporalMetadata, DropIfExists, GraphMetadata, LedgerMetadata }

public sealed record CleanupToolCheck(CleanupStrategy Strategy, bool Allowed, string Reason, string? Name = null, CleanupToolKind Kind = CleanupToolKind.DeleteTop);

public sealed record CleanupToolChoice(CleanupStrategy Strategy, string Reason, IReadOnlyList<CleanupToolCheck> Checks, string? IdIndex = null)
{
    public string Describe() => $"{Strategy}{(IdIndex is null ? "" : $" via Id index {IdIndex}")}: {Reason}; " + string.Join("; ", Checks.Where(tool => !tool.Allowed).Select(tool => $"{tool.Name ?? tool.Strategy.ToString()} unavailable: {tool.Reason}"));
}

public static class CleanupToolCatalog
{
    public const int MinSqlMajor = 13;

    public static bool Supports(CleanupEngineCapabilities engine, CleanupSqlFeature feature)
    {
        if (!string.Equals(engine.Engine, "Microsoft SQL Server", StringComparison.OrdinalIgnoreCase)
            || !int.TryParse(engine.Version.Split('.')[0], out int major))
        {
            return false;
        }
        int minimum = feature switch
        {
            CleanupSqlFeature.GraphMetadata => 14,
            CleanupSqlFeature.LedgerMetadata => 16,
            CleanupSqlFeature.TemporalMetadata or CleanupSqlFeature.DropIfExists => 13,
            _ => int.MaxValue
        };
        return major >= minimum;
    }

    public static IReadOnlyList<CleanupToolInfo> Tools { get; } = Array.AsReadOnly(new[]
    {
        new CleanupToolInfo(CleanupToolKind.Truncate, CleanupStrategy.Truncate, "TRUNCATE TABLE",
            "SQL Server 2016+; all rows go; ALTER permission; no required DELETE trigger, indexed view, replication, CDC, temporal history, memory-optimized/graph/ledger table or protected hierarchy; incoming keys are handled and restored",
            "deallocates pages; preferred when no rows stay"),
        new CleanupToolInfo(CleanupToolKind.Carry, CleanupStrategy.Carry, "copy survivors, TRUNCATE, restore survivors",
            "all TRUNCATE requirements; at most half the rows stay; no rowversion/generated column whose value cannot be restored; INSERT triggers are suspended transactionally while survivors are restored",
            "copies only survivors in one transaction; temporary data and log space are required"),
        new CleanupToolInfo(CleanupToolKind.DeleteById, CleanupStrategy.Batches, "DELETE by Id ranges in committed batches",
            "SQL Server 2016+; DELETE and SELECT permissions; more than one batch; a clustered unfiltered index begins with Id, or another Id index after a trigger refuses rows; required triggers and foreign-key actions remain effective",
            "advances through Id ranges instead of rereading the beginning of a large table"),
        new CleanupToolInfo(CleanupToolKind.DeleteTop, CleanupStrategy.Batches, "DELETE TOP in committed batches",
            "SQL Server 2016+; DELETE permission; required triggers and foreign-key actions remain effective; protected hierarchies are processed from leaves",
            "deletes from the beginning of the remaining row set; avoids nonclustered range scans")
    });

    public static string? WhyUnsupported(CleanupEngineCapabilities engine)
    {
        if (!string.Equals(engine.Engine, "Microsoft SQL Server", StringComparison.OrdinalIgnoreCase))
        {
            return $"no cleanup executor is registered for {engine.Engine}";
        }
        if (!int.TryParse(engine.Version.Split('.')[0], out int major))
        {
            return "the SQL Server version is unknown; tool compatibility cannot be established";
        }
        return major < MinSqlMajor
            ? $"the cleanup executor requires SQL Server 2016 (13.x) or later; found {engine.Version}"
            : null;
    }

    public static CleanupToolChoice Choose(CleanupEngineCapabilities engine, CleanupTableRows rows,
        CleanupTableStay stay, CleanupTableTraits traits, string? previousRefusal = null, int batchSize = 20000, bool triggerRefused = false)
    {
        if (rows.Standing < 0 || rows.Going < 0 || rows.Going > rows.Standing)
        {
            throw new ArgumentOutOfRangeException(nameof(rows));
        }
        string? unsupported = WhyUnsupported(engine);
        List<string> fastBlocks = [];
        void Block(bool condition, string reason)
        {
            if (condition)
            {
                fastBlocks.Add(reason);
            }
        }
        if (unsupported is not null)
        {
            fastBlocks.Add(unsupported);
        }
        if (previousRefusal is not null)
        {
            fastBlocks.Add(previousRefusal);
        }
        if (traits.WhyOnlyBatches is not null)
        {
            fastBlocks.Add(traits.WhyOnlyBatches);
        }
        Block(traits.HasLiveDeleteTrigger, "a live delete trigger has to see every row that goes");
        Block(traits.HasIndexedView, "an indexed view reads the table");
        Block(traits.IsReplicated, "the table is replicated");
        Block(traits.IsTrackedByCdc, "change data capture reads the table");
        Block(traits.IsTemporal, "the table keeps its history");
        Block(traits.IsMemoryOptimized, "the table is memory optimized");
        Block(traits.IsGraphOrLedger, "the table uses graph or ledger storage");
        Block(!traits.CanAlter, "ALTER permission is required for TRUNCATE and schema restoration");
        Block(stay.RowsAbove > 0, "protected hierarchy: parents of surviving rows must stay");
        Block(traits.KeepIncomingKeys, "an incoming foreign key cannot be dropped with the current permissions");
        Block(!traits.CanSelect, "SELECT permission is required to measure and verify the operation");
        long staying = rows.Standing - rows.Going;
        List<string> truncateBlocks = [.. fastBlocks];
        if (staying > 0)
        {
            truncateBlocks.Add($"{staying:N0} row(s) must stay");
        }
        List<string> carryBlocks = [.. fastBlocks];
        if (staying == 0)
        {
            carryBlocks.Add("no survivors need copying; use TRUNCATE");
        }
        if (traits.CannotRestoreValues)
        {
            carryBlocks.Add("rowversion or generated column values cannot be restored exactly");
        }
        if (!traits.CanInsert)
        {
            carryBlocks.Add("INSERT permission is required to restore survivors");
        }
        if (!traits.CanCreateCopy)
        {
            carryBlocks.Add("CREATE TABLE and ALTER schema permissions are required for the survivor copy");
        }
        if (staying > rows.Going)
        {
            carryBlocks.Add("more than half of the rows stay");
        }
        List<string> batchBlocks = [];
        if (unsupported is not null)
        {
            batchBlocks.Add(unsupported);
        }
        if (!traits.CanDelete)
        {
            batchBlocks.Add("DELETE permission is missing");
        }
        if (!traits.CanSelect)
        {
            batchBlocks.Add("SELECT permission is required to measure and verify the operation");
        }
        string? index = traits.IdIndex ?? (triggerRefused ? traits.OtherIdIndex : null);
        List<string> walkBlocks = [.. batchBlocks];
        if (index is null)
        {
            walkBlocks.Add("no clustered Id index; another Id index is used only after a trigger refuses rows");
        }
        if (rows.Going <= batchSize)
        {
            walkBlocks.Add("one batch is sufficient; range discovery adds unnecessary work");
        }
        static string Explain(List<string> reasons, string allowed) => reasons.Count == 0 ? allowed : string.Join("; ", reasons);
        var tools = Tools.Select(tool =>
        {
            var (blocks, allowed) = tool.Kind switch
            {
                CleanupToolKind.Truncate => (truncateBlocks, "all rows go and page deallocation is allowed"),
                CleanupToolKind.Carry => (carryBlocks, $"only {staying:N0} survivor(s) need copying"),
                CleanupToolKind.DeleteById => (walkBlocks, "advance through Id ranges instead of restarting each batch"),
                CleanupToolKind.DeleteTop => (batchBlocks, "row deletion preserves required triggers and constraints"),
                _ => throw new InvalidOperationException($"Cleanup tool {tool.Name} has no eligibility rule")
            };
            return new CleanupToolCheck(tool.Strategy, blocks.Count == 0, Explain(blocks, allowed), tool.Name, tool.Kind);
        }).ToArray();
        var selected = tools.FirstOrDefault(tool => tool.Allowed)
            ?? throw new NotSupportedException(string.Join("; ", tools.Select(tool => $"{tool.Strategy}: {tool.Reason}")));
        return new CleanupToolChoice(selected.Strategy, selected.Reason, tools,
            selected.Kind == CleanupToolKind.DeleteById ? index : null);
    }

    public static bool MaySuspendTrigger(string table, string trigger, IEnumerable<CleanupTriggerDecision> rules)
        => rules.Any(permission => permission.IsEnabled && permission.MayBeDisabled && !permission.IsInsteadOf
            && string.Equals(permission.Table, table, StringComparison.OrdinalIgnoreCase)
            && string.Equals(permission.Trigger, trigger, StringComparison.OrdinalIgnoreCase));
}
