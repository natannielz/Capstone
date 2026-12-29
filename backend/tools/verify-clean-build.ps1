# Q12 reproducible release build check (docs/runbooks/release-build.md).
# Builds the committed HEAD from a fresh git worktree with the pinned toolchain only: the .NET SDK from
# backend/global.json (rollForward disabled), Node 24 from frontend/package.json engines, and lockfile installs
# (npm ci). Nothing from the developer's working tree, caches of build output or removed legacy tooling is used.
param(
    [string]$DotnetPath = './.tools/dotnet10/dotnet.exe',
    # Node 24 (frontend/package.json engines). npm runs under this binary, and it leads PATH so `next build` uses it too.
    [Parameter(Mandatory)][string]$NodePath,
    [string]$NpmCli = 'C:/Program Files/nodejs/node_modules/npm/bin/npm-cli.js',
    [string]$Work = "tmp/clean-build/$(Get-Date -Format 'yyyyMMdd-HHmmss')",
    [ValidateSet('full', 'release1')][string]$Profile = 'full'
)
$ErrorActionPreference = 'Stop'
Set-Location (Resolve-Path "$PSScriptRoot/../..")
$repository = (Get-Location).Path
$dotnet = (Resolve-Path $DotnetPath).Path
$commit = (git rev-parse HEAD).Trim()
if (git status --porcelain --untracked-files=no -- backend frontend) { Write-Warning 'Tracked changes exist in the working tree; the check builds the committed HEAD, not them.' }
$tree = Join-Path $repository $Work
git worktree add --detach $tree $commit | Out-Null
$report = [ordered]@{ commit = $commit; startedAt = (Get-Date).ToUniversalTime().ToString('o'); profile = $Profile; steps = [ordered]@{} }
function Step([string]$name, [scriptblock]$body) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    & $body
    if ($LASTEXITCODE -ne 0) { throw "$name failed with exit code $LASTEXITCODE" }
    $report.steps[$name] = [int]$watch.Elapsed.TotalSeconds
}
try {
    Push-Location $tree
    $sdk = (Get-Content backend/global.json | ConvertFrom-Json).sdk.version
    $actual = (& $dotnet --version).Trim()
    if ($actual -ne $sdk) { throw "The pinned SDK is $sdk but $dotnet reports $actual" }
    $nodeExe = (Resolve-Path $NodePath).Path
    $env:PATH = (Split-Path $nodeExe) + ';' + $env:PATH
    function npm { & $nodeExe $NpmCli @args }
    $node = (& $nodeExe --version).Trim()
    if (-not $node.StartsWith('v24.')) { throw "Node 24 is pinned by frontend/package.json; found $node" }
    $report.sdk = $actual; $report.node = $node
    # No legacy toolchain may remain referenced by the build inputs.
    $legacy = git grep -nIE '(webpack-cli|gulp|grunt|bower|create-react-app|react-scripts)' -- frontend/package.json backend/*.slnx
    if ($legacy) { throw "Legacy toolchain reference found: $legacy" }
    Step 'dotnetRestore' { & $dotnet restore backend/UnitToko.slnx --nologo -v:q }
    Step 'dotnetBuildRelease' { & $dotnet build backend/UnitToko.slnx --configuration Release --no-restore --nologo -v:q -m:1 -nodeReuse:false }
    Step 'npmCiFrontend' { npm ci --prefix frontend --no-audit --no-fund }
    Step 'npmCiContracts' { npm ci --prefix backend/contracts --ignore-scripts --no-audit --no-fund }
    Step 'contractsCheck' { npm run check --prefix backend/contracts }
    $env:NEXT_PUBLIC_UNIT_TOKO_RELEASE = $Profile; $env:NEXT_TELEMETRY_DISABLED = '1'
    Step 'frontendBuild' { npm run build --prefix frontend }
    $report.result = 'passed'
} catch {
    $report.result = 'failed'; $report.error = $_.Exception.Message
} finally {
    Pop-Location
    $report.finishedAt = (Get-Date).ToUniversalTime().ToString('o')
    $out = Join-Path $repository "$Work-report.json"
    $report | ConvertTo-Json -Depth 4 | Set-Content -Encoding utf8 $out
    git worktree remove --force $tree | Out-Null
    Get-Content $out
}
if ($report.result -ne 'passed') { exit 1 }
