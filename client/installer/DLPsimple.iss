#ifndef PublishDir
  #define PublishDir "..\artifacts\win-x64"
#endif
#ifndef InstallerDir
  #define InstallerDir "..\artifacts\installer"
#endif
#ifndef AppBuildVersion
  #define AppBuildVersion "0.40.3"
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
Source: "..\..\scripts\windows\AutoUpdateClient.ps1"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\..\scripts\windows\DeviceControlService.ps1"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\..\scripts\windows\ConfigureAgentProtection.ps1"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\..\scripts\windows\VerifyUninstallToken.ps1"; DestDir: "{app}"; Flags: ignoreversion
Source: "client.example.json"; DestDir: "{commonappdata}\DLPsimple"; DestName: "client.json"; Flags: onlyifdoesntexist uninsneveruninstall

[Dirs]
Name: "{commonappdata}\DLPsimple\shared"; Permissions: users-modify; Flags: uninsneveruninstall

[Run]
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File ""{app}\DeviceControlService.ps1"" -Install"; StatusMsg: "Регистрация службы управления USB DLPsimple..."; Flags: runhidden waituntilterminated
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File ""{app}\AutoUpdateClient.ps1"" -Install"; StatusMsg: "Регистрация задачи автообновления DLPsimple..."; Flags: runhidden waituntilterminated

[UninstallRun]
Filename: "{sys}\schtasks.exe"; Parameters: "/Delete /TN ""DLPsimple Agent Update"" /F"; Flags: runhidden waituntilterminated; RunOnceId: "RemoveAgentUpdateTask"
Filename: "{sys}\schtasks.exe"; Parameters: "/Delete /TN ""DLPsimple Auto Update"" /F"; Flags: runhidden waituntilterminated; RunOnceId: "RemoveAutoUpdateTask"

[UninstallDelete]
Type: files; Name: "{commonappdata}\DLPsimple\stealth.flag"
Type: files; Name: "{commonappdata}\DLPsimple\tamper.flag"
Type: files; Name: "{commonappdata}\DLPsimple\tamper.token"

[Registry]
Root: HKLM; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "DLPsimple"; ValueData: """{app}\DLPsimple.Client.exe"""; Flags: uninsdeletevalue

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

function ApplyDeploymentFiles(): Boolean;
var
  SourceDir, ConfigSource, TokenSource, ConfigDest, TokenDir, TokenDest, Params: String;
  Data: AnsiString;
  Attributes: Cardinal;
  ResultCode: Integer;
begin
  Result := True;
  SourceDir := ExpandConstant('{src}');
  ConfigDest := ExpandConstant('{commonappdata}\DLPsimple\client.json');
  ConfigSource := AddBackslash(SourceDir) + 'client.json';
  Attributes := ReadAttributes(ConfigSource);
  if (Attributes <> $FFFFFFFF) and ((Attributes and ($10 or $400)) = 0) then
  begin
    if not LoadStringFromFile(ConfigSource, Data) then
    begin
      Log('DLPsimple: не удалось прочитать client.json из комплекта.');
      Result := False;
    end
    else if (Length(Data) <= 2) or (Length(Data) > 65536) or (Ord(Data[1]) <> 123) then
    begin
      Log('DLPsimple: пропущен некорректный client.json из комплекта.');
      Result := False;
    end
    else if not SaveStringToFile(ConfigDest, Data, False) then
    begin
      Log('DLPsimple: не удалось применить client.json из комплекта.');
      Result := False;
    end;
  end;

  TokenSource := AddBackslash(SourceDir) + 'enroll.token';
  Attributes := ReadAttributes(TokenSource);
  if (Attributes <> $FFFFFFFF) and ((Attributes and ($10 or $400)) = 0) then
  begin
    if not LoadStringFromFile(TokenSource, Data) then
    begin
      Result := False;
    end
    else
    begin
      TokenDir := ExpandConstant('{localappdata}\DLPsimple');
      if not ForceDirectories(TokenDir) then
      begin
        Result := False;
      end
      else
      begin
        TokenDest := TokenDir + '\enroll.token';
        if not SaveStringToFile(TokenDest, Data, False) then
        begin
          Result := False;
        end
        else
        begin
          Params := '/d /c ""icacls.exe" "' + TokenDest +
            '" /inheritance:r /grant:r "*S-1-5-18:F" "*S-1-5-32-544:F" "%USERDOMAIN%\%USERNAME%:F""';
          if (not Exec(ExpandConstant('{cmd}'), Params, '', SW_HIDE, ewWaitUntilTerminated, ResultCode)) or (ResultCode <> 0) then
          begin
            Log('DLPsimple: не удалось установить разрешения enroll.token.');
            Result := False;
          end;
        end;
      end;
    end;
  end;
end;

function StealthRequested(): Boolean;
begin
  Result := ExpandConstant('{param:STEALTH|0}') = '1';
end;

function TamperRequested(): Boolean;
begin
  Result := ExpandConstant('{param:TAMPER|0}') = '1';
end;

function UninstallToken(): String;
begin
  Result := ExpandConstant('{param:TOKEN|}');
end;

procedure ApplyProtectionFlags();
var
  ResultCode: Integer;
  Script, Params: String;
begin
  if (not StealthRequested()) and (not TamperRequested()) then
    Exit;
  Script := ExpandConstant('{app}\ConfigureAgentProtection.ps1');
  Params := '-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File "' + Script + '"';
  if StealthRequested() then
    Params := Params + ' -Stealth';
  if TamperRequested() then
    Params := Params + ' -Tamper';
  if (not Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'), Params,
     '', SW_HIDE, ewWaitUntilTerminated, ResultCode)) or (ResultCode <> 0) then
    Log('DLPsimple: не удалось применить параметры защиты агента.');
end;

function InitializeUninstall(): Boolean;
var
  ResultCode: Integer;
  Script, Params: String;
begin
  Result := True;
  Script := ExpandConstant('{app}\VerifyUninstallToken.ps1');
  if not FileExists(Script) then
    Exit;
  Params := '-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File "' + Script +
    '" -Token "' + UninstallToken() + '"';
  if (not Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'), Params,
     '', SW_HIDE, ewWaitUntilTerminated, ResultCode)) or (ResultCode <> 0) then
  begin
    MsgBox('Удаление защищённого агента требует токена: запустите unins000.exe /TOKEN=<tamper.token>.',
      mbError, MB_OK);
    Result := False;
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    if not ApplyDeploymentFiles() then
      Log('DLPsimple: файлы комплекта установки применены не полностью.');
    ApplyProtectionFlags();
  end;
end;

procedure DeinitializeSetup();
begin
  if StealthRequested() then
    RegDeleteKeyIncludingSubkeys(HKLM, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{D45FBA6B-5C4E-4419-A8A6-EDB467B75509}_is1');
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ResultCode: Integer;
  Script, Params: String;
begin
  if CurUninstallStep = usUninstall then
  begin
    Script := ExpandConstant('{app}\DeviceControlService.ps1');
    if FileExists(Script) then
    begin
      Params := '-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File "' + Script +
        '" -Uninstall -Token "' + UninstallToken() + '"';
      Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'), Params,
        '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    end;
  end;
end;


procedure StopDeviceControlService();
var
  ResultCode: Integer;
begin
  Exec(ExpandConstant('{sys}\sc.exe'), 'query DLPsimpleDeviceControl', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  if ResultCode = 1060 then
    Exit;
  Exec(ExpandConstant('{sys}\sc.exe'), 'stop DLPsimpleDeviceControl', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  { Upgrades from 0.20.0-0.20.2 could kill the service process; wait out the SCM
    failure restart (5 s) and stop the restarted instance before copying files. }
  Sleep(6000);
  Exec(ExpandConstant('{sys}\sc.exe'), 'stop DLPsimpleDeviceControl', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(2500);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM DLPsimple.Client.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(1000);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  DirectoryPath: String;
  Attributes, DescriptorSize: Cardinal;
  Security: TDirectorySecurity;
begin
  Result := '';
  StopDeviceControlService();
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
