[CmdletBinding()]
param(
    [string]$OutputDirectory,
    [ValidateSet('win-x64', 'win-x86', 'win-arm64')]
    [string]$RuntimeIdentifier = 'win-x64',
    [string]$DotNet = 'dotnet'
)

$ErrorActionPreference = 'Stop'
$repository = Split-Path -Parent $PSScriptRoot
if (-not $PSBoundParameters.ContainsKey('OutputDirectory')) {
    $OutputDirectory = "artifacts/publish/$RuntimeIdentifier"
}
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
    $source = Join-Path $repository $name
    $destination = Join-Path $output $name
    if ($name -eq 'licenses' -and (Test-Path -LiteralPath $destination -PathType Container)) {
        Copy-Item -Path (Join-Path $source '*') -Destination $destination -Recurse -Force
    }
    else {
        Copy-Item -LiteralPath $source -Destination $output -Recurse -Force
    }
}

Write-Host "Published DevWorkbench to $output"
