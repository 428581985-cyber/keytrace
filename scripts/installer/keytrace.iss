#ifndef ReleaseVersion
  #define ReleaseVersion "dev"
#endif

[Setup]
AppId=KeyTrace
AppName=KeyTrace
AppVersion={#ReleaseVersion}
PrivilegesRequired=lowest
DefaultDirName={localappdata}\KeyTrace
WizardStyle=modern
SetupIconFile=..\..\assets\keytrace.ico
UninstallDisplayIcon={app}\keytrace.exe
ArchitecturesAllowed=x64compatible
OutputDir=..\..\dist
OutputBaseFilename=KeyTrace-Setup-{#ReleaseVersion}-win-x64
Compression=lzma2
SolidCompression=yes

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; Flags: unchecked

[Files]
Source: "..\..\dist\KeyTrace-{#ReleaseVersion}-win-x64.exe"; DestDir: "{app}"; DestName: "keytrace.exe"; Flags: ignoreversion
Source: "..\..\README.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\..\NOTICE"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\install-task.bat"; DestDir: "{app}\scripts"; Flags: ignoreversion

[Icons]
Name: "{userprograms}\KeyTrace"; Filename: "{app}\keytrace.exe"; Parameters: "run"
Name: "{userdesktop}\KeyTrace"; Filename: "{app}\keytrace.exe"; Parameters: "run"; Tasks: desktopicon

[Run]
Filename: "{app}\keytrace.exe"; Parameters: "run"; Flags: nowait postinstall skipifsilent
