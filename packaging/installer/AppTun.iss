#ifndef AppVersion
  #define AppVersion "0.0.0-local"
#endif
#ifndef SourceDir
  #define SourceDir "..\..\artifacts\release-staging\common"
#endif
#ifndef OutputDir
  #define OutputDir "..\..\artifacts\release"
#endif

[Setup]
AppId={{6B5DDA19-6CF8-48E1-9964-C634C5BD86B8}
AppName=AppTun
AppVersion={#AppVersion}
AppPublisher=AppTun
DefaultDirName={localappdata}\Programs\AppTun
DefaultGroupName=AppTun
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutputDir}
OutputBaseFilename=AppTun-{#AppVersion}-setup
SetupIconFile=..\..\src\AppTun.WinUI\Assets\AppTun.ico
UninstallDisplayIcon={app}\AppTun.exe
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no
MinVersion=10.0.17763

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Icons]
Name: "{autoprograms}\AppTun"; Filename: "{app}\AppTun.exe"; WorkingDir: "{app}"
Name: "{autodesktop}\AppTun"; Filename: "{app}\AppTun.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\AppTun.exe"; Description: "{cm:LaunchProgram,AppTun}"; Flags: nowait postinstall skipifsilent
