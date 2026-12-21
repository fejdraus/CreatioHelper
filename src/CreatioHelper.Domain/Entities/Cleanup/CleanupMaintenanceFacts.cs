using System.Collections.Generic;
using System.Linq;

namespace CreatioHelper.Domain.Entities.Cleanup;

public sealed record CleanupDatabaseFile(string Name, bool IsLog, long SizeMb, long UsedMb, bool GrowthDisabled);

public sealed record CleanupIndexRebuild(int Rebuilt, long Megabytes, IReadOnlyList<string> Failures);

public sealed record CleanupBrokerTable(string Name, long Megabytes);

public sealed record CleanupBrokerFootprint(bool Enabled, IReadOnlyList<CleanupBrokerTable> Tables)
{
    public long ConversationTablesMb => Tables.Sum(table => table.Megabytes);
}

public sealed record CleanupConversationCount(string State, long Count, bool Dead, bool Live);

public sealed record CleanupMaintenanceResult(string Status, IReadOnlyList<string> Notes);

public sealed record CleanupBrokerState(CleanupBrokerFootprint Footprint, IReadOnlyList<CleanupConversationCount>? Conversations, string? CountFailure);
