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
SetupLogging=yes
SetupIconFile=Assets\favicon.ico
UninstallDisplayIcon={app}\favicon.ico

[Languages]
Name: "chinesesimp"; MessagesFile: "Languages\ChineseSimplified.isl"

[Files]
; Staged copies, so the runner and its version-stamped helper match the deployed payload.
Source: "{#PayloadDir}\updater\NovoraUpdater.exe"; Flags: dontcopy
Source: "{#PayloadDir}\install-runner.ps1"; Flags: dontcopy
Source: "{#PayloadDir}\operation-progress.ps1"; Flags: dontcopy
Source: "install-preflight.ps1"; Flags: dontcopy
Source: "{#PayloadDir}\vc_redist.x64.exe"; Flags: dontcopy
Source: "{#PayloadDir}\webview2-runtime-installer.exe"; Flags: dontcopy
Source: "{#PayloadDir}\backup.ps1"; Flags: dontcopy
Source: "{#PayloadDir}\prepare-install.ps1"; Flags: dontcopy
Source: "{#PayloadDir}\restore-install-services.ps1"; Flags: dontcopy
Source: "{#PayloadDir}\install-recovery.ps1"; Flags: dontcopy
Source: "{#PayloadDir}\deploy-staged-payload.ps1"; Flags: dontcopy
Source: "{#PayloadDir}\repair-install.ps1"; Flags: dontcopy
Source: "{#PayloadDir}\payload-files.json"; Flags: dontcopy
Source: "stop-running-clients.ps1"; Flags: dontcopy
Source: "launch-setup.ps1"; Flags: dontcopy
; A clean install is intentionally a direct Inno copy. Existing installs stay isolated in staging
; Full installer payloads are always staged and applied by NovoraUpdater.
Source: "{#PayloadDir}\*"; DestDir: "{code:GetStagingRoot}"; Flags: recursesubdirs ignoreversion

[Icons]
Name: "{userdesktop}\Novora"; Filename: "{app}\NovoraLauncher.exe"; WorkingDir: "{app}"; IconFilename: "{app}\favicon.ico"; Check: IsFreshInstall
Name: "{group}\Novora"; Filename: "{app}\NovoraLauncher.exe"; WorkingDir: "{app}"; IconFilename: "{app}\favicon.ico"; Check: IsFreshInstall
Name: "{group}\Novora 托盘"; Filename: "{app}\NovoraLauncher.exe"; Parameters: "--tray-host"; WorkingDir: "{app}"; IconFilename: "{app}\favicon.ico"; Check: IsFreshInstall
Name: "{userstartup}\Novora 托盘"; Filename: "{app}\NovoraLauncher.exe"; Parameters: "--tray-host"; WorkingDir: "{app}"; IconFilename: "{app}\favicon.ico"; Check: IsFreshInstall

[Code]
var
  RepairMode: Boolean;
  PurgeDataMode: Boolean;
  StagingRoot: String;
  StagingSuffix: String;
  StagingCleanupAttempted: Boolean;
  ExistingInstall: Boolean;
  RuntimeNeedsRestart: Boolean;
  LaunchScheduled: Boolean;
  InstallKind: String;
  InstallWindowStarted: Boolean;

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

function GetStagingRoot(Param: String): String;
begin
  Result := ExpandConstant('{commonappdata}\Novora\install-staging\{#AppVersion}-') + StagingSuffix;
end;

function IsExistingInstall: Boolean;
begin
  Result := ExistingInstall;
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
var
  RuntimeLog: String;
begin
  Result := True;
  if HasWebView2Runtime then exit;
  ResultCode := -1;
  ExtractTemporaryFile('webview2-runtime-installer.exe');
  RuntimeLog := ExpandConstant('{commonappdata}\Novora\logs\webview2-runtime-install.log');
  Result := ForceDirectories(ExtractFileDir(RuntimeLog)) and
    Exec(ExpandConstant('{tmp}\webview2-runtime-installer.exe'), '/silent /install',
      '', SW_HIDE, ewWaitUntilTerminated, ResultCode) and
    ((ResultCode = 0) or (ResultCode = 3010) or (ResultCode = 1638));
end;

function GetSetupProcessId(Param: String): String;
begin
  Result := IntToStr(GetCurrentProcessId());
end;

function InitializeSetup: Boolean;
begin
  RepairMode := HasCmdLineParam('/NOVORAREPAIR');
  StagingSuffix := IntToStr(GetCurrentProcessId()) + '-' + IntToStr(GetTickCount());
  Result := True;
end;

function ShouldLaunchSetup: Boolean;
begin
  { Fresh installs and successful overwrite/repair installs should return the
    desktop session to the normal launcher. Inno's runasoriginaluser handoff
    keeps the long-lived UI out of the elevated setup process. }
  Result := False;
end;

function GetLaunchSetupMode(Param: String): String;
begin
  if IsFreshInstall then Result := 'Setup'
  else Result := 'Resume';
end;

function RunUpdaterRepair: Boolean;
var
  ResultCode: Integer;
  UpdaterPath, Parameters, ResultPath: String;
  ResultContent: AnsiString;
begin
  UpdaterPath := StagingRoot + '\updater\NovoraUpdater.exe';
  ResultPath := StagingRoot + '\updater\result.json';
  if not FileExists(UpdaterPath) then begin Result := False; exit; end;
  DeleteFile(ResultPath);
  Parameters := '--offline-repair --install-root "' + ExpandConstant('{app}') +
    '" --data-root "' + ExpandConstant('{commonappdata}\Novora') +
    '" --staging-root "' + StagingRoot + '" --version "{#AppVersion}"';
  if WizardSilent then Parameters := Parameters + ' --silent true';
  if not WizardSilent then WizardForm.Hide;
  try
    Result := Exec(UpdaterPath, Parameters, StagingRoot, SW_SHOW, ewWaitUntilTerminated, ResultCode) and (ResultCode = 0);
  finally
    if not WizardSilent then begin WizardForm.Show; WizardForm.BringToFront; end;
  end;
  if Result then
    Result := LoadStringFromFile(ResultPath, ResultContent) and
      (Pos('"ok":true', Lowercase(ResultContent)) > 0);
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
  RunningText: String;
begin
  Result := True;
  if not IsExistingInstall then exit;
  ExtractTemporaryFile('stop-running-clients.ps1');
  if not RunNovoraClientShutdown(True, ResultCode) then begin
    Log('Novora preflight: failed to inspect running client processes; result=' + IntToStr(ResultCode) + '.');
    Result := False;
    exit;
  end;
  if (ResultCode <> 0) and (ResultCode <> 10) then begin
    Log('Novora preflight: running client inspection failed; result=' + IntToStr(ResultCode) + '.');
    Result := False;
    exit;
  end;
  if ResultCode = 10 then RunningText := '正在运行，安装窗口出现后将先关闭。'
  else RunningText := '未运行，仍会执行完整覆盖安装。';
  if WizardSilent then begin
    Log('Novora preflight: silent full uninstall upgrade rejected because interactive confirmation is required.');
    Result := False;
    exit;
  end;
  if MsgBox('检测到已有 Novora 安装。继续将打开 Novora“安装与更新”窗口，再关闭旧版、备份数据并完整移除旧程序和服务，随后安装此版本。PostgreSQL 数据、配置和备份将保留。' + #13#10#13#10 +
    '当前旧版控制中心或托盘' + RunningText, mbConfirmation, MB_YESNO or MB_DEFBUTTON2) <> IDYES then begin
    Result := False;
    exit;
  end;
  Log('Novora preflight: user confirmed full uninstall upgrade; clients will stop only after the visible install window is ready.');
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
  InstallRoot, RegisteredRoot, RuntimeLog, RuntimeVersion: String;
  RuntimeInstalled: Cardinal;
begin
  Result := '';
  InstallRoot := ExpandConstant('{app}');
  ExistingInstall := FileExists(InstallRoot + '\package.json') or
    FileExists(InstallRoot + '\active-version.json') or
    FileExists(InstallRoot + '\NovoraServiceHost.exe') or
    FileExists(InstallRoot + '\NovoraLauncher.exe');
  if RegQueryStringValue(HKLM, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{#AppId}_is1', 'InstallLocation', RegisteredRoot) and (RegisteredRoot <> '') then begin
    if CompareText(RemoveBackslashUnlessRoot(RegisteredRoot), RemoveBackslashUnlessRoot(InstallRoot)) <> 0 then begin
      Result := '已有 Novora 安装位于 ' + RegisteredRoot + '。请使用原安装目录升级或修复。';
      exit;
    end;
    ExistingInstall := True;
  end;
  if RepairMode and not IsExistingInstall then begin
    Result := '未找到可修复的 Novora 安装。请移除 /NOVORAREPAIR 后执行全新安装。';
    exit;
  end;
  if IsFreshInstall then begin
    StagingRoot := GetStagingRoot('');
    InstallKind := 'fresh';
    ExtractTemporaryFile('install-preflight.ps1');
    if not Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
      '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + ExpandConstant('{tmp}\install-preflight.ps1') +
      '" -InstallRoot "' + ExpandConstant('{app}') + '" -DataRoot "' + ExpandConstant('{commonappdata}\Novora') + '"',
      '', SW_HIDE, ewWaitUntilTerminated, ResultCode) or (ResultCode <> 0) then begin
      Result := '首次安装预检未通过；未复制程序文件，请检查 ProgramData\Novora\logs\install-preflight.log；若该目录不可写，请查看 %TEMP%\Novora-install-preflight.log。';
      exit;
    end;
    if not EnsureWebView2Runtime(ResultCode) then begin
      Result := 'WebView2 x64 运行时安装未完成（代码 ' + IntToStr(ResultCode) + '）。请重新运行安装器；若仍失败，请检查 Windows 应用程序日志。';
      exit;
    end;
    if ResultCode = 3010 then begin RuntimeNeedsRestart := True; NeedsRestart := True; end;
    RuntimeInstalled := 0;
    RuntimeVersion := '';
    if RegQueryDWordValue(HKLM64, 'SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64', 'Installed', RuntimeInstalled) and
      (RuntimeInstalled = 1) and
      RegQueryStringValue(HKLM64, 'SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64', 'Version', RuntimeVersion) and
      (CompareText(RuntimeVersion, 'v14.0.0.0') >= 0) then
      exit;
    ExtractTemporaryFile('vc_redist.x64.exe');
    RuntimeLog := ExpandConstant('{commonappdata}\Novora\logs\vc-runtime-install.log');
    if not ForceDirectories(ExtractFileDir(RuntimeLog)) or
      not Exec(ExpandConstant('{tmp}\vc_redist.x64.exe'), '/install /quiet /norestart /log "' + RuntimeLog + '"',
        '', SW_HIDE, ewWaitUntilTerminated, ResultCode) or
      ((ResultCode <> 0) and (ResultCode <> 1638) and (ResultCode <> 3010)) then begin
      Result := 'Windows x64 运行库安装未完成（代码 ' + IntToStr(ResultCode) + '）。请查看 ' + RuntimeLog + '。';
      exit;
    end;
    RuntimeNeedsRestart := RuntimeNeedsRestart or (ResultCode = 3010);
    NeedsRestart := RuntimeNeedsRestart;
  end else begin
    InstallKind := 'existing';
    if not EnsureNovoraClientsClosed then begin
      Result := '检测到 Novora 仍在运行，无法安全关闭旧版本。请先关闭控制中心和托盘后重新运行安装程序。';
      exit;
    end;
    StagingRoot := GetStagingRoot('');
    ExtractTemporaryFile('NovoraUpdater.exe');
    ExtractTemporaryFile('install-runner.ps1');
    ExtractTemporaryFile('operation-progress.ps1');

    StagingCleanupAttempted := False;
    ExtractTemporaryFile('backup.ps1');
    ExtractTemporaryFile('prepare-install.ps1');
    ExtractTemporaryFile('restore-install-services.ps1');
    ExtractTemporaryFile('install-recovery.ps1');
    ExtractTemporaryFile('deploy-staged-payload.ps1');
    ExtractTemporaryFile('repair-install.ps1');
    ExtractTemporaryFile('payload-files.json');
    if not EnsureWebView2Runtime(ResultCode) then begin
      Result := 'WebView2 x64 运行时安装未完成（代码 ' + IntToStr(ResultCode) + '）。请重新运行安装器并检查 Windows 安装日志。';
      exit;
    end;
    if ResultCode = 3010 then begin RuntimeNeedsRestart := True; NeedsRestart := True; end;
  end;
end;

procedure StartEarlyInstallWindow;
var
  Parameters, UiPath, ReadyPath: String;
  ResultCode: Integer;
  Started, Ready: Boolean;
  StartedAt: LongWord;
begin
  UiPath := ExpandConstant('{tmp}\NovoraUpdater.exe');
  if not FileExists(UiPath) then RaiseException('无法启动 Novora 安装窗口，旧版未关闭、未卸载。');
  ReadyPath := ExpandConstant('{localappdata}\Novora\install-ui-ready-') + StagingSuffix + '.json';
  DeleteFile(ReadyPath);
  Parameters := '--full-install-ui --install-root "' + ExpandConstant('{app}') +
    '" --data-root "' + ExpandConstant('{commonappdata}\Novora') +
    '" --staging-root "' + StagingRoot + '" --version "{#AppVersion}" --install-kind existing' +
    ' --setup-process-id ' + IntToStr(GetCurrentProcessId()) + ' --ui-ready-path "' + ReadyPath + '"';
  Started := ExecAsOriginalUser(UiPath, Parameters, ExpandConstant('{tmp}'), SW_SHOW, ewNoWait, ResultCode);
  if not Started then RaiseException('无法启动 Novora 安装窗口，旧版未关闭、未卸载。');
  StartedAt := GetTickCount();
  Ready := False;
  while (GetTickCount() - StartedAt) < 15000 do begin
    if FileExists(ReadyPath) then begin Ready := True; break; end;
    Sleep(100);
  end;
  if not Ready then RaiseException('Novora 安装窗口未能启动并确认就绪，旧版未关闭、未卸载。');
  InstallWindowStarted := True;
  WizardForm.Hide;
  Log('Novora install window is visible before payload staging.');
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if (CurStep = ssInstall) and IsExistingInstall and not RepairMode then begin
    LaunchScheduled := True;
    { Hide the ordinary Inno copy page before handing the visible transaction to Novora. }
    WizardForm.Hide;
    try
      StartEarlyInstallWindow;
    except
      WizardForm.Show;
      WizardForm.BringToFront;
      RaiseException(GetExceptionMessage);
    end;
  end;
  if CurStep = ssPostInstall then begin
    if RepairMode then begin
      WizardForm.StatusLabel.Caption := '正在修复受管程序文件与服务注册（保留数据）...';
      if not RunUpdaterRepair then
        RaiseException('Novora 修复未完成，修复恢复记录和程序快照已保留，请查看 ProgramData\Novora\logs。');
    end else
      LaunchScheduled := True;
  end;
end;

function NeedRestart: Boolean;
begin
  Result := RuntimeNeedsRestart;
end;

procedure PersistSetupLog;
var
  SetupLogPath, PersistedLogPath: String;
begin
  SetupLogPath := ExpandConstant('{log}');
  if (SetupLogPath <> '') and FileExists(SetupLogPath) then begin
    if ForceDirectories(ExpandConstant('{commonappdata}\Novora\logs')) then begin
      PersistedLogPath := ExpandConstant('{commonappdata}\Novora\logs\inno-setup-') + GetDateTimeString('yyyymmdd-hhnnss', '-', ':') + '.log';      if FileCopy(SetupLogPath, PersistedLogPath, False) then
        Log('Novora diagnostic: persisted Inno setup log to ' + PersistedLogPath)
      else
        Log('Novora diagnostic: could not persist Inno setup log from ' + SetupLogPath);
    end else
      Log('Novora diagnostic: could not create ProgramData log directory.');
  end;
end;

procedure DeinitializeSetup;
var
  ResultCode: Integer;
  Parameters: String;
begin
  if (not LaunchScheduled) or InstallWindowStarted then begin
    PersistSetupLog;
    exit;
  end;
  ExtractTemporaryFile('launch-setup.ps1');
  if not ForceDirectories(StagingRoot) or not FileCopy(ExpandConstant('{tmp}\launch-setup.ps1'), StagingRoot + '\launch-setup.ps1', False) then begin
    Log('Novora handoff failed: could not copy launch-setup.ps1 into staging.');
    SuppressibleMsgBox('无法保存安装续跑文件，完整安装载荷已保留。请重新运行安装器。', mbError, MB_OK, IDOK);
    PersistSetupLog;
    exit;
  end;
  Log('Novora handoff: prepared staged launcher for version {#AppVersion}; kind=' + InstallKind + '; mode=' + GetLaunchSetupMode('') + '.');
  Parameters := '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + ExpandConstant('{tmp}\launch-setup.ps1') +
    '" -InstallRoot "' + ExpandConstant('{app}') + '" -StagingRoot "' + StagingRoot +
    '" -DataRoot "' + ExpandConstant('{commonappdata}\Novora') + '" -Version "{#AppVersion}" -InstallKind "' + InstallKind +
    '" -Mode "' + GetLaunchSetupMode('') + '" -SetupProcessId "' + IntToStr(GetCurrentProcessId()) + '"';
  if WizardSilent then Parameters := Parameters + ' -Silent';
  if RuntimeNeedsRestart then begin
    if WizardSilent then Parameters := Parameters + ' -Silent';
    RegWriteStringValue(HKLM, 'Software\Microsoft\Windows\CurrentVersion\RunOnce', 'NovoraFullInstallResume',
      '"' + ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe') + '" -NoProfile -ExecutionPolicy Bypass -File "' +
      StagingRoot + '\launch-setup.ps1" -InstallRoot "' + ExpandConstant('{app}') + '" -StagingRoot "' + StagingRoot +
      '" -DataRoot "' + ExpandConstant('{commonappdata}\Novora') + '" -Version "{#AppVersion}" -InstallKind "' + InstallKind +
      '" -Mode "' + GetLaunchSetupMode('') + '" -Continue');
    Log('Novora handoff: scheduled RunOnce continuation after Windows restart.');
  end else begin
    Log('Novora handoff: starting original-user PowerShell launcher; parameters=' + Parameters);
    if ExecAsOriginalUser(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'), Parameters, '', SW_HIDE, ewNoWait, ResultCode) then
      Log('Novora handoff: PowerShell launcher started; Exec result=' + IntToStr(ResultCode) + '.')
    else begin
      Log('Novora handoff failed: ExecAsOriginalUser could not start PowerShell; result=' + IntToStr(ResultCode) + '.');
      SuppressibleMsgBox('安装文件已暂存，但未能启动安装后续处理。请保留安装目录和诊断日志，并重新运行安装器。', mbError, MB_OK, IDOK);
    end;
  end;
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
