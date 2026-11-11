using System;
using System.Collections.Generic;

namespace CreatioHelper.Domain.Entities.Cleanup;

public sealed record SchemaIntrospectionResult(
    string Database,
    string ServerVersion,
    DateTimeOffset TakenAt,
    string SchemaFingerprint,
    CleanupProductInfo Product,
    CleanupDecisionProfile? ProductProfile,
    IReadOnlyList<CleanupTableInfo> Tables,
    IReadOnlyList<CleanupSectionInfo> Sections,
    IReadOnlyList<CleanupForeignKeyInfo> ForeignKeys,
    IReadOnlyList<CleanupTriggerInfo> Triggers,
    IReadOnlyList<CleanupGuidColumnInfo> GuidColumns,
    IReadOnlyList<CleanupPolymorphicPair> PolymorphicPairs,
    IReadOnlyList<PersonalDataCarrierInfo> PersonalDataCarriers,
    OrphanSweepEstimate OrphanSweep,
    SysImageBreakdown Images,
    IReadOnlyList<string> BlobStores);

public sealed record OrphanSweepEstimate(
    int EnabledForeignKeys,
    int ProbedForeignKeys,
    double ProbeSeconds,
    double EstimatedTotalSeconds);
