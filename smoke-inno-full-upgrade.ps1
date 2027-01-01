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
  $attemptSource = Join-Path $PSScriptRoot 'Novora.Updater\AttemptDirectory.cs'
  $registrationSource = Join-Path $PSScriptRoot 'Novora.Updater\InstallRegistration.cs'
  $manifestSource = Join-Path $PSScriptRoot 'Novora.Updater\PayloadManifest.cs'
  $invocationSource = Join-Path $PSScriptRoot 'Novora.Updater\UpdateInvocation.cs'
  $updateProject = Join-Path $PSScriptRoot 'Novora.Update\Novora.Update.csproj'
  $windowSource = Join-Path $PSScriptRoot 'Novora.Updater\FullInstallWindow.xaml.cs'
  $maintenanceSource = Join-Path $PSScriptRoot 'Novora.MaintenanceCore\MaintenanceCoordinator.cs'
  $project = Join-Path $root 'WindowModelSmoke.csproj'
  $program = Join-Path $root 'Program.cs'
  $projectText = @"
<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0-windows</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup><ItemGroup><Compile Include="$modelSource" Link="FullInstallWindowModel.cs" /><Compile Include="$PSScriptRoot\Novora.Updater\OperationProgressDetails.cs" /><Compile Include="$PSScriptRoot\Novora.Updater\InstallStageCatalog.cs" /><Compile Include="$attemptSource" Link="AttemptDirectory.cs" /><Compile Include="$registrationSource" Link="InstallRegistration.cs" /><Compile Include="$manifestSource" Link="PayloadManifest.cs" /><Compile Include="$invocationSource" Link="UpdateInvocation.cs" /><Compile Include="$PSScriptRoot\Novora.Updater\UninstallRequest.cs" /><ProjectReference Include="$PSScriptRoot\Novora.MaintenanceCore\Novora.MaintenanceCore.csproj" /><ProjectReference Include="$updateProject" /></ItemGroup></Project>
"@
  [IO.File]::WriteAllText($project, $projectText, (New-Object Text.UTF8Encoding($false)))
  $lines = @(
    'using Novora.Updater;',
    'using Novora.MaintenanceCore;',
    'using System.Text.Json;',
    'static void Check(bool ok, string m) { if (!ok) throw new Exception(m); Console.WriteLine("PASS: " + m); }',
    'var r=args[0]; var a=Path.Combine(r,"data","Updates","attempt-2.8.6-fixture"); var p=Path.Combine(a,"updater","progress.json"); var j=Path.Combine(r,"data","config","windows-install-state.json"); var q=Path.Combine(a,"updater","result.json"); Directory.CreateDirectory(Path.GetDirectoryName(p)!); Directory.CreateDirectory(Path.GetDirectoryName(j)!); const string id="c114216d-a634-44b2-a8ec-253c2ce77fba";',
    'var o=FullInstallWindowOptions.Parse(new[]{"--install-root",Path.Combine(r,"program"),"--data-root",Path.Combine(r,"data"),"--attempt-dir",a,"--version","2.8.6","--install-kind","existing","--attempt-id",id}); var t=DateTimeOffset.UtcNow;',
    'Check(o.ProgressPath==Path.GetFullPath(Path.Combine(a,"updater","progress.json")) && o.ResultPath==Path.GetFullPath(Path.Combine(a,"updater","result.json")) && o.LogPath==Path.GetFullPath(Path.Combine(r,"data","logs","maintenance.log")) && o.AttemptRoot==Path.GetFullPath(a) && o.AttemptId==id,"handoff carries the ProgramData attempt root, progress/result/log paths and attempt identity");',
    'var repair=UpdateInvocation.Parse(new[]{"--offline-repair","--install-root",Path.Combine(r,"program"),"--data-root",Path.Combine(r,"data"),"--attempt-dir",a,"--version","2.8.6","--attempt-id",id}); Check(repair.OfflineRepair && repair.AttemptId==id,"offline repair preserves the handoff receipt identity");',
    'var finalizer=UpdateInvocation.Parse(new[]{"--finalize-client-launch","--install-root",Path.Combine(r,"program"),"--data-root",Path.Combine(r,"data"),"--attempt-dir",a,"--version","2.8.6","--install-kind","existing","--attempt-id",id}); Check(finalizer.FinalizeClientLaunch && !finalizer.FinalizeInitializedInstall && finalizer.InstallKind=="existing","client launch finalizer binds the existing install attempt");',
    'var registration=InstallRegistration.Values(Path.Combine(r,"program"),"2.8.6",Path.Combine(r,"data")); var uninstall=(string)registration["UninstallString"]; var quiet=(string)registration["QuietUninstallString"]; Check((string)registration["DisplayName"]=="Novora 学校服务端" && (string)registration["DisplayVersion"]=="2.8.6" && uninstall.Contains(Path.Combine("program","NovoraUninstall.exe")) && uninstall.Contains("--offline-uninstall") && uninstall.Contains("--install-root") && uninstall.Contains("--data-root") && uninstall.Contains("--desktop-path") && uninstall.Contains("--startup-path") && quiet.EndsWith("--silent true") && (int)registration["NoModify"]==1 && (int)registration["NoRepair"]==1,"Updater ARP metadata uses the stable uninstall shim and explicit roots");',
    'var silent=FullInstallWindowOptions.Parse(new[]{"--install-root",Path.Combine(r,"program"),"--data-root",Path.Combine(r,"data"),"--attempt-dir",a,"--version","2.8.6","--install-kind","fresh","--silent","true"}); Check(silent.Silent,"silent handoff uses an explicit boolean value");',
    'void W(string f, object x)=>File.WriteAllText(f,JsonSerializer.Serialize(x)); void P(string s,string i,int e=0)=>W(p,new{stage=s,item=i,status="running",elapsedSeconds=e,attemptId=id});',
    'P("upgrade","Closing old Novora ControlCenter and Tray"); W(j,new{phase="preflight",attemptId=id}); var x=FullInstallProgressReader.Read(o,t); Check(!x.IsTerminal && x.Percent is null && x.Action!.Contains("Tray"),"running ControlCenter and Tray closure is visible with no invented percent");',
    'P("backup","Creating PostgreSQL pre-install protection backup",73); x=FullInstallProgressReader.Read(o,t); Check(x.Stage==FullInstallStage.ProtectData && x.Elapsed>=TimeSpan.Zero && !x.IsTerminal,"long backup stays visible and nonterminal");',
    'P("deploy","Deploying new version",98); x=FullInstallProgressReader.Read(o,t); Check(x.Stage==FullInstallStage.ReplaceProgram && !x.IsTerminal,"program replacement remains in progress");',
    'P("restore","Importing PostgreSQL protection backup and restoring services",142); x=FullInstallProgressReader.Read(o,t); Check(x.Stage==FullInstallStage.RestoreDataAndServices && !x.IsTerminal,"data restore and service recovery remain visible");',
    'P("health","Waiting for new version health check",181); x=FullInstallProgressReader.Read(o,t); Check(x.Stage==FullInstallStage.VerifyAndStart && !x.IsTerminal && FullInstallProgressReader.ReadResult(o) is null,"long health check stays open until worker result receipt");',
    'W(j,new{phase="completed",attemptId=id,productVersion="2.8.6"}); W(q,new{ok=true,version="2.8.6",attemptId=id}); x=FullInstallProgressReader.Read(o,t); Check(x.IsTerminal && x.IsSuccess && x.TargetVersion=="2.8.6" && x.LogPath==o.LogPath,"success result closes handoff with new version and correlated log path");',
    'W(q,new{ok=true,version="2.8.6",metadataPending=true,attemptId=id}); File.SetLastWriteTimeUtc(q,t.UtcDateTime.AddSeconds(1)); x=FullInstallProgressReader.ReadResult(o); Check(x is { IsSuccess: true, MetadataPending: true } && x.ResultText!.Contains("待下次运行安装器重试"),"ARP failure is shown as a retryable metadata warning after successful install");',
    'W(q,new{ok=false,version="2.8.6",status="awaiting-initialization",exitCode=10,attemptId=id}); x=FullInstallProgressReader.ReadResult(o); Check(x is { IsTerminal: true, IsSuccess: false, IsFailure: false } && x.ResultText!.Contains("初始化向导"),"fresh install awaits initialization without reporting commit");',
    'var coordinator = new MaintenanceCoordinator(Path.Combine(r,"test-commit-journal.json"), "NovoraFixture-" + Guid.NewGuid()); bool committed=false, compensated=false;',
    'var plan = new MaintenancePlan("fixture-full-install", "2.8.6", [new("commit-application", _ => { committed=true; return Task.CompletedTask; }, _ => { compensated=true; return Task.CompletedTask; }), new("finalize-metadata", _ => throw new IOException("simulated metadata write failure"))], IsApplicationCommitted: () => committed);',
    'var state = await coordinator.RunAsync(plan); Check(state.Status == MaintenanceStatus.RecoveryRequired && state.FailedStage == "finalize-metadata" && !compensated, "post-commit failure does not run application rollback");',
    'File.Delete(q); W(j,new{phase="rolling-back",attemptId=id,productVersion="2.8.5"}); P("recovery","Restoring complete old program snapshot",210); x=FullInstallProgressReader.Read(o,t); Check(!x.IsTerminal && x.RollbackStatus is not null && x.RollbackStatus.Length > 0,"window remains open while rollback runs");',
    'W(j,new{phase="rolled-back",attemptId=id,productVersion="2.8.5"}); W(q,new{ok=false,error="simulated deployment failure",rollbackStatus="rolled-back",attemptId=id}); x=FullInstallProgressReader.Read(o,t); Check(x.IsTerminal && x.IsFailure && x.FailureReason=="simulated deployment failure" && x.RollbackStatus!.Contains("rolled-back") && x.LogPath==o.LogPath,"failed transaction reports reason, completed rollback and log path");',
    'W(j,new{phase="recovery-failed",attemptId=id,lastError="mock service registration failure"}); W(q,new{ok=false,error="mock service registration failure",attemptId=id}); x=FullInstallProgressReader.Read(o,t); Check(x.IsFailure && x.RollbackStatus is not null && x.RollbackStatus.Length > 0 && x.FailureStage is not null,"rollback failure reports terminal failed stage and actual recovery error");'
  )
  [IO.File]::WriteAllText($program, ($lines -join "`n"), (New-Object Text.UTF8Encoding($false)))
  $run = @(& dotnet run --project $project --configuration Release -- $root)
  if ($LASTEXITCODE -ne 0) { throw "Window model smoke failed:`n$($run -join "`n")" }
  $run | ForEach-Object { Write-Output $_ }
  $windowText = [IO.File]::ReadAllText($windowSource)
  $setupText = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'launch-setup.ps1'))
  $buildText = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'build.ps1'))
  $innoText = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'Novora.iss'))
  Assert ($setupText.Contains('if ($clientLaunchPending) {') ) 'client launch finalizer runs after both successful and failed client startup'
  Assert ($setupText.Contains('client-launch-finalized status={0}') ) 'client launch finalizer records the observed startup status'
  Assert ($windowText -match 'if \(!finished\)\s*\{\s*e\.Cancel = true;\s*WindowState = WindowState\.Minimized;') 'window close is prevented and minimized until terminal worker result'
  Assert ($buildText -match '\$payloadArchive = Join-Path \$OutputRoot' -and $buildText -match 'ZipArchiveMode]::Create' -and $buildText -match 'InstallerPayloadArchive') 'build creates the existing-install payload archive and passes it to Inno'
  Assert ($innoText -match 'InstallerPayloadArchive' -and $innoText -match 'Check: IsUpgradeInstall' -and $innoText -match 'Check: IsDirectPayloadInstall') 'Inno selects the archive for upgrades and direct payload copy for fresh installs/repair'
  Assert ($windowText -match 'ExtractPayloadArchive' -and $windowText -match 'ZipFile.OpenRead' -and $windowText -match 'payloadFilesCompleted' -and $windowText -match 'FileMode.Create') 'visible full-install window expands the archive with file progress before starting the worker'
  Write-Output 'INNO FULL UPGRADE SMOKE PASS (isolated recovery fixtures; SCM, process, database, health and result mocked)'
} finally { Write-Output "Retained isolated fixtures: $root" }
