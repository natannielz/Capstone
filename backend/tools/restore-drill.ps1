# Q09/J15 timed restore drill on a synthetic database (docs/runbooks/restore-drill.md).
# Starts a throwaway local mongod, applies the full schema, creates synthetic identity keys (Data Protection key ring,
# provenance seal ring, certificate), seeds synthetic rows, evidence objects and one record protected and sealed with those
# keys, captures a manifest, stops cleanly, copies database, evidence and key directories as one set (backup), copies them
# again (restore), starts a node and the built API on the restored copy, verifies and reads the protected record back.
# Never touches the development database on 27028 or real data; deletes only the synthetic set it created.
param(
    [Parameter(Mandatory)][string]$MongodPath,
    [string]$DotnetPath = './.tools/dotnet10/dotnet.exe',
    [string]$Work = "tmp/restore-drill/$(Get-Date -Format 'yyyyMMdd-HHmmss')",
    [int]$Port = 27091,
    [int]$Documents = 20000,
    [int]$EvidenceObjects = 200,
    [string]$ArtifactsPath = 'tmp/restore-drill/artifacts'
)
$ErrorActionPreference = 'Stop'
Set-Location (Resolve-Path "$PSScriptRoot/../..")
foreach ($project in 'backend/tools/UnitToko.RestoreDrill/UnitToko.RestoreDrill.csproj', 'backend/src/UnitToko.Api/UnitToko.Api.csproj') {
    & $DotnetPath build $project --configuration Release --artifacts-path $ArtifactsPath --nologo -m:1 -nodeReuse:false -v:q
    if ($LASTEXITCODE -ne 0) { throw "$project did not build." }
}
$tool = Join-Path $ArtifactsPath 'bin/UnitToko.RestoreDrill/release/UnitToko.RestoreDrill.dll'
$api = Join-Path $ArtifactsPath 'bin/UnitToko.Api/release/UnitToko.Api.dll'
& $DotnetPath $tool drill --mongod (Resolve-Path $MongodPath).Path --work $Work --port $Port --documents $Documents --evidence-objects $EvidenceObjects --api $api
exit $LASTEXITCODE
