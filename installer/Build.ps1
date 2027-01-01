$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$out = Join-Path $PSScriptRoot 'bin'
# 作業フォルダは一時フォルダ（TEMP）に作り、終わったら消す。
$stage = Join-Path ([IO.Path]::GetTempPath()) "cupper-msi-$([guid]::NewGuid().ToString('N'))"
$null = New-Item -ItemType Directory -Force $out
try {
    foreach ($project in 'CupperCommand','CupperTray') {
        $target = if ($project -eq 'CupperTray') { 'tray' } else { 'cli' }
        $path = Join-Path $root "src\$project\$project.csproj"
        dotnet publish $path -c Release -r win-x64 --self-contained false -o "$stage\$target" -p:DebugType=None -p:DebugSymbols=false --disable-build-servers
        if ($LASTEXITCODE) { throw "publish failed: $project" }
    }
    $version = (Get-Item "$stage\tray\CupperTray.exe").VersionInfo.FileVersion
    if ((Get-Item "$stage\cli\cupper.exe").VersionInfo.FileVersion -ne $version) { throw 'Version mismatch' }
    dotnet build "$PSScriptRoot\Actions\CupperActions.csproj" -c Release -o "$stage\actions" --disable-build-servers
    if ($LASTEXITCODE) { throw 'custom action build failed' }
    $msi = Join-Path $out "Cupper-$version-x64.msi"
    wix build "$PSScriptRoot\Cupper.wxs" -arch x64 -d "Stage=$stage" -d "Version=$version" -d "Actions=$stage\actions\CupperActions.CA.dll" -intermediateFolder "$stage\obj" -o $msi
    if ($LASTEXITCODE) { throw 'WiX build failed' }
    $hash = (Get-FileHash -LiteralPath $msi -Algorithm SHA256).Hash
    Set-Content -LiteralPath "$msi.sha256" -Value "$hash  $(Split-Path $msi -Leaf)" -Encoding Ascii
    Write-Output "$msi $hash"
} finally {
    if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
}
