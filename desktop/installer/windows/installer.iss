; installer/windows/installer.iss
; Inno Setup 6 script — Windows installer
; Per-machine (Program Files), UAC elevation, x64-only, unsigned (D-08/D-09/D-10)
;
; Build: run from desktop/ via scripts\build-windows.ps1
; Manual: ISCC.exe installer\windows\installer.iss  (from desktop/)

#define AppName      "Lanehop"
#define AppVersion   "1.0.0"
#define AppPublisher "Lanehop"
#define AppExeName   "Lanehop.exe"
#define PublishDir   "..\..\publish-win"

[Setup]
AppId={{AC21D941-1FA0-4769-9349-FD8C560A2F0E}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher={#AppPublisher}
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
OutputDir=..\..\dist
OutputBaseFilename=Lanehop-Setup-x64
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
SetupIconFile=..\..\Desktop\Assets\app.ico
UninstallDisplayIcon={app}\{#AppExeName}

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExeName}"
Name: "{group}\Uninstall {#AppName}"; Filename: "{uninstallexe}"

[Run]
Filename: "{app}\{#AppExeName}"; Description: "Launch {#AppName}"; Flags: nowait postinstall skipifsilent
