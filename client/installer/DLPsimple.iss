#ifndef PublishDir
  #define PublishDir "..\artifacts\win-x64"
#endif
#ifndef InstallerDir
  #define InstallerDir "..\artifacts\installer"
#endif
#ifndef AppBuildVersion
  #define AppBuildVersion "0.1.0"
#endif

[Setup]
AppId={{D45FBA6B-5C4E-4419-A8A6-EDB467B75509}
AppName=DLPsimple
AppVersion={#AppBuildVersion}
VersionInfoVersion={#AppBuildVersion}
VersionInfoProductVersion={#AppBuildVersion}
VersionInfoProductTextVersion={#AppBuildVersion}
DefaultDirName={autopf}\DLPsimple
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir={#InstallerDir}
OutputBaseFilename=DLPsimple-Setup-win-x64
Compression=lzma2
SolidCompression=yes
CloseApplications=yes
RestartApplications=no
SetupLogging=yes
UninstallDisplayIcon={app}\DLPsimple.Client.exe

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "client.example.json"; DestDir: "{commonappdata}\DLPsimple"; DestName: "client.json"; Flags: onlyifdoesntexist uninsneveruninstall

[Registry]
Root: HKLM; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "DLPsimple"; ValueData: """{app}\DLPsimple.Client.exe"""; Flags: uninsdeletevalue

[Icons]
Name: "{autoprograms}\DLPsimple"; Filename: "{app}\DLPsimple.Client.exe"; WorkingDir: "{app}"
