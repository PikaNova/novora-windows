#define AppName "Novora School Server"
#define AppId "4B9F8E0C-7A58-4F2D-BF62-4E9E7F5E8C12"
#ifndef AppVersion
  #error build.ps1 must pass /DAppVersion with the external Novora source package.json version
  #define AppVersion "0.0.0"
#endif
#ifndef PayloadDir
  #define PayloadDir "..\..\artifacts\windows\stage"
#endif
#ifndef InstallerOutputDir
  #define InstallerOutputDir "..\..\artifacts\windows\installer"
#endif

#ifndef PayloadManifestHash
  #error build.ps1 must pass the staged manifest SHA256
#endif
#ifndef UpdaterHash
  #error build.ps1 must pass the staged updater SHA256
#endif
#ifndef SetupLauncherHash
  #error build.ps1 must pass the staged launcher SHA256
#endif
#ifndef InstallerPayloadArchive
  #define InstallerPayloadArchive "..\..\artifacts\windows\installer-payload.zip"
#endif

[Setup]
AppId={{4B9F8E0C-7A58-4F2D-BF62-4E9E7F5E8C12}
AppName=Novora 学校服务端
AppVersion={#AppVersion}
DefaultDirName={autopf}\Novora
DefaultGroupName=Novora
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir={#InstallerOutputDir}
OutputBaseFilename=Novora-Setup-{#AppVersion}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
Uninstallable=yes
CreateUninstallRegKey=no
UpdateUninstallLogAppName=no
SetupLogging=yes
SetupMutex=Global\Novora.CompleteSetup
SetupIconFile=Assets\favicon.ico
UninstallDisplayIcon={app}\favicon.ico

[Languages]
Name: "chinesesimp"; MessagesFile: "Languages\ChineseSimplified.isl"

[Files]
Source: "install-preflight.ps1"; Flags: dontcopy
Source: "{#PayloadDir}\vc_redist.x64.exe"; Flags: dontcopy
Source: "{#PayloadDir}\webview2-runtime-installer.exe"; Flags: dontcopy
Source: "stop-running-clients.ps1"; Flags: dontcopy
Source: "prepare-attempt-directory.ps1"; Flags: dontcopy
Source: "require-runtime-restart.ps1"; Flags: dontcopy
; Full installer payloads are always staged and applied by NovoraUpdater.
Source: "{#InstallerPayloadArchive}"; DestDir: "{code:GetAttemptRoot}"; Flags: ignoreversion; Check: IsUpgradeInstall
Source: "{#PayloadDir}\updater\NovoraUpdater.exe"; DestDir: "{code:GetAttemptRoot}\updater"; Flags: ignoreversion; Check: IsUpgradeInstall
; Fresh installs and repair copy the complete payload directly. Existing installs expand one archive in the visible updater.
Source: "{#PayloadDir}\*"; DestDir: "{code:GetAttemptRoot}"; Flags: recursesubdirs ignoreversion; Check: IsDirectPayloadInstall

[Icons]
Name: "{userdesktop}\Novora"; Filename: "{app}\NovoraLauncher.exe"; WorkingDir: "{app}"; IconFilename: "{app}\favicon.ico"; Check: IsFreshInstall
Name: "{group}\Novora"; Filename: "{app}\NovoraLauncher.exe"; WorkingDir: "{app}"; IconFilename: "{app}\favicon.ico"; Check: IsFreshInstall
Name: "{group}\Novora 托盘"; Filename: "{app}\NovoraLauncher.exe"; Parameters: "--tray-host"; WorkingDir: "{app}"; IconFilename: "{app}\favicon.ico"; Check: IsFreshInstall
Name: "{userstartup}\Novora 托盘"; Filename: "{app}\NovoraLauncher.exe"; Parameters: "--tray-host"; WorkingDir: "{app}"; IconFilename: "{app}\favicon.ico"; Check: IsFreshInstall

[Code]
var
  RepairMode: Boolean;
  PurgeDataMode: Boolean;
  AttemptRoot: String;
  AttemptPrepared: Boolean;
  AttemptScriptExtracted: Boolean;
  AttemptSuffix: String;
  ExistingInstall: Boolean;
  FullInstallExitCode: Integer;
  InstallKind: String;

function GetCurrentProcessId: LongWord;
  external 'GetCurrentProcessId@kernel32.dll stdcall';
function GetTickCount: LongWord;
  external 'GetTickCount@kernel32.dll stdcall';

function HasCmdLineParam(const Param: String): Boolean;
var
  I: Integer;
begin
  Result := False;
  for I := 1 to ParamCount do
    if CompareText(ParamStr(I), Param) = 0 then begin
      Result := True;
      exit;
    end;
end;

function GetAttemptRoot(Param: String): String;
begin
  Result := ExpandConstant('{commonappdata}\Novora\Updates\attempt-{#AppVersion}-') + AttemptSuffix;
end;

function IsExistingInstall: Boolean;
begin
  Result := ExistingInstall;
end;

function IsUpgradeInstall: Boolean;
begin
  Result := ExistingInstall and not RepairMode;
end;

function IsDirectPayloadInstall: Boolean;
begin
  Result := not ExistingInstall or RepairMode;
end;

function IsFreshInstall: Boolean;
begin
  Result := not ExistingInstall and not RepairMode;
end;

function HasWebView2Runtime: Boolean;
var
  Bases: TArrayOfString;
  FindRec: TFindRec;
  I: Integer;
begin
  Result := False;
  SetArrayLength(Bases, 4);
  Bases[0] := ExpandConstant('{autopf32}\Microsoft\EdgeWebView\Application');
  Bases[1] := ExpandConstant('{autopf}\Microsoft\EdgeWebView\Application');
  Bases[2] := ExpandConstant('{commonappdata}\Microsoft\EdgeWebView\Application');
  Bases[3] := ExpandConstant('{localappdata}\Microsoft\EdgeWebView\Application');
  for I := 0 to GetArrayLength(Bases) - 1 do
    if FindFirst(Bases[I] + '\*', FindRec) then begin
      try
        repeat
          if ((FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0) and
            (FindRec.Name <> '.') and (FindRec.Name <> '..') and
            FileExists(Bases[I] + '\' + FindRec.Name + '\msedgewebview2.exe') then begin
            Result := True;
            exit;
          end;
        until not FindNext(FindRec);
      finally
        FindClose(FindRec);
      end;
    end;
end;

function EnsureWebView2Runtime(var ResultCode: Integer): Boolean;
begin
  Result := True;
  ResultCode := 0;
  if HasWebView2Runtime then exit;
  ResultCode := -1;
  ExtractTemporaryFile('webview2-runtime-installer.exe');
  Result := Exec(ExpandConstant('{tmp}\webview2-runtime-installer.exe'), '/silent /install',
      '', SW_HIDE, ewWaitUntilTerminated, ResultCode) and
    ((ResultCode = 0) or (ResultCode = 3010) or (ResultCode = 1638));
end;

function InitializeSetup: Boolean;
begin
  RepairMode := HasCmdLineParam('/NOVORAREPAIR');
  AttemptSuffix := IntToStr(GetCurrentProcessId()) + '-' + IntToStr(GetTickCount());
  Result := True;
end;

function GetLaunchSetupMode(Param: String): String;
begin
  if RepairMode then Result := 'Repair'
  else if IsFreshInstall then Result := 'Setup'
  else Result := 'Resume';
end;
function RunNovoraClientShutdown(const CheckOnly: Boolean; var ResultCode: Integer): Boolean;
var
  Parameters, ScriptPath: String;
begin
  ScriptPath := ExpandConstant('{tmp}\stop-running-clients.ps1');
  Parameters := '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + ScriptPath + '" -InstallRoot "' + ExpandConstant('{app}') + '"';
  if CheckOnly then Parameters := Parameters + ' -CheckOnly';
  Result := Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'), Parameters, '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

function EnsureNovoraClientsClosed: Boolean;
var
  ResultCode: Integer;
begin
  Result := True;
  if not IsExistingInstall then exit;
  ExtractTemporaryFile('stop-running-clients.ps1');
  if not RunNovoraClientShutdown(True, ResultCode) then begin
    Log('Novora preflight: failed to inspect running client processes; result=' + IntToStr(ResultCode) + '.');
    Result := False;
    exit;
  end;
  if ResultCode = 0 then exit;
  if ResultCode <> 10 then begin
    Log('Novora preflight: running client inspection failed; result=' + IntToStr(ResultCode) + '.');
    Result := False;
    exit;
  end;
  Log('Novora preflight: running Novora client detected under the install root.');
  if not WizardSilent then begin
    if MsgBox('检测到 Novora 控制中心或托盘仍在运行。安装前需要关闭旧版本，点击“是”后安装程序会自动关闭它们。', mbConfirmation, MB_YESNO or MB_DEFBUTTON1) <> IDYES then begin
      Result := False;
      exit;
    end;
  end;
  { The Novora installation window must be visible before the old clients are closed.
    The full-install worker closes them after the window has started. }
  Log('Novora preflight: running Novora client processes will be closed by the full-install worker after its window starts.');
end;

procedure ExtractAttemptScript;
begin
  if not AttemptScriptExtracted then begin
    ExtractTemporaryFile('prepare-attempt-directory.ps1');
    AttemptScriptExtracted := True;
  end;
end;

function CheckPendingInitialization(var ResultCode: Integer): Boolean;
begin
  ResultCode := 0;
  if not FileExists(ExpandConstant('{commonappdata}\Novora\config\windows-install-recovery.json')) and
     not FileExists(ExpandConstant('{commonappdata}\Novora\config\maintenance-transaction.json')) then begin
    Result := True;
    exit;
  end;
  ExtractAttemptScript;
  Result := Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
    '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + ExpandConstant('{tmp}\prepare-attempt-directory.ps1') +
    '" -DataRoot "' + ExpandConstant('{commonappdata}\Novora') + '" -InstallRoot "' +
    ExpandConstant('{app}') + '" -TargetVersion "{#AppVersion}" -CheckPendingInitialization',
    '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

function PrepareAttemptDirectory: Boolean;
var
  ResultCode: Integer;
begin
  ExtractAttemptScript;
  Result := Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
    '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + ExpandConstant('{tmp}\prepare-attempt-directory.ps1') +
    '" -DataRoot "' + ExpandConstant('{commonappdata}\Novora') + '" -AttemptRoot "' + AttemptRoot +
    '" -BundleExtractRoot "' + AttemptRoot + '-bundle"',
    '', SW_HIDE, ewWaitUntilTerminated, ResultCode) and (ResultCode = 0);
end;

function RuntimeRestartMessage(var NeedsRestart: Boolean; const RecordRestart: Boolean): String;
var
  ReturnCode: Integer;
begin
  Result := '';
  if RecordRestart then begin
    ExtractTemporaryFile('require-runtime-restart.ps1');
    if not Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
      '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + ExpandConstant('{tmp}\require-runtime-restart.ps1') + '"',
      '', SW_HIDE, ewWaitUntilTerminated, ReturnCode) or (ReturnCode <> 0) then
      Log('Novora prerequisites: unable to save the pending restart marker.');
  end;
  if RecordRestart or RegKeyExists(HKLM64, 'SOFTWARE\NovoraInstallerPrerequisiteRestart') then begin
    NeedsRestart := True;
    Result := '安装运行库后需要重启 Windows。Novora 安装事务尚未开始；请重启后重新运行此安装包。';
  end;
end;

function VerifyStagedHandoff: Boolean;
begin
  try
    Result := CompareText(GetSHA256OfFile(AttemptRoot + '\updater\NovoraUpdater.exe'), '{#UpdaterHash}') = 0;
    Result := Result and (CompareText(GetSHA256OfFile(AttemptRoot + '\launch-setup.ps1'), '{#SetupLauncherHash}') = 0);
  except
    Log('Novora staged handoff could not be read: ' + GetExceptionMessage);
    Result := False;
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode, I: Integer;
  InstallRoot, RegisteredRoot, RuntimeLog, RuntimeVersion, PreflightLog: String;
  RuntimeInstalled: Cardinal;
  PreflightLines: TArrayOfString;
  RetryFresh: Boolean;
begin
  Result := RuntimeRestartMessage(NeedsRestart, False);
  if Result <> '' then exit;
  if CheckForMutexes('Global\Novora.DatabaseMaintenance') then begin
    Result := '另一个 Novora 维护操作正在运行，请等待完成后重试。';
    exit;
  end;
  InstallRoot := ExpandConstant('{app}');
  if not CheckPendingInitialization(ResultCode) or ((ResultCode <> 0) and (ResultCode <> 10) and (ResultCode <> 11)) then begin
    Result := '无法检查此前的安装恢复状态，未创建新的安装暂存目录。请查看安装日志。';
    exit;
  end;
  if ResultCode = 10 then begin
    Result := 'Novora 已部署但尚未提交。请从开始菜单打开 Novora，在现有安装中完成 Windows 初始化；无需重新安装。';
    exit;
  end;
  RetryFresh := ResultCode = 11;
  ExistingInstall := FileExists(InstallRoot + '\package.json') or
    FileExists(InstallRoot + '\active-version.json') or
    FileExists(InstallRoot + '\NovoraServiceHost.exe') or
    FileExists(InstallRoot + '\NovoraLauncher.exe');
  if RegQueryStringValue(HKLM64, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{' + '{#AppId}' + '}_is1', 'InstallLocation', RegisteredRoot) and (RegisteredRoot <> '') then begin
    if CompareText(RemoveBackslashUnlessRoot(RegisteredRoot), RemoveBackslashUnlessRoot(InstallRoot)) <> 0 then begin
      Result := '已有 Novora 安装位于 ' + RegisteredRoot + '。请使用原安装目录升级或修复。';
      exit;
    end;
    ExistingInstall := True;
  end;
  if RetryFresh then begin
    if RepairMode then begin
      Result := '上次全新安装尚未提交；请退出修复模式并运行原完整安装包。';
      exit;
    end;
    ExistingInstall := False;
  end;
  if RepairMode and not IsExistingInstall then begin
    Result := '未找到可修复的 Novora 安装。请移除 /NOVORAREPAIR 后执行全新安装。';
    exit;
  end;
  InstallKind := 'existing';
  if IsFreshInstall then begin
    InstallKind := 'fresh';
    if not RetryFresh then begin
      ExtractTemporaryFile('install-preflight.ps1');
      PreflightLog := ExpandConstant('{tmp}\install-preflight.log');
      if not Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
      '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + ExpandConstant('{tmp}\install-preflight.ps1') +
      '" -InstallRoot "' + InstallRoot + '" -DataRoot "' + ExpandConstant('{commonappdata}\Novora') +
      '" -LogPath "' + PreflightLog + '"',
      '', SW_HIDE, ewWaitUntilTerminated, ResultCode) or (ResultCode <> 0) then begin
      if LoadStringsFromFile(PreflightLog, PreflightLines) then
        for I := 0 to GetArrayLength(PreflightLines) - 1 do Log(PreflightLines[I]);
      Result := '首次安装预检未通过，未复制程序文件。请查看安装日志：' + ExpandConstant('{log}');
        exit;
      end;
    end;
  end else if not EnsureNovoraClientsClosed then begin
    Result := '检测到 Novora 仍在运行，无法安全关闭旧版本。请先关闭控制中心和托盘后重新运行安装程序。';
    exit;
  end;
  if not EnsureWebView2Runtime(ResultCode) then begin
    Result := 'WebView2 x64 运行时安装未完成（代码 ' + IntToStr(ResultCode) + '）。请重新运行安装器并检查 Windows 安装日志。';
    exit;
  end;
  if ResultCode = 3010 then begin
    Result := RuntimeRestartMessage(NeedsRestart, True);
    exit;
  end;
  if IsFreshInstall then begin
    RuntimeInstalled := 0;
    RuntimeVersion := '';
    if not (RegQueryDWordValue(HKLM64, 'SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64', 'Installed', RuntimeInstalled) and
      (RuntimeInstalled = 1) and
      RegQueryStringValue(HKLM64, 'SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64', 'Version', RuntimeVersion) and
      (CompareText(RuntimeVersion, 'v14.0.0.0') >= 0)) then begin
      ExtractTemporaryFile('vc_redist.x64.exe');
      RuntimeLog := ExpandConstant('{log}') + '.vc-runtime.log';
      ResultCode := -1;
      if not Exec(ExpandConstant('{tmp}\vc_redist.x64.exe'), '/install /quiet /norestart /log "' + RuntimeLog + '"',
        '', SW_HIDE, ewWaitUntilTerminated, ResultCode) or
        ((ResultCode <> 0) and (ResultCode <> 1638) and (ResultCode <> 3010)) then begin
        Result := 'Windows x64 运行库安装未完成（代码 ' + IntToStr(ResultCode) + '）。请查看 ' + RuntimeLog + '。';
        exit;
      end;
      if ResultCode = 3010 then begin
        Result := RuntimeRestartMessage(NeedsRestart, True);
        exit;
      end;
    end;
  end;
  AttemptRoot := GetAttemptRoot('');
  if not PrepareAttemptDirectory then begin
    Result := '无法建立受保护的安装暂存目录；未部署载荷，请检查 ProgramData Novora 目录权限。';
    exit;
  end;
  AttemptPrepared := True;
end;

function RunInstallation: Integer;
var
  Parameters, PowerShellPath: String;
begin
  PowerShellPath := ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe');
  Parameters := '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + AttemptRoot +
    '\launch-setup.ps1" -InstallRoot "' + ExpandConstant('{app}') + '" -AttemptRoot "' + AttemptRoot +
    '" -DataRoot "' + ExpandConstant('{commonappdata}\Novora') + '" -Version "{#AppVersion}" -InstallKind "' + InstallKind +
    '" -Mode "' + GetLaunchSetupMode('') + '" -ExpectedManifestSha256 "{#PayloadManifestHash}"';
  if WizardSilent then Parameters := Parameters + ' -Silent';
  if not WizardSilent and not RepairMode then WizardForm.Hide;
  try
    if not Exec(PowerShellPath, Parameters, AttemptRoot, SW_HIDE, ewWaitUntilTerminated, Result) then begin
      Log('Novora handoff failed to start; result=' + IntToStr(Result) + '.');
      Result := 1;
    end;
  finally
    if not WizardSilent and not RepairMode then begin WizardForm.Show; WizardForm.BringToFront; end;
  end;
end;

procedure CleanupSetupDirectory(const Path: String);
begin
  if DirExists(Path) and not DelTree(Path, True, True, True) then
    Log('Novora setup cleanup pending: ' + Path);
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then begin
    if not VerifyStagedHandoff then begin
      { These are the protected directories made by this Setup, not recovery artifacts. }
      CleanupSetupDirectory(AttemptRoot + '-bundle');
      CleanupSetupDirectory(AttemptRoot);
      RaiseException('暂存安装程序或清单与本安装包不符，未启动安装事务。请重新运行此安装包。');
    end;
    if RepairMode then
      WizardForm.StatusLabel.Caption := '正在修复受管程序文件与服务注册（保留数据）...';
    FullInstallExitCode := RunInstallation;
    if FullInstallExitCode = 10 then begin
      Log('Novora application files deployed; initialization and application commit are pending.');
      WizardForm.FinishedHeadingLabel.Caption := 'Novora 已部署，等待初始化';
      WizardForm.FinishedLabel.Caption := '请在 Novora 初始化向导完成配置。运行检查通过后，Novora 才会提交本次安装。';
      exit;
    end;
    if FullInstallExitCode <> 0 then begin
      if not FileExists(AttemptRoot + '-bundle\install-handoff.json') then begin
        CleanupSetupDirectory(AttemptRoot);
        CleanupSetupDirectory(AttemptRoot + '-bundle');
      end;
      if RepairMode then
        RaiseException('Novora 修复未完成，修复恢复记录和程序快照已保留，请查看 ProgramData\Novora\logs。');
      RaiseException('Novora 完整安装未完成。请保留暂存与恢复材料，查看 ProgramData\Novora\logs 后重试。');
    end;
    CleanupSetupDirectory(AttemptRoot + '-bundle');
    CleanupSetupDirectory(AttemptRoot);
  end;
end;

function GetCustomSetupExitCode: Integer;
begin
  Result := FullInstallExitCode;
end;

procedure PersistSetupLog;
var
  SetupLogPath, PersistedLogPath: String;
begin
  if not AttemptPrepared then exit;
  SetupLogPath := ExpandConstant('{log}');
  if (SetupLogPath <> '') and FileExists(SetupLogPath) then begin
    if ForceDirectories(ExpandConstant('{commonappdata}\Novora\logs')) then begin
      PersistedLogPath := ExpandConstant('{commonappdata}\Novora\logs\inno-setup-') + GetDateTimeString('yyyymmdd-hhnnss', '-', ':') + '.log';
      if FileCopy(SetupLogPath, PersistedLogPath, False) then
        Log('Novora diagnostic: persisted Inno setup log to ' + PersistedLogPath)
      else
        Log('Novora diagnostic: could not persist Inno setup log from ' + SetupLogPath);
    end else
      Log('Novora diagnostic: could not create ProgramData log directory.');
  end;
end;

procedure DeinitializeSetup;
begin
  PersistSetupLog;
end;
function InitializeUninstall: Boolean;
begin
  PurgeDataMode := False;
  if not UninstallSilent then
    PurgeDataMode := MsgBox('是否同时永久删除本机 Novora 数据目录中的 PostgreSQL 数据库、配置、备份和日志？此操作无法撤销。选择“否”将保留这些数据。', mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES;
  Result := True;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ResultCode: Integer;
  Parameters: String;
  Succeeded: Boolean;
  UpdaterPath, ResultPath: String;
  ResultContent: AnsiString;
begin
  if CurUninstallStep <> usUninstall then exit;
  UpdaterPath := ExpandConstant('{app}\updater\NovoraUpdater.exe');
  ResultPath := ExpandConstant('{app}\updater\result.json');
  if not FileExists(UpdaterPath) then
    RaiseException('未找到 Novora 更新程序，服务尚未移除，卸载已停止。请先运行最新完整安装包，再重试卸载。');
  DeleteFile(ResultPath);
  Parameters := '--offline-uninstall --install-root "' + ExpandConstant('{app}') +
    '" --data-root "' + ExpandConstant('{commonappdata}\Novora') +
    '" --desktop-path "' + ExpandConstant('{userdesktop}') +
    '" --startup-path "' + ExpandConstant('{userstartup}') + '"';
  if UninstallSilent then Parameters := Parameters + ' --silent true';
  if PurgeDataMode then Parameters := Parameters + ' --purge-data true';
  if not UninstallSilent then UninstallProgressForm.StatusLabel.Caption := '正在停止 Novora 服务并处理本机数据...';
  Succeeded := Exec(UpdaterPath, Parameters, ExpandConstant('{app}'), SW_SHOW, ewWaitUntilTerminated, ResultCode);
  if Succeeded and (ResultCode = 0) then
    Succeeded := LoadStringFromFile(ResultPath, ResultContent) and
      (Pos('"ok":true', Lowercase(ResultContent)) > 0);
  if not Succeeded then
    RaiseException('卸载未完成，安装文件未删除。请检查 ProgramData\Novora\logs\uninstall.log；如果上次选择了完整删除，请再次选择“是”以继续。');
end;
procedure DeinitializeUninstall;
begin
end;
