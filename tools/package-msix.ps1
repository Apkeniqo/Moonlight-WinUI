param(
    [string]$Bin = 'D:\Projects\Moonlight WinUI3\bin\x64\Debug\net8.0-windows10.0.19041.0\win-x64',
    [string]$Out = 'D:\Projects\Moonlight WinUI3\dist',
    [string]$Version = '1.1.4'
)

# Packages MoonlightWinUI as a self-signed MSIX.
# Usage: powershell -ExecutionPolicy Bypass -File tools\package-msix.ps1
# Install (admin PowerShell):
#   certutil -addstore -f Root "<Out>\dev.cer"
#   Add-AppxPackage -Path "<Out>\MoonlightVPlus.msix"

$ErrorActionPreference = 'Stop'
$stage = Join-Path $Out 'staging'
$assets = Join-Path $stage 'Assets'
$vc = 'D:\Program Files\Microsoft Visual Studio\18\Community\VC\Redist\MSVC\14.51.36231\x64\Microsoft.VC145.CRT'
$sdkTools = 'C:\Users\Apkeniqo\.nuget\packages\microsoft.windows.sdk.buildtools\10.0.22621.756\bin\10.0.22621.0\x64'

if (-not (Test-Path $Bin)) { throw "bin not found: $Bin" }
New-Item -ItemType Directory -Path $Out -Force | Out-Null
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Path $assets -Force | Out-Null

Write-Output 'copying app files...'
Copy-Item (Join-Path $Bin '*') -Destination $stage -Recurse -Force

# runtime logs/settings should not ship
foreach ($n in @('*.log','settings.json','hosts.json','startup-error.txt','*.pdb')) {
    Get-ChildItem -Path $stage -Filter $n -File -ErrorAction SilentlyContinue | Remove-Item -Force
}

# VC runtime (native mlrender.dll is /MD)
foreach ($n in @('vcruntime140.dll','vcruntime140_1.dll','msvcp140.dll','concrt140.dll')) {
    $p = Join-Path $vc $n
    if (Test-Path $p) { Copy-Item $p -Destination $stage -Force }
}

# logos
Add-Type -AssemblyName System.Drawing
function New-Logo([string]$path, [int]$w, [int]$h) {
    $bmp = New-Object System.Drawing.Bitmap($w, $h)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::AntiAlias
    $g.Clear([System.Drawing.Color]::FromArgb(31, 31, 31))
    $side = [float]([Math]::Min($w, $h) * 0.62)
    $font = New-Object System.Drawing.Font('Segoe UI', $side, [System.Drawing.FontStyle]::Bold)
    $brush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::White)
    $sf = New-Object System.Drawing.StringFormat
    $sf.Alignment = [System.Drawing.StringAlignment]::Center
    $sf.LineAlignment = [System.Drawing.StringAlignment]::Center
    $g.DrawString('M', $font, $brush, (New-Object System.Drawing.RectangleF(0, 0, [float]$w, [float]$h)), $sf)
    $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
    $g.Dispose(); $bmp.Dispose()
}
New-Logo (Join-Path $assets 'Square44x44Logo.png') 44 44
New-Logo (Join-Path $assets 'Square150x150Logo.png') 150 150
New-Logo (Join-Path $assets 'Square310x310Logo.png') 310 310
New-Logo (Join-Path $assets 'StoreLogo.png') 50 50

$manifest = @"
<?xml version="1.0" encoding="utf-8"?>
<Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10"
         xmlns:uap="http://schemas.microsoft.com/appx/manifest/uap/windows10"
         xmlns:rescap="http://schemas.microsoft.com/appx/manifest/foundation/windows10/restrictedcapabilities"
         IgnorableNamespaces="uap rescap">
  <Identity Name="Apkeniqo.MoonlightVPlus" Publisher="CN=MoonlightVPlusDev" Version="$Version.0" ProcessorArchitecture="x64" />
  <Properties>
    <DisplayName>Moonlight V+ for PC</DisplayName>
    <PublisherDisplayName>Apkeniqo</PublisherDisplayName>
    <Logo>Assets\StoreLogo.png</Logo>
  </Properties>
  <Dependencies>
    <TargetDeviceFamily Name="Windows.Desktop" MinVersion="10.0.19041.0" MaxVersionTested="10.0.22621.0" />
  </Dependencies>
  <Resources>
    <Resource Language="zh-CN" />
    <Resource Language="en-US" />
  </Resources>
  <Applications>
    <Application Id="MoonlightVPlus" Executable="MoonlightWinUI.exe" EntryPoint="Windows.FullTrustApplication">
      <uap:VisualElements DisplayName="Moonlight V+ for PC" Description="Moonlight V+ streaming client"
                          BackgroundColor="#1F1F1F"
                          Square150x150Logo="Assets\Square150x150Logo.png"
                          Square44x44Logo="Assets\Square44x44Logo.png" />
    </Application>
  </Applications>
  <Capabilities>
    <rescap:Capability Name="runFullTrust" />
    <Capability Name="internetClient" />
    <Capability Name="privateNetworkClientServer" />
  </Capabilities>
</Package>
"@
$utf8Bom = New-Object System.Text.UTF8Encoding($true)
[System.IO.File]::WriteAllText((Join-Path $stage 'AppxManifest.xml'), $manifest, $utf8Bom)

$msix = Join-Path $Out 'MoonlightVPlus.msix'
if (Test-Path $msix) { Remove-Item $msix -Force }
Write-Output 'packing...'
& (Join-Path $sdkTools 'makeappx.exe') pack /d $stage /p $msix /o
if ($LASTEXITCODE -ne 0) { throw "makeappx failed: $LASTEXITCODE" }

# sign with self-signed cert
$cert = Get-ChildItem Cert:\CurrentUser\My | Where-Object { $_.Subject -eq 'CN=MoonlightVPlusDev' } | Select-Object -First 1
if (-not $cert) {
    $cert = New-SelfSignedCertificate -Type Custom -Subject 'CN=MoonlightVPlusDev' `
        -KeyUsage DigitalSignature -FriendlyName 'MoonlightVPlusDev' `
        -CertStoreLocation 'Cert:\CurrentUser\My' `
        -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.3', '2.5.29.19={text}')
}
$pwdPlain = 'moonlight-dev-2024'
$pwd = ConvertTo-SecureString -String $pwdPlain -Force -AsPlainText
$pfx = Join-Path $Out 'dev.pfx'
$cer = Join-Path $Out 'dev.cer'
Export-PfxCertificate -Cert $cert -FilePath $pfx -Password $pwd | Out-Null
Export-Certificate -Cert $cert -FilePath $cer | Out-Null

& (Join-Path $sdkTools 'signtool.exe') sign /fd SHA256 /tr http://timestamp.digicert.com /td SHA256 /f $pfx /p $pwdPlain $msix
if ($LASTEXITCODE -ne 0) { throw "signtool failed: $LASTEXITCODE" }

$item = Get-Item $msix
Write-Output ('ok: ' + $item.FullName + '  ' + [math]::Round($item.Length / 1MB, 1) + ' MB')
Write-Output ('cert: ' + $cer)
Write-Output 'install (admin): certutil -addstore -f Root "<dist>\dev.cer"; Add-AppxPackage -Path "<dist>\MoonlightVPlus.msix"'
