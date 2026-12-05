param(
    [string]$Version = ''
)

# Full clean release build + installer packaging.
# 1) kill running instances (avoid file locks)
# 2) back up user data (hosts.json / settings.json) from bin
# 3) wipe bin/obj for a clean compile
# 4) full MSBuild
# 5) restore user data
# 6) zip payload and publish the single-file installer
# 7) copy the result to dist\MoonlightForPC-Setup-<version>.exe

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$bin = Join-Path $root 'bin\x64\Debug\net8.0-windows10.0.19041.0\win-x64'
$out = Join-Path $root 'dist'
$installerDir = Join-Path $root 'tools\installer'

# MSBuild：本地用 VS 安装路径，CI 里用 vswhere 探测
$msbuild = ''
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (Test-Path $vswhere) {
    $msbuild = & $vswhere -latest -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\MSBuild.exe' |
        Select-Object -First 1
}
if ([string]::IsNullOrWhiteSpace($msbuild) -or -not (Test-Path $msbuild)) {
    $candidates = @(
        'D:\Program Files\Microsoft Visual Studio\18\Community\MSBuild\Current\Bin\MSBuild.exe',
        (Join-Path ${env:ProgramFiles} 'Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe'),
        (Join-Path ${env:ProgramFiles} 'Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\MSBuild.exe')
    )
    foreach ($c in $candidates) {
        if (Test-Path $c) { $msbuild = $c; break }
    }
}
if ([string]::IsNullOrWhiteSpace($msbuild)) {
    throw 'MSBuild not found (install Visual Studio Build Tools)'
}

if ([string]::IsNullOrWhiteSpace($Version)) {
    $versionFile = Join-Path $root 'VERSION'
    $Version = if (Test-Path $versionFile) { (Get-Content $versionFile -Raw).Trim() } else { '0.0.0' }
}
Write-Output ('version = ' + $Version)

# ---- 1) kill running instances ----
Write-Output 'stopping running instances...'
Get-Process -ErrorAction SilentlyContinue |
    Where-Object { $_.ProcessName -like '*MoonlightWinUI*' -or $_.ProcessName -like 'MoonlightForPC*' -or $_.ProcessName -like 'Setup-*' } |
    Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 2

# ---- 2) back up user data ----
$backup = Join-Path $env:TEMP ('moonlight-cfg-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $backup -Force | Out-Null
foreach ($n in @('hosts.json', 'settings.json')) {
    $p = Join-Path $bin $n
    if (Test-Path $p) {
        Copy-Item $p -Destination $backup -Force
        Write-Output ('backed up ' + $n)
    }
}

# ---- 3) wipe bin/obj ----
Write-Output 'cleaning bin/obj...'
foreach ($dir in @((Join-Path $root 'bin'), (Join-Path $root 'obj'))) {
    if (Test-Path $dir) {
        try { Remove-Item $dir -Recurse -Force -ErrorAction Stop }
        catch {
            Write-Output ('clean failed, retry: ' + $dir)
            Start-Sleep -Seconds 2
            Remove-Item $dir -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

# ---- 4) full build ----
Write-Output 'building (full)...'
if (-not (Test-Path $msbuild)) { throw "MSBuild not found: $msbuild" }
& $msbuild (Join-Path $root 'MoonlightWinUI.csproj') '-restore' '/p:Configuration=Debug' '/p:Platform=x64' '/v:m' '/nologo'
if ($LASTEXITCODE -ne 0) { throw "build failed: $LASTEXITCODE" }

# ---- 5) restore user data ----
foreach ($n in @('hosts.json', 'settings.json')) {
    $p = Join-Path $backup $n
    if (Test-Path $p) {
        Copy-Item $p -Destination $bin -Force
        Write-Output ('restored ' + $n)
    }
}
Remove-Item $backup -Recurse -Force -ErrorAction SilentlyContinue

# ---- 6) zip + publish installer ----
Write-Output 'packaging installer...'
$stage = Join-Path $out 'custom-stage'
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Path $stage -Force | Out-Null
Copy-Item (Join-Path $bin '*') -Destination $stage -Recurse -Force
foreach ($n in @('*.log', 'settings.json', 'hosts.json', 'startup-error.txt', '*.pdb', 'test-*.mp4', 'test-*.h264', 'shot-*.png')) {
    Get-ChildItem -Path $stage -Filter $n -File -ErrorAction SilentlyContinue | Remove-Item -Force
}

$zipPath = Join-Path $installerDir 'app.zip'
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($stage, $zipPath, [System.IO.Compression.CompressionLevel]::Optimal, $false)
Write-Output ('app.zip = ' + [math]::Round((Get-Item $zipPath).Length / 1MB, 1) + ' MB')

Push-Location $installerDir
try {
    & dotnet publish -c Release -r win-x64 --self-contained false -p:Version=$Version -o (Join-Path $out 'custom-build') 2>&1 | Select-Object -Last 3
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed: $LASTEXITCODE" }
}
finally {
    Pop-Location
}

# ---- 7) copy final installer ----
$built = Join-Path $out 'custom-build\MoonlightForPC-Setup.exe'
if (-not (Test-Path $built)) { throw "installer not found: $built" }
$final = Join-Path $out ('MoonlightForPC-Setup-' + $Version + '.exe')
Copy-Item $built $final -Force

# keep only the current installer
Get-ChildItem $out -Filter 'MoonlightForPC-Setup-*.exe' -File |
    Where-Object { $_.FullName -ne $final } |
    Remove-Item -Force -ErrorAction SilentlyContinue
Remove-Item (Join-Path $out 'custom-stage') -Recurse -Force -ErrorAction SilentlyContinue

$fi = Get-Item $final
$binSize = if (Test-Path $bin) { [math]::Round(((Get-ChildItem $bin -Recurse -File | Measure-Object Length -Sum).Sum / 1MB), 0) } else { 0 }
Write-Output ('bin = ' + $binSize + ' MB')
Write-Output ('OK: ' + $fi.FullName + '  ' + [math]::Round($fi.Length / 1MB, 1) + ' MB')
