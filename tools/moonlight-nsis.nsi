Unicode true
!include "MUI2.nsh"
!include "x64.nsh"

!define APPNAME "Moonlight V+ for PC"
!define APPID "MoonlightVPlus"
!define VERSION "1.1.4"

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