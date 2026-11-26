param(
    [string]$Version = '',
    [string]$Bin = 'D:\Projects\Moonlight WinUI3\bin\x64\Debug\net8.0-windows10.0.19041.0\win-x64',
    [string]$Out = 'D:\Projects\Moonlight WinUI3\dist'
)

$ErrorActionPreference = 'Stop'
$root = 'D:\Projects\Moonlight WinUI3'
if ([string]::IsNullOrWhiteSpace($Version)) {
    $versionFile = Join-Path $root 'VERSION'
    $Version = if (Test-Path $versionFile) { (Get-Content $versionFile -Raw).Trim() } else { '0.0.0' }
}
Write-Output ('version = ' + $Version)

$installerDir = Join-Path $root 'tools\installer'
$zipPath = Join-Path $installerDir 'app.zip'
$stage = Join-Path $root 'dist\custom-stage'

# 1) stage payload (exclude runtime data)
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Path $stage -Force | Out-Null
Write-Output 'staging payload...'
Copy-Item (Join-Path $Bin '*') -Destination $stage -Recurse -Force
foreach ($n in @('*.log', 'settings.json', 'hosts.json', 'startup-error.txt', '*.pdb', 'test-*.mp4', 'test-*.h264')) {
    Get-ChildItem -Path $stage -Filter $n -File -ErrorAction SilentlyContinue | Remove-Item -Force
}

# 2) zip it
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
Write-Output 'zipping payload...'
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($stage, $zipPath, [System.IO.Compression.CompressionLevel]::Optimal, $false)
$zi = Get-Item $zipPath
Write-Output ('app.zip = ' + [math]::Round($zi.Length / 1MB, 1) + ' MB')

# 3) publish single-file installer
Write-Output 'publishing installer...'
Push-Location $installerDir
try {
    & dotnet publish -c Release -r win-x64 --self-contained false -p:Version=$Version -o (Join-Path $root 'dist\custom-build') 2>&1 | Select-Object -Last 6
    Write-Output ('dotnet exit=' + $LASTEXITCODE)
}
finally {
    Pop-Location
}

$built = Join-Path $root 'dist\custom-build\MoonlightForPC-Setup.exe'
if (-not (Test-Path $built)) { throw "installer not found: $built" }
$final = Join-Path $Out ('MoonlightForPC-Setup-' + $Version + '.exe')
Copy-Item $built $final -Force
$fi = Get-Item $final
Write-Output ('ok: ' + $fi.FullName + '  ' + [math]::Round($fi.Length / 1MB, 1) + ' MB')
