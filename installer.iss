; ==============================================================
;  ServerHub - Installer.  Build with build.bat.
;  Update from ServerHub: /SILENT -> closes, installs, reopens
; ==============================================================
#define AppName "ServerHub"
#define AppExe "ServerHub.exe"
#define AppExePath SourcePath + "publish\" + AppExe
#if !FileExists(AppExePath)
  #error "publish\ServerHub.exe not found - run build.bat"
#endif

; Version comes from <Version> in ServerHub.csproj
#define VerMajor
#define VerMinor
#define VerRev
#define VerBuild
#expr GetVersionComponents(AppExePath, VerMajor, VerMinor, VerRev, VerBuild)
#define AppVersion Str(VerMajor) + "." + Str(VerMinor) + "." + Str(VerRev)

[Setup]
; Never change AppId, or updates will install as a second application
AppId={{E1B7A2C4-6D0F-4B7E-9A35-2F8C51D7A6E9}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher=Jati Tinggi ICT
DefaultDirName={autopf}\ServerHub
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
OutputDir=installer
OutputBaseFilename=ServerHub_Setup_{#AppVersion}
Compression=lzma2
SolidCompression=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
CloseApplications=force
RestartApplications=no
SetupIconFile=ServerHub.ico
UninstallDisplayIcon={app}\{#AppExe}

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"

[Files]
Source: "{#AppExePath}"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Run]
; Normal install: "Open now" tick box.  Silent update: reopen automatically.
Filename: "{app}\{#AppExe}"; Description: "Open {#AppName} now"; Flags: nowait postinstall skipifsilent runascurrentuser
Filename: "{app}\{#AppExe}"; Flags: nowait skipifnotsilent

[UninstallRun]
Filename: "{sys}\schtasks.exe"; Parameters: "/Delete /F /TN ""ServerHub\SendBackupList"""; Flags: runhidden; RunOnceId: "SendBackupList"

[UninstallDelete]
Type: filesandordirs; Name: "{app}\updates"
Type: files; Name: "{app}\jtkms.key"
Type: files; Name: "{app}\backup.log"
