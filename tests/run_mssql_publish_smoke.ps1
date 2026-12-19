<#
.SYNOPSIS
Publishes the actual MSSQL product reader with the Rider single-file/trim/R2R
settings, then verifies SELECT 1 and product detection against an existing site.
Only reads the site's ConnectionStrings.config and database; never changes them.
#>
param(
    [Parameter(Mandatory = $true)]
    [string]$SitePath,
    [string]$ExpectedProduct
)

$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'This regression check exercises native SNI on Windows.' }

$probeRoot = Split-Path $PSScriptRoot -Parent
$probeProject = Join-Path $PSScriptRoot 'CreatioHelper.MsSqlPublishProbe/CreatioHelper.MsSqlPublishProbe.csproj'
$probeOutput = Join-Path $probeRoot 'artifacts/mssql-publish-smoke'
$probeLog = Join-Path $probeRoot 'artifacts/mssql-publish-smoke.log'
New-Item -ItemType Directory -Path (Split-Path $probeLog -Parent) -Force | Out-Null
dotnet publish $probeProject -c Release -r win-x64 --self-contained true `
    -p:PublishTrimmed=true -p:PublishReadyToRun=true -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true -o $probeOutput --verbosity minimal *> $probeLog
if ($LASTEXITCODE -ne 0) {
    Get-Content -LiteralPath $probeLog -Tail 25
    throw "Probe publication failed: $LASTEXITCODE"
}
if (Select-String -LiteralPath $probeLog -Pattern 'warning IL2026.*ComActivator.GetClassFactoryForTypeInternal' -Quiet) {
    throw "The reviewed COM activation warning reappeared; see $probeLog"
}
Write-Output "Publish log: $probeLog"

$probeArguments = @($SitePath)
if ($ExpectedProduct) { $probeArguments += $ExpectedProduct }
& (Join-Path $probeOutput 'CreatioHelper.MsSqlPublishProbe.exe') @probeArguments
if ($LASTEXITCODE -ne 0) { throw "Published MSSQL product query failed: $LASTEXITCODE" }
