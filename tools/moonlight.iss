[Setup]
AppId={{A3B1E4D2-7C5F-4E8A-9B2C-1D3E5F7A9B0C}
AppName=Moonlight V+ for PC
AppVersion=1.1.4
AppVerName=Moonlight V+ for PC 1.1.4
AppPublisher=Apkeniqo
AppPublisherURL=https://github.com/Apkeniqo/Moonlight-WinUI
AppSupportURL=https://github.com/Apkeniqo/Moonlight-WinUI
DefaultDirName={autopf}\MoonlightVPlus
DefaultGroupName=Moonlight V+ for PC
DisableProgramGroupPage=yes
OutputDir=..\dist
OutputBaseFilename=MoonlightVPlus-Setup-1.1.4
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern

WizardImageFile=assets\wizard-big.bmp
WizardSmallImageFile=assets\wizard-small.bmp
SetupIconFile=assets\app.ico
DisableDirPage=no
DisableWelcomePage=no
DisableReadyPage=no
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
UninstallDisplayIcon={app}\MoonlightWinUI.exe
CloseApplications=yes
RestartApplications=no
SetupLogging=yes

[Files]
Source: "..\bin\x64\Debug\net8.0-windows10.0.19041.0\win-x64\*"; DestDir: "{app}"; Flags: recursesubdirs createallsubdirs; Excludes: "*.log,*.pdb,settings.json,hosts.json,startup-error.txt"

[Icons]
Name: "{commonprograms}\Moonlight V+ for PC"; Filename: "{app}\MoonlightWinUI.exe"
Name: "{commondesktop}\Moonlight V+ for PC"; Filename: "{app}\MoonlightWinUI.exe"; Tasks: desktopicon

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加任务:"; Flags: unchecked

[Run]
Filename: "{app}\MoonlightWinUI.exe"; Description: "启动 Moonlight V+ for PC"; Flags: nowait postinstall skipifsilent
