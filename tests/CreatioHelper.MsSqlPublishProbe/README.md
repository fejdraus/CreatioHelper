# Published MSSQL product check

Run on Windows against an existing Creatio site:

```powershell
./tests/run_mssql_publish_smoke.ps1 -SitePath 'R:\Web\MySite' -ExpectedProduct 'Sales Enterprise'
```

`ExpectedProduct` is optional. The check reads `ConnectionStrings.config` at run
time, opens MSSQL, executes `SELECT 1`, then calls the application's real
`CreatioProductReader`. It never changes the site or database and redacts the
connection string and credentials from exception output.

The script publishes a self-contained Windows x64 executable with trimming,
ReadyToRun, single-file bundling and native library extraction, matching the
Rider publishing settings that exposed the regression. The probe shares
`build/SqlClientPublishing.props` with Desktop and CLI. Native SNI's TLS
marshalling fails with `TypeLoadException` in `SNIAddProviderWrapper` if built-in
COM is removed from this trimmed JIT executable. A successful compile alone does
not catch this; the published EXE must open an actual encrypted SQL connection.

This is an opt-in integration probe, separate from the solution's ordinary unit
tests. Output is under `artifacts/mssql-publish-smoke`. Native AOT has different
interop restrictions and is not covered by this trimmed JIT check.
