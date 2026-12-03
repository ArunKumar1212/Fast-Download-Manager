#define AppVersion "1.0.0"

[Setup]
AppId={{6A23D475-5BB1-49C8-BECF-5BD2A3D14A70}
AppName=Fast Download Manager
AppVersion={#AppVersion}
AppPublisher=Arun Kumar
DefaultDirName={autopf}\Fast Download Manager
DefaultGroupName=Fast Download Manager
OutputDir=.
OutputBaseFilename=FastDownloadManager_Setup
SetupIconFile=..\Assets\app.ico
UninstallDisplayIcon={app}\FastDownloadManager.exe
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
WizardStyle=modern
Compression=lzma2
SolidCompression=yes
VersionInfoVersion=1.0.0.0
VersionInfoCompany=Arun Kumar
VersionInfoDescription=Fast Download Manager Setup
VersionInfoProductName=Fast Download Manager
VersionInfoProductVersion=1.0.0

[Tasks]
Name: "desktopicon"; Description: "Create a Desktop shortcut"; GroupDescription: "Additional shortcuts:"
Name: "browserintegration"; Description: "Automatically integrate with installed web browsers"; GroupDescription: "Browser integration:"; Flags: checkedonce
Name: "startup"; Description: "Start Fast Download Manager with Windows"; GroupDescription: "Additional options:"; Flags: unchecked

[Files]
Source: "..\publish_standalone\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\Fast Download Manager"; Filename: "{app}\FastDownloadManager.exe"
Name: "{group}\Uninstall Fast Download Manager"; Filename: "{uninstallexe}"
Name: "{commondesktop}\Fast Download Manager"; Filename: "{app}\FastDownloadManager.exe"; Tasks: desktopicon
Name: "{commonstartup}\Fast Download Manager"; Filename: "{app}\FastDownloadManager.exe"; Tasks: startup

[Run]
Filename: "{app}\FastDownloadManager.exe"; Parameters: "--register-browsers"; Flags: runhidden waituntilterminated; Tasks: browserintegration
Filename: "{app}\FastDownloadManager.exe"; Description: "Launch Fast Download Manager"; Flags: postinstall nowait skipifsilent

[UninstallRun]
Filename: "{app}\FastDownloadManager.exe"; Parameters: "--unregister-browsers"; Flags: runhidden waituntilterminated; RunOnceId: "UnregisterFastDownloadManagerBrowsers"

[UninstallDelete]
Type: files; Name: "{commondesktop}\Fast Download Manager.lnk"
Type: files; Name: "{commonstartup}\Fast Download Manager.lnk"
