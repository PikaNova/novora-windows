#requires -Version 5.1
# Real launcher/coordinator, fake updater and desktop adapter. No visible UI,
# SCM, database, ARP, scheduled tasks or real installation paths are touched.
[CmdletBinding()]
param(
  [switch]$CloseSetup,
  [ValidateRange(0, 25000)][int]$InitialObserverDelayMilliseconds = 0
)
$ErrorActionPreference = 'Stop'
function Assert([bool]$Condition, [string]$Message) {
  if (-not $Condition) { throw $Message }
  Write-Output "PASS: $Message"
}
$root = Join-Path ([IO.Path]::Combine([Environment]::GetFolderPath('LocalApplicationData'), 'Temp')) ('novora-observer-handoff-' + [Guid]::NewGuid().ToString('N'))
$data = Join-Path $root 'ProgramData with spaces'
$attempt = Join-Path $data 'Updates\attempt-fixture'
$bundle = $attempt + '-bundle'
$updaterDir = Join-Path $attempt 'updater'
$install = Join-Path $root 'Program Files\Novora'
New-Item -ItemType Directory -Force -Path $updaterDir, $bundle, $install | Out-Null
$updater = Join-Path $updaterDir 'NovoraUpdater.exe'
$code = @'
using System;
using System.IO;
using System.Threading;
public static class FakeObservedInstaller {
  static string Arg(string[] a, string name) { int i=Array.IndexOf(a,name); return i<0 ? null : a[i+1]; }
  public static int Main(string[] a) {
    string root=Arg(a,"--attempt-dir"), id=Arg(a,"--attempt-id");
    if (a[0]=="--full-install-ui") {
      if (Arg(a,"--observe-only")!="true" || Arg(a,"--owner-pid")==null || Arg(a,"--owner-start-ticks")==null) return 9;
      int ownerId; long ownerTicks;
      if(!Int32.TryParse(Arg(a,"--owner-pid"),out ownerId) || !Int64.TryParse(Arg(a,"--owner-start-ticks"),out ownerTicks)) return 10;
      using(var owner=System.Diagnostics.Process.GetProcessById(ownerId)) { if(owner.HasExited || owner.StartTime.ToUniversalTime().Ticks!=ownerTicks) return 12; }
      if (Directory.GetFiles(root,"observer-*.fixture").Length==0) Thread.Sleep(__INITIAL_OBSERVER_DELAY__);
      File.WriteAllText(Path.Combine(root,"observer-"+Guid.NewGuid().ToString("N")+".fixture"),id);
      string name=Environment.GetEnvironmentVariable("NOVORA_SETUP_WINDOW_READY_EVENT");
      if (!String.IsNullOrEmpty(name)) { using(var ready=EventWaitHandle.OpenExisting(name)) ready.Set(); }
      return 11; // Close the observer immediately. Never start a worker here.
    }
    if (a[0]=="--offline-full-install") {
      File.AppendAllText(Path.Combine(root,"worker-launches.fixture"), id+"\n");
      // Only the test releases the Host. A cold observer must not race a second timeout.
      while(!File.Exists(Path.Combine(root,"release-worker.fixture"))) Thread.Sleep(50);
      File.Copy(Path.Combine(root+"-bundle","install-handoff.json"),Path.Combine(root,@"updater\client-launch-request.json"));
    } else if (a[0]!="--finalize-client-launch") return 7;
    bool final=a[0]=="--finalize-client-launch";
    File.WriteAllText(Path.Combine(root,@"updater\result.json"),"{\"attemptId\":\""+id+"\",\"version\":\"2.8.5\",\"ok\":"+(final?"true":"false")+",\"status\":\""+(final?"succeeded":"awaiting-client-launch")+"\",\"exitCode\":"+(final?"0":"10")+"}");
    if(final) File.WriteAllText(Path.Combine(root,"finalized.fixture"),id);
    return final?0:10;
  }
}
'@
$code = $code.Replace('__INITIAL_OBSERVER_DELAY__', [string]$InitialObserverDelayMilliseconds)
Add-Type -TypeDefinition $code -OutputAssembly $updater -OutputType WindowsApplication
$source = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'launch-setup.ps1'))
$ast = [Management.Automation.Language.Parser]::ParseInput($source, [ref]$null, [ref]$null)
$desktop = $ast.Find({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Start-PostInstallClients' }, $true)
$source = $source.Replace($desktop.Extent.Text, 'function Start-PostInstallClients { return [ordered]@{ clientLaunchStatus="succeeded"; clientLaunchTarget="control-center-and-tray"; centerWindowObserved=$true; trayProcessObserved=$true } }')
# Failure paths must remain headless too; retain the real error in the trace/stderr.
$showError = $ast.Find({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Show-InstallError' }, $true)
$source = $source.Replace($showError.Extent.Text, 'function Show-InstallError([string]$Message) { Write-InstallTrace ("event=fixture-install-error phase={0} error={1}" -f $script:InstallPhase,$Message); [Console]::Error.WriteLine($Message) }')
$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
  # Same established non-elevated owner adapter as smoke-install-handoff.ps1.
  $source = $source.Replace("[Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')", '[Security.Principal.WindowsIdentity]::GetCurrent().User')
}
$launcher = Join-Path $root 'launch fixture.ps1'
[IO.File]::WriteAllText($launcher, $source, [Text.UTF8Encoding]::new($true))
$manifest = Join-Path $attempt 'payload-hashes.json'
[IO.File]::WriteAllText($manifest, '{"format":1,"targetProduct":"PikaNova/Novora","version":"2.8.5","buildId":"0123456789ab","files":[]}')
$expected = (Get-FileHash -LiteralPath $manifest).Hash
# Use the production Windows argument quoting function, not shell interpolation.
$quote = $ast.Find({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Quote-WindowsArgument' }, $true)
. ([scriptblock]::Create($quote.Extent.Text))
$arguments = @('-NoProfile','-NonInteractive','-ExecutionPolicy','Bypass','-File',$launcher,
  '-InstallRoot',$install,'-AttemptRoot',$attempt,'-DataRoot',$data,'-Version','2.8.5',
  '-InstallKind','existing','-Mode','Resume','-ExpectedManifestSha256',$expected)
$start = New-Object Diagnostics.ProcessStartInfo
$start.FileName = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
$start.Arguments = ($arguments | ForEach-Object { Quote-WindowsArgument $_ }) -join ' '
$start.UseShellExecute = $false; $start.CreateNoWindow = $true
$start.RedirectStandardOutput = $true; $start.RedirectStandardError = $true
$launcherProcess = [Diagnostics.Process]::Start($start)
$stdoutTask = $launcherProcess.StandardOutput.ReadToEndAsync()
$stderrTask = $launcherProcess.StandardError.ReadToEndAsync()
$reopened = $null
try {
  $clock = [Diagnostics.Stopwatch]::StartNew()
  do {
    $links = @(Get-ChildItem (Join-Path $data 'Updates') -Filter '*.lnk')
    $firstObservers = @(Get-ChildItem $attempt -Filter 'observer-*.fixture')
    $workerStarted = Test-Path -LiteralPath (Join-Path $attempt 'worker-launches.fixture')
    if ($links.Count -and $firstObservers.Count -and $workerStarted) { break }
    Start-Sleep -Milliseconds 50
  } while (-not $launcherProcess.HasExited -and $clock.ElapsedMilliseconds -lt 60000)
  Assert ($links.Count -eq 1 -and $firstObservers.Count -eq 1 -and $workerStarted -and -not $launcherProcess.HasExited -and -not (Test-Path -LiteralPath (Join-Path $updaterDir 'result.json'))) 'closing the first observer leaves the real launcher waiting on the live Host'
  Assert ($links[0].Name -cmatch '^install-progress-[a-f0-9-]{36}\.lnk$') 'reconnect shortcut file name is independent of the Windows system code page'
  $shell = New-Object -ComObject WScript.Shell
  $link = $shell.CreateShortcut($links[0].FullName)
  Assert ($link.TargetPath -ieq $updater -and $link.Arguments.Contains('--observe-only') -and $link.Arguments.Contains('--attempt-id')) 'real reconnect shortcut targets the original updater and observer-only invocation'
  $reopenStart = New-Object Diagnostics.ProcessStartInfo
  $reopenStart.FileName = $link.TargetPath; $reopenStart.Arguments = $link.Arguments
  $reopenStart.WorkingDirectory = $link.WorkingDirectory
  $reopenStart.UseShellExecute = $false; $reopenStart.CreateNoWindow = $true
  $reopened = [Diagnostics.Process]::Start($reopenStart)
  Assert ($reopened.WaitForExit(5000) -and $reopened.ExitCode -eq 11) 'same-attempt shortcut can reopen and detach again without another installation'
  $observers = @(Get-ChildItem $attempt -Filter 'observer-*.fixture')
  $workers = @([IO.File]::ReadAllLines((Join-Path $attempt 'worker-launches.fixture')))
  Assert ($observers.Count -eq 2 -and $workers.Count -eq 1 -and [IO.File]::ReadAllText($observers[0].FullName) -eq $workers[0] -and [IO.File]::ReadAllText($observers[1].FullName) -eq $workers[0]) 'both observers share the one original transaction and worker'
  if ($CloseSetup) {
    # Terminate only the watchdog created by this fixture, simulating Setup exit.
    $launcherProcess.Kill(); $launcherProcess.WaitForExit()
    Assert $true 'simulated Setup/watchdog has actually exited before Host completion'
  }
  [IO.File]::WriteAllText((Join-Path $attempt 'release-worker.fixture'), '')
  Assert ($launcherProcess.WaitForExit(15000)) 'detached installation finishes without any observer window'
  if ($CloseSetup) {
    $clock.Restart()
    while (((-not (Test-Path (Join-Path $attempt 'finalized.fixture'))) -or (Test-Path -LiteralPath $links[0].FullName)) -and $clock.ElapsedMilliseconds -lt 15000) { Start-Sleep -Milliseconds 50 }
  }
  Assert (($CloseSetup -or $launcherProcess.ExitCode -eq 0) -and (Test-Path (Join-Path $attempt 'finalized.fixture'))) 'independent coordinator still launches clients and commits their final receipt'
  $result = Get-Content (Join-Path $updaterDir 'result.json') -Raw | ConvertFrom-Json
  Assert ($result.ok -and $result.attemptId -eq $workers[0] -and $result.status -eq 'succeeded') 'final result identity belongs to the original attempt'
  Assert (-not (Test-Path -LiteralPath $links[0].FullName)) 'completed handoff removes the temporary reconnect shortcut'
  Write-Output 'SETUP OBSERVER HANDOFF SMOKE PASS (real launcher; isolated updater/desktop adapters)'
} catch {
  Write-Output ("Observer startup state: elapsedMs={0}; links={1}; observers={2}; workerStarted={3}; launcherExited={4}; initialObserverDelayMs={5}" -f $clock.ElapsedMilliseconds,$links.Count,$firstObservers.Count,$workerStarted,$launcherProcess.HasExited,$InitialObserverDelayMilliseconds)
  if ($launcherProcess.HasExited) { Write-Output ("Launcher exit code: {0}" -f $launcherProcess.ExitCode) }
  throw
} finally {
  [IO.File]::WriteAllText((Join-Path $attempt 'release-worker.fixture'), '')
  if (-not $launcherProcess.HasExited) { [void]$launcherProcess.WaitForExit(20000) }
  foreach ($task in @($stdoutTask, $stderrTask)) {
    if ($task.Wait(5000)) { if ($task.Result) { Write-Output $task.Result } }
    else { Write-Output 'Launcher output is still owned by a live continuation.' }
  }
  $trace = Join-Path $data 'logs\installer-handoff.log'
  if (Test-Path -LiteralPath $trace) { Get-Content -LiteralPath $trace -Encoding UTF8 }
  $launcherProcess.Dispose(); if ($reopened) { $reopened.Dispose() }
  Write-Output "Retained isolated fixtures: $root"
}
