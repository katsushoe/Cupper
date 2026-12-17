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
$hostArgs = Read-MsiColumn "SELECT ``Arguments`` FROM ``ServiceInstall`` WHERE ``Name``='CupperService'"
$events = Read-MsiColumn "SELECT ``Event`` FROM ``ServiceControl`` WHERE ``Name``='CupperService'"
if ($hostArgs -ne '--service' -or [int]$events -ne 163) { throw "Service tables: $hostArgs $events" }
if ($vendor -ne 'Akatsukisoft' -or !$version -or $db.SummaryInformation(0).Property(7) -notlike 'x64*') { throw 'Package metadata' }
foreach ($name in 'CupperService.exe','cupper.exe','e_sqlite3.dll','System.ServiceProcess.ServiceController.dll') {
    if ($files -notcontains $name) { throw "Missing $name" }
}
if ($files -match '\.(db|dat|dpapi|log|pdb|ini|config)$|^appsettings') { throw 'Unexpected payload' }
if (!(Read-MsiColumn 'SELECT `UpgradeCode` FROM `Upgrade`')) { throw 'Missing major upgrade rules' }
if ((Get-FileHash $path).Hash -ne ((Get-Content "$path.sha256") -split ' ')[0]) { throw 'SHA256 mismatch' }
Write-Output "OK x64 $vendor $version files=$($files.Count) service=$hostArgs events=$events"
