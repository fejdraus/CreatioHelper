namespace CreatioHelper.Domain.Entities.Cleanup;

public sealed record CleanupIndexOnColumn(string Table, string Column, string Index);

public sealed record CleanupFilteredIndex(string Table, string Column, string Index, string Filter);

public sealed record CleanupColumnRef(string Table, string Column);

public sealed record CleanupDatabaseSession(string Program, string HostName, int Sessions);

public sealed record CleanupDisconnectResult(int Closed, int Failed);

public sealed record CleanupForeignKeyEnd(string ChildTable, string ChildColumn, string ParentTable, bool IsNullable, int ColumnCount);
