param([Parameter(Mandatory)][string]$Path)
$ErrorActionPreference = 'Stop'
$path = (Resolve-Path -LiteralPath $Path).Path
$installer = New-Object -ComObject WindowsInstaller.Installer
$db = $installer.OpenDatabase($path, 0)
function Read-MsiColumn([string]$Query) {
    $view = $db.OpenView($Query)
    [void]$view.Execute()
    try {
        while ($record = $view.Fetch()) { $record.StringData(1) }
    } finally { [void]$view.Close() }
}
$version = Read-MsiColumn "SELECT ``Value`` FROM ``Property`` WHERE ``Property``='ProductVersion'"
$vendor = Read-MsiColumn "SELECT ``Value`` FROM ``Property`` WHERE ``Property``='Manufacturer'"
$files = @(Read-MsiColumn 'SELECT `FileName` FROM `File`' | ForEach-Object { ($_ -split '\|')[-1] })
$tables = @(Read-MsiColumn 'SELECT `Name` FROM `_Tables`')
if ($tables -contains 'ServiceInstall' -or $tables -contains 'ServiceControl') { throw 'Unexpected Windows service' }
if (Read-MsiColumn "SELECT ``Value`` FROM ``Property`` WHERE ``Property``='ALLUSERS'") { throw 'Unexpected machine scope' }
if (!(Read-MsiColumn 'SELECT `Target` FROM `Shortcut`' | Where-Object { $_ -like '*CupperTray.exe' })) { throw 'No tray shortcut' }
if ($vendor -ne 'Akatsukisoft' -or !$version -or $db.SummaryInformation(0).Property(7) -notlike 'x64*') { throw 'Package metadata' }
if ($files -contains 'CupperService.exe') { throw 'Obsolete CupperService included' }
foreach ($name in 'cupper.exe','e_sqlite3.dll','CupperTray.exe') {
    if ($files -notcontains $name) { throw "Missing $name" }
}
if ($files -match '\.(db|dat|dpapi|log|pdb|ini|config)$|^appsettings') { throw 'Unexpected payload' }
if (!(Read-MsiColumn 'SELECT `UpgradeCode` FROM `Upgrade`')) { throw 'Missing major upgrade rules' }
# The condition keeps the user's auto-start choice across upgrades.
if (!(Read-MsiColumn "SELECT ``Condition`` FROM ``InstallExecuteSequence`` WHERE ``Action``='RemoveAutoStart'" | Where-Object { $_ -eq 'REMOVE="ALL" AND NOT UPGRADINGPRODUCTCODE' })) { throw 'Missing auto-start cleanup' }
foreach ($name in 'StopCupper','RestartCupper') {
    if (!(Read-MsiColumn "SELECT ``Sequence`` FROM ``InstallExecuteSequence`` WHERE ``Action``='$name'")) { throw "Missing $name" }
}
if (!(Read-MsiColumn 'SELECT `Condition` FROM `LaunchCondition`' | Where-Object { $_ -eq 'Installed OR NOT LEGACYSERVICE' })) { throw 'Missing legacy service check' }
if ((Get-FileHash $path).Hash -ne ((Get-Content "$path.sha256") -split ' ')[0]) { throw 'SHA256 mismatch' }
Write-Output "OK x64 $vendor $version files=$($files.Count) per-user tray"
