param(
    [Parameter(Mandatory, Position = 0)]
    [string]$Path
)

$ErrorActionPreference = 'Stop'
$msi = (Resolve-Path -LiteralPath $Path).ProviderPath
$installer = New-Object -ComObject WindowsInstaller.Installer
$database = $installer.GetType().InvokeMember('OpenDatabase', 'InvokeMethod', $null, $installer, @($msi, 0))
$summary = $database.GetType().InvokeMember('SummaryInformation', 'GetProperty', $null, $database, @(0))
$template = $summary.GetType().InvokeMember('Property', 'GetProperty', $null, $summary, @(7))
if (($template -split ';', 2)[0] -ne 'x64') {
    throw "Expected x64 MSI Template Summary, got '$template'."
}

$view = $database.GetType().InvokeMember('OpenView', 'InvokeMethod', $null, $database, @('SELECT `FileName` FROM `File`'))
$null = $view.GetType().InvokeMember('Execute', 'InvokeMethod', $null, $view, $null)
while ($record = $view.GetType().InvokeMember('Fetch', 'InvokeMethod', $null, $view, $null)) {
    $file = $record.GetType().InvokeMember('StringData', 'GetProperty', $null, $record, @(1))
    ($file -split '\|', 2)[-1]
}
$null = $view.GetType().InvokeMember('Close', 'InvokeMethod', $null, $view, $null)
