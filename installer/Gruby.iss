; Inno Setup script: per-user install (no admin), Start Menu entry, optional autostart.
#define AppVersion GetEnv("GRUBY_VERSION")
#if AppVersion == ""
  #define AppVersion "0.1.0"
#endif
[Setup]
AppId={{6C2B7E1E-5A0B-4C1E-9A57-6F3C0B9C2A11}
AppName=Gruby
AppVersion={#AppVersion}
AppPublisher=Exp_studio
DefaultDirName={localappdata}\Programs\Gruby
DefaultGroupName=Gruby
PrivilegesRequired=lowest
OutputDir=..\artifacts
OutputBaseFilename=GrubySetup-{#AppVersion}
SetupIconFile=..\src\Gruby.App\Assets\gruby.ico
UninstallDisplayIcon={app}\Gruby.exe
Compression=lzma2
SolidCompression=yes
ArchitecturesInstallIn64BitMode=x64compatible
DisableProgramGroupPage=yes

[Files]
Source: "..\publish\Gruby.exe"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{userprograms}\Gruby"; Filename: "{app}\Gruby.exe"
Name: "{userdesktop}\Gruby"; Filename: "{app}\Gruby.exe"; Tasks: desktopicon

[Tasks]
Name: "desktopicon"; Description: "Desktop shortcut"; Flags: unchecked
Name: "autostart"; Description: "Start Gruby with Windows (listens for ""Hey Gruby"" in the background)"

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "Gruby"; ValueData: """{app}\Gruby.exe"" --background"; Flags: uninsdeletevalue; Tasks: autostart

[Run]
Filename: "{app}\Gruby.exe"; Description: "Launch Gruby"; Flags: nowait postinstall skipifsilent
