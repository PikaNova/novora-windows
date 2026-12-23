#requires -Version 5.1
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$root = Join-Path $env:TEMP ('novora-inno-full-upgrade-' + [Guid]::NewGuid().ToString('N'))
function Assert([bool]$Condition, [string]$Message) { if (-not $Condition) { throw $Message }; Write-Output "PASS: $Message" }
function Invoke-Smoke([string]$Name) {
  $output = & (Join-Path $PSScriptRoot $Name) 2>&1
  if (-not $? -or @($output | Where-Object { $_ -match 'SMOKE PASS' }).Count -eq 0) { throw "$Name failed:`n$($output -join "`n")" }
  Write-Output ($output | Where-Object { $_ -match 'SMOKE PASS' } | Select-Object -Last 1)
}
New-Item -ItemType Directory -Force -Path $root | Out-Null
try {
  Invoke-Smoke 'smoke-full-install.ps1'
  Invoke-Smoke 'smoke-install-recovery-resilience.ps1'
  $modelSource = Join-Path $PSScriptRoot 'Novora.Updater\FullInstallWindowModel.cs'
  $windowSource = Join-Path $PSScriptRoot 'Novora.Updater\FullInstallWindow.xaml.cs'
  $project = Join-Path $root 'WindowModelSmoke.csproj'
  $program = Join-Path $root 'Program.cs'
  $projectText = @"
<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net8.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup><ItemGroup><Compile Include="$modelSource" Link="FullInstallWindowModel.cs" /></ItemGroup></Project>
"@
  [IO.File]::WriteAllText($project, $projectText, (New-Object Text.UTF8Encoding($false)))
  $lines = @(
    'using Novora.Updater;',
    'using System.Text.Json;',
    'static void Check(bool ok, string m) { if (!ok) throw new Exception(m); Console.WriteLine("PASS: " + m); }',
    'var r=args[0]; var p=Path.Combine(r,"staging","updater","progress.json"); var j=Path.Combine(r,"data","config","windows-install-state.json"); var q=Path.Combine(r,"staging","updater","result.json"); Directory.CreateDirectory(Path.GetDirectoryName(p)!); Directory.CreateDirectory(Path.GetDirectoryName(j)!); const string id="c114216d-a634-44b2-a8ec-253c2ce77fba";',
    'var o=FullInstallWindowOptions.Parse(new[]{"--install-root",Path.Combine(r,"program"),"--data-root",Path.Combine(r,"data"),"--staging-root",Path.Combine(r,"staging"),"--version","2.8.6","--install-kind","existing","--attempt-id",id}); var t=DateTimeOffset.UtcNow;',
    'Check(o.ProgressPath==Path.GetFullPath(Path.Combine(r,"staging","updater","progress.json")) && o.ResultPath==Path.GetFullPath(Path.Combine(r,"staging","updater","result.json")) && o.LogPath==Path.GetFullPath(Path.Combine(r,"data","logs","maintenance.log")) && o.AttemptId==id,"handoff carries matching progress/result/log paths and attempt identity");',
    'void W(string f, object x)=>File.WriteAllText(f,JsonSerializer.Serialize(x)); void P(string s,string i,int e=0)=>W(p,new{stage=s,item=i,status="running",elapsedSeconds=e,attemptId=id});',
    'P("upgrade","Closing old Novora ControlCenter and Tray"); W(j,new{phase="preflight",attemptId=id}); var x=FullInstallProgressReader.Read(o,t); Check(!x.IsTerminal && x.Percent is null && x.Action!.Contains("Tray"),"running ControlCenter and Tray closure is visible with no invented percent");',
    'P("backup","Creating PostgreSQL pre-install protection backup",73); x=FullInstallProgressReader.Read(o,t); Check(x.Stage==FullInstallStage.ProtectData && x.Elapsed.TotalSeconds==73 && !x.IsTerminal,"long backup stays visible and nonterminal");',
    'P("deploy","Deploying new version",98); x=FullInstallProgressReader.Read(o,t); Check(x.Stage==FullInstallStage.ReplaceProgram && !x.IsTerminal,"program replacement remains in progress");',
    'P("restore","Importing PostgreSQL protection backup and restoring services",142); x=FullInstallProgressReader.Read(o,t); Check(x.Stage==FullInstallStage.RestoreDataAndServices && !x.IsTerminal,"data restore and service recovery remain visible");',
    'P("health","Waiting for new version health check",181); x=FullInstallProgressReader.Read(o,t); Check(x.Stage==FullInstallStage.VerifyAndStart && !x.IsTerminal && FullInstallProgressReader.ReadResult(o) is null,"long health check stays open until worker result receipt");',
    'W(q,new{ok=true,version="2.8.6",attemptId="d3333333-a634-44b2-a8ec-253c2ce77fba"}); Check(FullInstallProgressReader.ReadResult(o) is null,"stale result from another install attempt is ignored"); File.Delete(q);',
    'W(j,new{phase="completed",attemptId=id,productVersion="2.8.6"}); W(q,new{ok=true,version="2.8.6",attemptId=id}); x=FullInstallProgressReader.Read(o,t); Check(x.IsTerminal && x.IsSuccess && x.TargetVersion=="2.8.6" && x.LogPath==o.LogPath,"success result closes handoff with new version and correlated log path");',
    'File.Delete(q); W(j,new{phase="rolling-back",attemptId=id,productVersion="2.8.5"}); P("recovery","Restoring complete old program snapshot",210); x=FullInstallProgressReader.Read(o,t); Check(!x.IsTerminal && x.RollbackStatus is not null && x.RollbackStatus.Length > 0,"window remains open while rollback runs");',
    'W(j,new{phase="rolled-back",attemptId=id,productVersion="2.8.5"}); W(q,new{ok=false,error="simulated deployment failure",rollbackStatus="rolled-back",attemptId=id}); x=FullInstallProgressReader.Read(o,t); Check(x.IsTerminal && x.IsFailure && x.FailureReason=="simulated deployment failure" && x.RollbackStatus!.Contains("rolled-back") && x.LogPath==o.LogPath,"failed transaction reports reason, completed rollback and log path");',
    'W(j,new{phase="recovery-failed",attemptId=id,lastError="mock service registration failure"}); W(q,new{ok=false,error="mock service registration failure",attemptId=id}); x=FullInstallProgressReader.Read(o,t); Check(x.IsFailure && x.RollbackStatus is not null && x.RollbackStatus.Length > 0 && x.FailureStage is not null,"rollback failure reports terminal failed stage and actual recovery error");'
  )
  [IO.File]::WriteAllText($program, ($lines -join "`n"), (New-Object Text.UTF8Encoding($false)))
  $run = & dotnet run --project $project --configuration Release -- $root 2>&1
  if ($LASTEXITCODE -ne 0) { throw "Window model smoke failed:`n$($run -join "`n")" }
  $run | ForEach-Object { Write-Output $_ }
  $windowText = [IO.File]::ReadAllText($windowSource)
  Assert ($windowText -match 'if \(!finished\)\s*\{\s*e\.Cancel = true;\s*WindowState = WindowState\.Minimized;') 'window close is prevented and minimized until terminal worker result'

  # Static contract checks catch wiring/order regressions that mocked transaction
  # fixtures cannot prove. They inspect source only; this script never runs Inno.
  $inno = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'Novora.iss'))
  $handoff = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'launch-setup.ps1'))
  $worker = [IO.File]::ReadAllText($windowSource)
  $workerProgram = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'Novora.Updater\Program.cs'))
  $runner = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'install-runner.ps1'))
  $prepare = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'prepare-install.ps1'))
  $restore = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'restore-install-services.ps1'))

  $ensure = [regex]::Match($inno, '(?s)function EnsureNovoraClientsClosed: Boolean;.*?^end;', [Text.RegularExpressions.RegexOptions]::Multiline).Value
  $curStep = [regex]::Match($inno, '(?s)procedure CurStepChanged\(CurStep: TSetupStep\);.*?^end;', [Text.RegularExpressions.RegexOptions]::Multiline).Value
  $earlyWindow = [regex]::Match($inno, '(?s)procedure StartEarlyInstallWindow;.*?^end;', [Text.RegularExpressions.RegexOptions]::Multiline).Value
  $deinitialize = [regex]::Match($inno, '(?s)procedure DeinitializeSetup;.*?^end;', [Text.RegularExpressions.RegexOptions]::Multiline).Value
  $readyMarker = $worker
  $stageFunction = [regex]::Match($inno, '(?s)function GetStagingRoot\(Param: String\): String;\s*begin(.*?)\bend;').Groups[1].Value
  Assert ($stageFunction.Contains('{commonappdata}\Novora\install-staging') -and $stageFunction -notmatch '\{app\}') 'staged payload is outside the old install root and survives uninstall'
  Assert ($inno -match 'MsgBox\(' -and $inno -match '<> IDYES' -and $inno -match 'if not EnsureNovoraClientsClosed then') 'Inno requires explicit consent and exits before staging when refused'
  Assert ($ensure -match 'if WizardSilent then begin\s*Log\(''Novora preflight: silent full uninstall upgrade rejected' -and $ensure -match 'if WizardSilent then begin\s*Log\(''Novora preflight: silent full uninstall upgrade rejected[^\r\n]*\r?\n\s*Result := False') 'silent overwrite is rejected before any install transaction starts'
  $consentCall = $inno.IndexOf('if not EnsureNovoraClientsClosed then', [StringComparison]::Ordinal)
  $stageAssignment = $inno.IndexOf('StagingRoot := GetStagingRoot', $consentCall, [StringComparison]::Ordinal)
  Assert ($consentCall -ge 0 -and $stageAssignment -gt $consentCall) 'user consent is checked before transaction staging begins'
  Assert ($curStep -match '(?s)\(CurStep = ssInstall\).*?WizardForm\.Hide.*?StartEarlyInstallWindow' -and $curStep -match 'IsExistingInstall' -and $inno -match 'InstallWindowStarted := True') 'overwrite starts the WPF window in ssInstall before the ordinary copy phase'
  Assert ($earlyWindow -match '--full-install-ui' -and $earlyWindow -match '--setup-process-id' -and $earlyWindow -match '--ui-ready-path' -and $earlyWindow -match 'ExecAsOriginalUser' -and $earlyWindow -match 'FileExists\(ReadyPath\)' -and $earlyWindow -match 'InstallWindowStarted := True' -and $earlyWindow -match '\{localappdata\}\\Novora\\install-ui-ready-') 'Inno waits for the rendered UI ready marker in the interactive user profile before continuing hidden payload staging'
  Assert ($deinitialize -match 'if \(not LaunchScheduled\) or InstallWindowStarted then') 'DeinitializeSetup skips launch-setup after the early overwrite window has started'
  $readyWrite = $readyMarker.IndexOf('ContentRendered +=', [StringComparison]::Ordinal)
  $readyFunction = $readyMarker.IndexOf('WriteUiReadyMarker', [StringComparison]::Ordinal)
  $workerStart = $readyMarker.IndexOf('Process.Start(start)', [StringComparison]::Ordinal)
  $setupWait = $readyMarker.IndexOf('WaitForExitAsync', [StringComparison]::Ordinal)
  Assert ($readyWrite -ge 0 -and $readyFunction -gt $readyWrite -and $setupWait -ge 0 -and $workerStart -gt $setupWait) 'WPF writes ready only after rendering and waits for Inno exit before starting elevated worker'
  Assert ($handoff -match '\$stageParent.*install-staging' -and $handoff -match 'Test-Path -LiteralPath \$stagePath') 'fallback handoff validates the external ProgramData staging root'
  Assert ($worker -match 'Verb = "runas"' -and $worker -match '"--offline-full-install"' -and $worker -match 'WaitForExitAsync') 'visible window starts elevated full-install worker and waits for it'
  $workerLaunch = $worker.IndexOf('Process.Start(start)', [StringComparison]::Ordinal)
  $workerWait = $worker.IndexOf('await worker.WaitForExitAsync()', $workerLaunch, [StringComparison]::Ordinal)
  Assert ($workerLaunch -ge 0 -and $workerWait -gt $workerLaunch) 'window launches the worker before waiting for its terminal result'
  Assert ($workerProgram -match 'dataStage' -and $workerProgram -match 'install-staging' -and $workerProgram -match 'invocation\.StagingRoot') 'worker accepts the validated ProgramData staging root used by Inno'
  Assert ($runner -match 'PrepareOnly' -and $runner -match 'DeployStagedOnly' -and $runner -match 'restore-install-services\.ps1') 'transaction runner has explicit prepare, deploy and final recovery/verification phases'
  Assert ($prepare -match 'Invoke-NovoraPreInstallBackup' -and $prepare -match 'Stop-NovoraOwnedProcessTrees' -and $prepare -match 'sc\.exe' -and $prepare -match 'Clear-NovoraProgramRoot') 'preparation protects data, stops old processes/services and clears the old program tree'
  $oldClientStop = $prepare.IndexOf('Stop-NovoraOwnedProcessTrees', [StringComparison]::Ordinal)
  $protectionBackup = $prepare.IndexOf('Invoke-NovoraPreInstallBackup', [StringComparison]::Ordinal)
  Assert ($oldClientStop -ge 0 -and $protectionBackup -gt $oldClientStop) 'old clients/process trees are stopped before the protection backup begins'
  Assert ($restore -match 'Wait-NovoraHealth' -and $restore -match "'completed'" -and $restore -match "'rolled-back'" -and $restore -match "'recovery-failed'") 'commit is health-gated and records rollback success/failure distinctly'
  Write-Output 'INNO FULL UPGRADE SMOKE PASS (isolated fixtures and static source contract checks; not a real Inno/VM install; SCM, process, database, health and result mocked)'
} finally { Write-Output "Retained isolated fixtures: $root" }
