#ifndef PublishDir
  #define PublishDir "..\artifacts\win-x64"
#endif
#ifndef InstallerDir
  #define InstallerDir "..\artifacts\installer"
#endif
#ifndef AppBuildVersion
  #define AppBuildVersion "0.2.0"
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

[Code]
type
  TDirectorySecurity = record
    Size: Cardinal;
    Descriptor: Cardinal;
    InheritHandle: Integer;
  end;

function ReadAttributes(Path: String): Cardinal;
  external 'GetFileAttributesW@kernel32.dll stdcall setuponly';
function ConvertDescriptor(Sddl: String; Revision: Cardinal;
  var Descriptor: Cardinal; var Size: Cardinal): Integer;
  external 'ConvertStringSecurityDescriptorToSecurityDescriptorW@advapi32.dll stdcall setuponly';
function CreateProtectedDirectory(Path: String; var Security: TDirectorySecurity): Integer;
  external 'CreateDirectoryW@kernel32.dll stdcall setuponly';
function ReleaseDescriptor(Descriptor: Cardinal): Cardinal;
  external 'LocalFree@kernel32.dll stdcall setuponly';

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  DirectoryPath: String;
  Attributes, DescriptorSize: Cardinal;
  Security: TDirectorySecurity;
begin
  Result := '';
  DirectoryPath := ExpandConstant('{commonappdata}\DLPsimple');
  Attributes := ReadAttributes(DirectoryPath);
  if Attributes <> $FFFFFFFF then
  begin
    if ((Attributes and $10) = 0) or ((Attributes and $400) <> 0) then
      Result := 'Недопустимый путь каталога конфигурации DLPsimple.'
    else
    begin
      Attributes := ReadAttributes(DirectoryPath + '\client.json');
      if (Attributes <> $FFFFFFFF) and ((Attributes and ($10 or $400)) <> 0) then
        Result := 'Недопустимый путь файла конфигурации DLPsimple.';
    end;
    Exit;
  end;

  { Inno Setup 6 runs 32-bit Setup even in 64-bit install mode. SECURITY_ATTRIBUTES is 12 bytes. }
  Security.Size := 12;
  Security.InheritHandle := 0;
  if ConvertDescriptor('O:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;FRFX;;;BU)',
    1, Security.Descriptor, DescriptorSize) = 0 then
  begin
    Result := 'Не удалось подготовить разрешения каталога конфигурации DLPsimple.';
    Exit;
  end;

  try
    if CreateProtectedDirectory(DirectoryPath, Security) = 0 then
      Result := 'Не удалось создать защищённый каталог конфигурации DLPsimple.';
  finally
    ReleaseDescriptor(Security.Descriptor);
  end;
end;
