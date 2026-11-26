param(
    [string]$Version = '1.1.4',
    [string]$Bin = 'D:\Projects\Moonlight WinUI3\bin\x64\Debug\net8.0-windows10.0.19041.0\win-x64',
    [string]$Out = 'D:\Projects\Moonlight WinUI3\dist'
)

$ErrorActionPreference = 'Stop'
$root = 'D:\Projects\Moonlight WinUI3'
$stage = Join-Path $root 'dist\nsis-stage'
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Path $stage -Force | Out-Null

Write-Output 'staging files...'
Copy-Item (Join-Path $Bin '*') -Destination $stage -Recurse -Force
foreach ($n in @('*.log', 'settings.json', 'hosts.json', 'startup-error.txt', '*.pdb')) {
    Get-ChildItem -Path $stage -Filter $n -File -ErrorAction SilentlyContinue | Remove-Item -Force
}

$tpl = @'
Unicode true
!include "MUI2.nsh"
!include "x64.nsh"

!define APPNAME "Moonlight V+ for PC"
!define APPID "MoonlightVPlus"
!define VERSION "__VERSION__"

Name "${APPNAME}"
OutFile "..\dist\MoonlightVPlus-Setup-${VERSION}.exe"
InstallDir "$PROGRAMFILES64\${APPID}"
InstallDirRegKey HKLM "Software\${APPID}" "Install_Dir"
RequestExecutionLevel admin
ShowInstDetails show
ShowUninstDetails show

Icon "assets\app.ico"
UninstallIcon "assets\app.ico"

!define MUI_ABORTWARNING
!define MUI_ICON "assets\app.ico"
!define MUI_UNICON "assets\app.ico"
!define MUI_WELCOMEFINISHPAGE_BITMAP "assets\wizard-big.bmp"
!define MUI_WELCOMEFINISHPAGE_BITMAP_NOSTRETCH
!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "SimpChinese"
!insertmacro MUI_LANGUAGE "English"

VIProductVersion "${VERSION}.0"
VIAddVersionKey "ProductName" "${APPNAME}"
VIAddVersionKey "FileVersion" "${VERSION}"
VIAddVersionKey "ProductVersion" "${VERSION}"
VIAddVersionKey "CompanyName" "Apkeniqo"
VIAddVersionKey "FileDescription" "${APPNAME} Installer"
VIAddVersionKey "LegalCopyright" "GPLv3"

Section "Main" SecMain
    SetOutPath "$INSTDIR"
    File /r "..\dist\nsis-stage\*.*"
    WriteRegStr HKLM "Software\${APPID}" "Install_Dir" "$INSTDIR"
    CreateShortCut "$SMPROGRAMS\${APPNAME}.lnk" "$INSTDIR\MoonlightWinUI.exe"
    CreateShortCut "$DESKTOP\${APPNAME}.lnk" "$INSTDIR\MoonlightWinUI.exe"
    WriteUninstaller "$INSTDIR\Uninstall.exe"
    WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APPID}" "DisplayName" "${APPNAME}"
    WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APPID}" "DisplayVersion" "${VERSION}"
    WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APPID}" "UninstallString" "$INSTDIR\Uninstall.exe"
    WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APPID}" "DisplayIcon" "$INSTDIR\MoonlightWinUI.exe"
    WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APPID}" "Publisher" "Apkeniqo"
SectionEnd

Section "Uninstall"
    Delete "$SMPROGRAMS\${APPNAME}.lnk"
    Delete "$DESKTOP\${APPNAME}.lnk"
    RMDir /r "$INSTDIR"
    DeleteRegKey HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APPID}"
    DeleteRegKey HKLM "Software\${APPID}"
SectionEnd
'@

$nsi = $tpl.Replace('__VERSION__', $Version)
$nsiPath = Join-Path $root 'tools\moonlight-nsis.nsi'
[System.IO.File]::WriteAllText($nsiPath, $nsi, (New-Object System.Text.UTF8Encoding($false)))
Write-Output ('nsi = ' + $nsiPath)

Write-Output 'compiling...'
& 'C:\Program Files (x86)\NSIS\makensis.exe' '/INPUTCHARSET' 'UTF8' $nsiPath 2>&1 | Select-Object -Last 6
Write-Output ('exit=' + $LASTEXITCODE)
$setup = Join-Path $Out ('MoonlightVPlus-Setup-' + $Version + '.exe')
if (Test-Path $setup) {
    $i = Get-Item $setup
    Write-Output ('ok: ' + $i.FullName + '  ' + [math]::Round($i.Length / 1MB, 1) + ' MB')
}
