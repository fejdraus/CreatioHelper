using System;
using System.Collections.Generic;
using CreatioHelper.Domain.Entities;

namespace CreatioHelper.Domain.Entities.Cleanup;

public sealed record SchemaIntrospectionResult(
    string Database,
    string ServerVersion,
    DateTimeOffset TakenAt,
    string SchemaFingerprint,
    CreatioProductInfo Product,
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
    IReadOnlyList<string> BlobStores,
    CleanupEngineCapabilities? Engine = null);

public sealed record OrphanSweepEstimate(
    int EnabledForeignKeys,
    int ProbedForeignKeys,
    double ProbeSeconds,
    double EstimatedTotalSeconds);
