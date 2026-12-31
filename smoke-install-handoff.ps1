#requires -Version 5.1
[CmdletBinding()]
param([string]$InteractiveUpdater)
$ErrorActionPreference = 'Stop'
$root = Join-Path $env:TEMP ('Novora handoff smoke ' + [Guid]::NewGuid().ToString('N'))
$powershell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
$install = Join-Path $root 'Program Files\Novora'
$data = Join-Path $root 'ProgramData\Novora'
$log = Join-Path $root 'preflight.log'
$attempt = Join-Path $data 'Updates\attempt-2.8.6-fixture'
$bundle = $attempt + '-bundle'
New-Item -ItemType Directory -Path $root | Out-Null

function Assert([bool]$Condition, [string]$Message) {
  if (-not $Condition) { throw $Message }
  Write-Output "PASS: $Message"
}
function Get-CimInstance {
  # Synthetic fresh Windows machine; never query or mutate the host's SCM.
  [CmdletBinding()]
  param($ClassName, $Filter, $Namespace)
  if ($orphanService -and $Filter -eq "Name='Novora'") {
    [pscustomobject]@{ PathName = '"' + (Join-Path $install 'NovoraServiceHost.exe') + '"'; StartName = 'NT AUTHORITY\LocalService' }
  }
}
function Invoke-Preflight {
  & (Join-Path $PSScriptRoot 'install-preflight.ps1') -InstallRoot $install -DataRoot $data -LogPath $log
}

$orphanService = $false
Invoke-Preflight
Assert ($LASTEXITCODE -eq 0 -and -not (Test-Path -LiteralPath $data)) 'clean preflight passes without creating the data root'
$orphanService = $true
Invoke-Preflight
Assert ($LASTEXITCODE -eq 1 -and (Test-Path -LiteralPath $log) -and -not (Test-Path -LiteralPath $data)) 'orphaned service blocks fresh install and writes only the supplied log'
$orphanService = $false
$updaterDir = Join-Path $attempt 'updater'
$cancelLogs = Join-Path $data 'logs'
New-Item -ItemType Directory -Path (Join-Path $data 'Updates'), $cancelLogs -Force | Out-Null
New-Item -ItemType File -Path (Join-Path $cancelLogs 'installer-handoff.log'), (Join-Path $cancelLogs 'inno-setup-20261227-175005.log') | Out-Null
Invoke-Preflight
Assert ($LASTEXITCODE -eq 0) 'fresh retry accepts only empty staging and known handoff diagnostics'
New-Item -ItemType Directory -Path $updaterDir -Force | Out-Null
New-Item -ItemType Directory -Path $bundle | Out-Null
Invoke-Preflight
Assert ($LASTEXITCODE -eq 1) 'existing staging tree is not mistaken for clean ProgramData'

$updater = Join-Path $updaterDir 'NovoraUpdater.exe'
$code = @'
using System;
using System.IO;
public class FakeUpdater {
  public static int Main(string[] a) {
    string cache = Environment.GetEnvironmentVariable("DOTNET_BUNDLE_EXTRACT_BASE_DIR");
    if (cache == null || !cache.EndsWith("attempt-2.8.6-fixture-bundle") || !Directory.Exists(cache)) return 4;
    bool repair = a.Length != 0 && a[0] == "--offline-repair";
    if (a.Length != (repair ? 13 : 15) || (!repair && a[0] != "--offline-full-install") ||
        a[1] != "--install-root" || !a[2].EndsWith(@"Program Files\Novora") ||
        a[3] != "--data-root" || !a[4].EndsWith(@"ProgramData\Novora") ||
        a[5] != "--attempt-dir" || a[7] != "--version" || a[8] != "2.8.6") return 2;
    int start = repair ? 9 : 11;
    if ((!repair && (a[9] != "--install-kind" || a[10] != "fresh")) ||
        a[start] != "--attempt-id" || a[start + 2] != "--silent" || a[start + 3] != "true") return 2;
    Guid id;
    if (!Guid.TryParse(a[start + 1], out id)) return 3;
        string record = File.ReadAllText(Path.Combine(cache, "install-handoff.json"));
    if (!record.Contains(id.ToString("D")) || !record.Contains("\"buildId\":\"0123456789ab\"") ||
        !record.Contains("\"operation\":\"" + (repair ? "repair" : "full-install") + "\"")) return 9;
    if (File.Exists(Path.Combine(a[6], "wrong-result.fixture"))) id = Guid.Empty;
    bool pending = File.Exists(Path.Combine(a[6], "pending.fixture"));
    bool wrongExit = File.Exists(Path.Combine(a[6], "wrong-exit.fixture"));
    bool metadata = File.Exists(Path.Combine(a[6], "metadata.fixture"));
    string status = pending ? "awaiting-initialization" : metadata ? "metadata-pending" : "succeeded";
    int code = pending ? 10 : 0;
    File.WriteAllText(Path.Combine(a[6], @"updater\result.json"),
      "{\"ok\":" + (pending ? "false" : "true") + ",\"status\":\"" + status +
      "\",\"exitCode\":" + code + ",\"version\":\"2.8.6\",\"attemptId\":\"" + id.ToString("D") + "\"}");
    return wrongExit ? 0 : code;
  }
}
'@
Add-Type -TypeDefinition $code -OutputAssembly $updater -OutputType ConsoleApplication
$launcher = Join-Path $PSScriptRoot 'launch-setup.ps1'
$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
  # Run the real launcher control flow, varying only the ACL owner (isolated fixture,
  # non-elevated). The protected production ACL is verified separately with -Live.
  $launcherCopy = Join-Path $root 'launch-setup.fixture.ps1'
  $ownerCode = "[Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')"
  $source = [IO.File]::ReadAllText($launcher)
  Assert ($source.Contains($ownerCode)) 'non-elevated fixture changes only the file ACL owner and matching write SID'
  $source = $source.Replace($ownerCode, '[Security.Principal.WindowsIdentity]::GetCurrent().User')
  [IO.File]::WriteAllText($launcherCopy, $source, [Text.UTF8Encoding]::new($true))
  $launcher = $launcherCopy
}
$manifest = Join-Path $attempt 'payload-hashes.json'
[IO.File]::WriteAllText($manifest, '{"format":1,"targetProduct":"PikaNova/Novora","version":"2.8.6","buildId":"0123456789ab","files":[]}')
$expectedHash = (Get-FileHash -LiteralPath $manifest).Hash
$record = Join-Path $bundle 'install-handoff.json'
function Invoke-Handoff([string]$Mode = 'Setup', [string]$Hash = $expectedHash) {
  & $powershell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $launcher -InstallRoot $install -AttemptRoot $attempt -DataRoot $data -Version 2.8.6 -InstallKind $(if ($Mode -eq 'Repair') { 'existing' } else { 'fresh' }) -Mode $Mode -ExpectedManifestSha256 $Hash -Silent
}
Invoke-Handoff -Hash ('a' * 64)
Assert ($LASTEXITCODE -eq 1 -and -not [IO.File]::Exists($record)) 'wrong embedded manifest digest blocks worker startup and handoff publication'
Invoke-Handoff
Assert ($LASTEXITCODE -eq 0) 'silent handoff passes the isolated runtime path and verifies the receipt on paths containing spaces'
Invoke-Handoff
Assert ($LASTEXITCODE -eq 1) 'launcher refuses to replace a published attempt record'
[IO.File]::Delete($record)
Invoke-Handoff -Mode Repair
Assert ($LASTEXITCODE -eq 0) 'repair uses the same isolated startup path and correlated receipt without launching clients'
[IO.File]::Delete($record)
[IO.File]::WriteAllText((Join-Path $attempt 'wrong-result.fixture'), '')
Invoke-Handoff
Assert ($LASTEXITCODE -eq 1) 'worker exit 0 does not mask a receipt for a different attempt'
[IO.File]::Delete((Join-Path $attempt 'wrong-result.fixture'))
[IO.File]::Delete($record)
[IO.File]::WriteAllText((Join-Path $attempt 'metadata.fixture'), '')
Invoke-Handoff
Assert ($LASTEXITCODE -eq 0) 'metadata-pending remains a committed install'
[IO.File]::Delete((Join-Path $attempt 'metadata.fixture'))
[IO.File]::Delete($record)
[IO.File]::WriteAllText((Join-Path $attempt 'pending.fixture'), '')
Invoke-Handoff
Assert ($LASTEXITCODE -eq 10 -and [IO.File]::Exists($record)) 'silent pending initialization returns 10 and retains original handoff'
[IO.File]::Delete($record)
[IO.File]::WriteAllText((Join-Path $attempt 'wrong-exit.fixture'), '')
Invoke-Handoff
Assert ($LASTEXITCODE -eq 1) 'awaiting-initialization receipt cannot turn exit 0 into a committed install'
$config = Join-Path $data 'config'
New-Item -ItemType Directory -Path $config | Out-Null
[IO.File]::WriteAllText((Join-Path $config 'windows-install-recovery.json'), '{}')
$pendingRecord = @{ phase='awaiting-initialization'; pendingInstallRoot=[IO.Path]::GetFullPath($install); pendingDataRoot=[IO.Path]::GetFullPath($data) } | ConvertTo-Json
[IO.File]::WriteAllText((Join-Path $config 'windows-install-state.json'), $pendingRecord)
& $powershell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'prepare-attempt-directory.ps1') -DataRoot $data -CheckPendingInitialization
Assert ($LASTEXITCODE -eq 10) 'pending fresh rerun probe detects the original installation without staging a new attempt'
[IO.File]::Delete((Join-Path $config 'windows-install-recovery.json'))
$maintenancePath = Join-Path $config 'maintenance-transaction.json'
foreach ($status in @('Running','RolledBack')) {
  $maintenanceRecord = @{ PlanId='full-install-fresh'; TargetVersion='2.8.6'; Status=$status
    Checkpoint=@{InstallRoot=[IO.Path]::GetFullPath($install); DataRoot=[IO.Path]::GetFullPath($data)} }
  [IO.File]::WriteAllText($maintenancePath, ($maintenanceRecord | ConvertTo-Json))
  & $powershell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'prepare-attempt-directory.ps1') -DataRoot $data -InstallRoot $install -TargetVersion '2.8.6' -CheckPendingInitialization
  Assert ($LASTEXITCODE -eq 11) "matching fresh retry is classified from its transaction ($status), not its program files"
}

# Exercise client selection without handing fixture programs to Explorer.
$scriptPath = Join-Path $PSScriptRoot 'launch-setup.ps1'
$launchAst = [Management.Automation.Language.Parser]::ParseFile($scriptPath, [ref]$null, [ref]$null)
$clientProbe = $launchAst.Find({
  param($node)
  $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Start-PostInstallClients'
}, $false)
. ([scriptblock]::Create($clientProbe.Extent.Text))
& {
  $Version = '2.8.6'
  $build = '0123456789ab'
  $activeDir = "versions/$Version-$build"
  $activeCenter = Join-Path $install 'NovoraLauncher.exe'
  $activeTray = Join-Path $install 'tray/NovoraTray.exe'
  New-Item -ItemType Directory -Path (Split-Path -Parent $activeTray) -Force | Out-Null
  [IO.File]::WriteAllText($activeCenter, '')
  [IO.File]::WriteAllText($activeTray, '')
  [IO.File]::WriteAllText((Join-Path $install 'active-version.json'), (@{ version=$Version; buildId=$build; directory=$activeDir } | ConvertTo-Json))
  $requests = New-Object 'System.Collections.Generic.List[string]'
  function Get-Process {
    [CmdletBinding()]
    param([int]$Id, [string]$Name)
    if ($Id -eq $PID -or $Name -eq 'explorer') { [pscustomobject]@{ SessionId = 1 } }
  }
  function Start-DesktopClient([string]$Target, [string]$Arguments, [string]$Link) {
    $requests.Add(([IO.Path]::GetFileName($Target) + ':' + $Arguments))
  }
  function Test-DesktopClient([string]$Target, [int]$SessionId, [switch]$RequireWindow) {
    if ($SessionId -ne 1) { throw 'Wrong desktop session.' }
    if ([IO.Path]::GetFullPath($Target) -ieq [IO.Path]::GetFullPath($activeCenter) -and $RequireWindow) { return $true }
    if ([IO.Path]::GetFullPath($Target) -ieq [IO.Path]::GetFullPath($activeTray) -and -not $RequireWindow) { return $true }
    throw 'Observed the wrong process or used the wrong window predicate.'
  }
  $launch = Start-PostInstallClients $install $attempt $build $false
  Assert ($launch.clientLaunchStatus -eq 'succeeded' -and $launch.centerWindowObserved -and $launch.trayProcessObserved -and
    (($requests -join ',') -eq 'NovoraTray.exe:,NovoraLauncher.exe:--overview')) 'committed upgrade requests and observes the installed root control center and tray'
  $requests.Clear()
  $launch = Start-PostInstallClients $install $attempt $build $true
  Assert ($launch.clientLaunchStatus -eq 'succeeded' -and $launch.centerWindowObserved -and -not $launch.trayProcessObserved -and
    (($requests -join ',') -eq 'NovoraLauncher.exe:--windows-setup')) 'pending fresh launches only the initialization wizard'
  $requests.Clear()
  $rejected = $false
  try { Start-PostInstallClients $install $attempt 'fedcba987654' $false | Out-Null } catch { $rejected = $true }
  Assert ($rejected -and $requests.Count -eq 0) 'same version with a different active build cannot launch the wrong clients'
}

if ($InteractiveUpdater) {
  # On an interactive desktop, open the real WPF window with no worker to elevate.
  Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
  $uiAttempt = Join-Path $data 'Updates\attempt-2.8.6-interactive'
  New-Item -ItemType Directory -Path $uiAttempt | Out-Null
  $arguments = '--full-install-ui --install-root "{0}" --data-root "{1}" --attempt-dir "{2}" --version 2.8.6 --install-kind existing --attempt-id {3}' -f $install,$data,$uiAttempt,[Guid]::NewGuid()
  $process = Start-Process -FilePath (Resolve-Path -LiteralPath $InteractiveUpdater).Path -ArgumentList $arguments -PassThru
  try {
    $deadline = [DateTime]::UtcNow.AddSeconds(12)
    $button = $null
    do {
      Start-Sleep -Milliseconds 200
      $process.Refresh()
      if ($process.HasExited) { throw "Window process exited before display: $($process.ExitCode)" }
      $handle = $process.MainWindowHandle
      if ($handle -eq [IntPtr]::Zero) { continue }
      $window = [Windows.Automation.AutomationElement]::FromHandle($handle)
      $byId = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, 'CloseButton')
      $button = $window.FindFirst([Windows.Automation.TreeScope]::Descendants, $byId)
      if ($button -and $button.Current.IsEnabled) { break }
    } while ([DateTime]::UtcNow -lt $deadline)
    Assert ($button -and $button.Current.IsEnabled) 'real WPF window reached the terminal no-worker state'
    $visibleText = @($window.FindAll([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.Condition]::TrueCondition) |
      ForEach-Object { $_.Current.Name })
    Assert (($visibleText -join ' ') -match '2\.8\.6' -and ($visibleText -join ' ') -match 'maintenance\.log') 'real WPF window exposes the target version and failure log'
    $button.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    Assert ($process.WaitForExit(5000) -and $process.ExitCode -eq 1) 'closing the terminal window releases the waiting installer with failure'
  } finally {
    if (-not $process.HasExited) { $process.Kill(); $process.WaitForExit() }
    $process.Dispose()
  }
}
Write-Output "INSTALL HANDOFF SMOKE PASS; fixture: $root"
