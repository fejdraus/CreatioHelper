# SqlClient publishing

Desktop, CLI and the published MSSQL integration probe import
`SqlClientPublishing.props`. Trimming remains enabled when requested by the
publish profile. Nothing in this file roots whole assemblies or disables trim
analysis globally.

Windows native SNI passes `object` fields in its TLS authentication structure.
Disabling built-in COM in a trimmed JIT build causes `TypeLoadException` in
`SNIAddProviderWrapper` before a SQL query can execute. Built-in COM is therefore
retained for JIT builds. Native AOT has separate restrictions and does not get
this override.

The .NET runtime also reports IL2026 for
`Internal.Runtime.InteropServices.ComActivator.GetClassFactoryForTypeInternal`,
the entry point for activating managed classes as COM servers. These applications
do not export managed COM servers (`EnableComHosting` is not enabled). The XML
file attaches one `UnconditionalSuppressMessage` annotation to this exact method
during linking. It does not replace runtime code or suppress other IL2026 calls.
It is a reviewed warning exception, not a claim that COM-server activation is
trim safe. The exception applies only to trimmed Windows .NET 10 JIT builds and
is disabled if COM hosting is enabled. Revisit it if the application starts
exporting COM servers or changes runtime versions.

The SDK's `_ILLinkSuppressions` input passes the external annotations through
`--link-attributes`; the XML is not a root descriptor and does not keep extra
types. See the [.NET linker annotation format](https://github.com/dotnet/runtime/blob/main/docs/tools/illink/data-formats.md#custom-attributes-annotations-format).

Verify the actual published connection, including TLS and product detection:

```powershell
./tests/run_mssql_publish_smoke.ps1 -SitePath 'R:\Web\MySite' -ExpectedProduct 'Sales Enterprise'
```

The DataGrid and SqlClient package warnings are independent and remain visible.
