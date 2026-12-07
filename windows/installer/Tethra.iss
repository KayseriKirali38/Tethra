; Tethra for Windows: one-click installer.
; Installs for the current user only (no admin prompt), adds a desktop and Start menu shortcut,
; and starts Tethra when it finishes. Build: ISCC.exe /DAppVersion=1.2.3 /DSourceDir=<publish dir> Tethra.iss

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\publish"
#endif

[Setup]
AppId={{6C1E0B7A-7E7A-4C3E-9B1D-7E7A7E7A0002}
AppName=Tethra
AppVersion={#AppVersion}
AppPublisher=Tethra
DefaultDirName={localappdata}\Programs\Tethra
DisableDirPage=yes
DisableProgramGroupPage=yes
DisableReadyPage=yes
DisableWelcomePage=yes
PrivilegesRequired=lowest
OutputBaseFilename=Tethra-Setup
OutputDir=..\installer-out
SetupIconFile=..\src\Tethra.App\Assets\Tethra.ico
UninstallDisplayIcon={app}\Tethra.exe
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
CloseApplications=yes

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "tr"; MessagesFile: "compiler:Languages\Turkish.isl"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autodesktop}\Tethra"; Filename: "{app}\Tethra.exe"
Name: "{autoprograms}\Tethra"; Filename: "{app}\Tethra.exe"

[Run]
Filename: "{app}\Tethra.exe"; Description: "{cm:LaunchProgram,Tethra}"; Flags: nowait postinstall

[UninstallRun]
; Stop the bundled adb server so its files can be removed.
Filename: "{app}\adb\adb.exe"; Parameters: "kill-server"; Flags: runhidden skipifdoesntexist; RunOnceId: "StopAdb"
