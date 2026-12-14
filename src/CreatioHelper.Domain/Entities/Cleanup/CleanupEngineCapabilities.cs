using System;
using System.Collections.Generic;
using System.Globalization;

namespace CreatioHelper.Domain.Entities.Cleanup;

public sealed record CleanupEngineCapabilities(
    string Engine,
    string Version,
    int MajorVersion,
    string Edition,
    bool IsEnterprise,
    bool CanTruncate,
    bool CanTruncatePartitions,
    bool CanSwitchPartition,
    bool CanRebuildIndexOnline,
    bool CanResumeIndexRebuild,
    bool CanDisableLockEscalation,
    int LockEscalationThreshold,
    bool TruncateNeedsConstraintDropped,
    bool SupportsDeleteLimit)
{
    public static CleanupEngineCapabilities Unknown { get; } = new(
        "unknown", "unknown", 0, "unknown", false,
        true, false, false, false, false, false, 0, true, true);

    public static CleanupEngineCapabilities ForMsSql(string version, int engineEdition, string edition)
    {
        int major = ReadMajor(version);
        bool enterprise = engineEdition == 3 || engineEdition == 5 || engineEdition == 8;
        bool partitioning = enterprise || major > 13 || (major == 13 && ReadBuild(version) >= 4001);
        return new CleanupEngineCapabilities(
            "Microsoft SQL Server",
            version,
            major,
            edition,
            enterprise,
            CanTruncate: true,
            CanTruncatePartitions: major >= 13 && partitioning,
            CanSwitchPartition: partitioning,
            CanRebuildIndexOnline: enterprise,
            CanResumeIndexRebuild: enterprise && major >= 14,
            CanDisableLockEscalation: major >= 10,
            LockEscalationThreshold: 5000,
            TruncateNeedsConstraintDropped: true,
            SupportsDeleteLimit: true);
    }

    private static int ReadMajor(string version)
    {
        string head = version.Split('.', 2)[0];
        return int.TryParse(head, NumberStyles.Integer, CultureInfo.InvariantCulture, out int major) ? major : 0;
    }

    private static int ReadBuild(string version)
    {
        var parts = version.Split('.');
        return parts.Length >= 3
            && int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int build)
                ? build
                : 0;
    }

    public string Describe()
    {
        return $"{Engine} {Version}, {Edition}";
    }

    public IReadOnlyList<string> WhatIsNotAvailable()
    {
        var missing = new List<string>();
        if (!CanTruncatePartitions)
        {
            missing.Add("truncating single partitions, which needs version 13 (2016) and an edition that carries partitioning");
        }

        if (!CanRebuildIndexOnline)
        {
            missing.Add("rebuilding an index while the table stays readable, which this edition does not carry");
        }

        if (!CanResumeIndexRebuild)
        {
            missing.Add("pausing and resuming an index rebuild, which needs version 14 (2017) and the Enterprise edition");
        }

        return missing;
    }
}
