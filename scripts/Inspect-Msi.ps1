param(
    [Parameter(Mandatory, Position = 0)]
    [string]$Path
)

$ErrorActionPreference = 'Stop'
$msi = (Resolve-Path -LiteralPath $Path).ProviderPath
$installer = New-Object -ComObject WindowsInstaller.Installer
$database = $installer.OpenDatabase($msi, 0)
$summary = $database.SummaryInformation(0)
$template = $summary.Property(7)
if (($template -split ';', 2)[0] -ne 'x64') {
    throw "Expected x64 MSI Template Summary, got '$template'."
}

$view = $database.OpenView('SELECT `FileName` FROM `File`')
$view.Execute()
while ($record = $view.Fetch()) {
    $file = $record.StringData(1)
    ($file -split '\|', 2)[-1]
}
$view.Close()
