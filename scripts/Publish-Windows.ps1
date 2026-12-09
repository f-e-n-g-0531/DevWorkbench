[CmdletBinding()]
param(
    [string]$OutputDirectory = 'artifacts/publish/win-x64',
    [ValidateSet('win-x64', 'win-arm64')]
    [string]$RuntimeIdentifier = 'win-x64',
    [string]$DotNet = 'dotnet'
)

$ErrorActionPreference = 'Stop'
$repository = Split-Path -Parent $PSScriptRoot
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
if ((Test-Path -LiteralPath $output) -and (Get-ChildItem -LiteralPath $output -Force | Select-Object -First 1)) {
    throw "Use a fresh publish directory: $output"
}

function Publish-Project($Project, $Destination) {
    & $DotNet publish (Join-Path $repository $Project) -c Release -r $RuntimeIdentifier --self-contained false -o $Destination
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed for $Project (exit $LASTEXITCODE)"
    }
}

Publish-Project 'src/DevWorkbench.Desktop/DevWorkbench.Desktop.csproj' $output
Publish-Project 'src/DevWorkbench.TaskHost/DevWorkbench.TaskHost.csproj' (Join-Path $output 'host')
foreach ($name in @('LICENSE', 'THIRD-PARTY-NOTICES.md', 'licenses')) {
    Copy-Item -LiteralPath (Join-Path $repository $name) -Destination $output -Recurse
}

Write-Host "Published DevWorkbench to $output"
