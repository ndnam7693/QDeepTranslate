#ifndef AppVersion
  #define AppVersion "1.0.5"
#endif

[Setup]
AppId={{8D6B5F2B-4E19-4C7A-9E38-6A22E7F4B109}
AppName=QDeepTranslate
AppVersion={#AppVersion}
AppVerName=QDeepTranslate {#AppVersion}
AppPublisher=Nguyễn Đình Nam (MEP Engineer)
AppPublisherURL=https://github.com/ndnam7693/QDeepTranslate
AppSupportURL=https://github.com/ndnam7693/QDeepTranslate/releases
AppUpdatesURL=https://github.com/ndnam7693/QDeepTranslate/releases
DefaultDirName={autopf}\QDeepTranslate
DefaultGroupName=QDeepTranslate
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
OutputDir=..\Release
OutputBaseFilename=QDeepTranslate_Setup_v{#AppVersion}
SetupIconFile=..\src\QDeepTranslate\Assets\QDeepTranslate.ico
UninstallDisplayIcon={app}\QDeepTranslate.exe
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "startup"; Description: "Run QDeepTranslate automatically at Windows startup"; GroupDescription: "Startup:"

[Files]
Source: "..\dist\QDeepTranslate_Standalone\QDeepTranslate.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\README.md"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\QDeepTranslate"; Filename: "{app}\QDeepTranslate.exe"
Name: "{group}\Uninstall QDeepTranslate"; Filename: "{uninstallexe}"
Name: "{autodesktop}\QDeepTranslate"; Filename: "{app}\QDeepTranslate.exe"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "SOFTWARE\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "QDeepTranslate"; ValueData: """{app}\QDeepTranslate.exe"""; Flags: uninsdeletevalue; Tasks: startup

[Run]
Filename: "{app}\QDeepTranslate.exe"; Description: "Launch QDeepTranslate"; Flags: nowait postinstall skipifsilent

[Code]
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
begin
  Result := '';
  Exec('powershell.exe',
    '-NoProfile -NonInteractive -WindowStyle Hidden -Command "Get-Process QDeepTranslate -ErrorAction SilentlyContinue | Stop-Process -Force"',
    '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(400);
end;
