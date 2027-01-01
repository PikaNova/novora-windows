#requires -Version 7.0
[CmdletBinding()]
param([string]$FixtureRoot, [switch]$SkipBuild, [ValidateSet('all', 'unpublished-request')][string]$Scenario = 'all')
$ErrorActionPreference = 'Stop'
$repo = $PSScriptRoot
if (-not $FixtureRoot) { $FixtureRoot = Join-Path $env:TEMP ('Novora Uninstall Smoke-' + [Guid]::NewGuid().ToString('N')) }
$FixtureRoot = [IO.Path]::GetFullPath($FixtureRoot)
if (-not $FixtureRoot.StartsWith([IO.Path]::GetFullPath($env:TEMP).TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Smoke fixture must be under TEMP.' }
New-Item -ItemType Directory -Path $FixtureRoot -Force | Out-Null
$updaterBuild = Join-Path $FixtureRoot 'build-updater'
$shimBuild = Join-Path $FixtureRoot 'build-shim'
$coreBuild = Join-Path $FixtureRoot 'build-core'
function Assert([bool]$Condition, [string]$Message) { if (-not $Condition) { throw "FAIL: $Message" }; Write-Host "PASS: $Message" }
function Build([string[]]$Arguments) { & dotnet @Arguments; if ($LASTEXITCODE -ne 0) { throw 'Fixture build failed.' } }
function Run-Entry([string]$Executable, [string[]]$Arguments, [int]$ExpectedExit = 0) {
  $start = [Diagnostics.ProcessStartInfo]::new($Executable)
  $start.UseShellExecute = $false; $start.CreateNoWindow = $true
  $start.RedirectStandardOutput = $true; $start.RedirectStandardError = $true
  foreach ($argument in $Arguments) { $start.ArgumentList.Add($argument) }
  $process = [Diagnostics.Process]::Start($start)
  $stdout = $process.StandardOutput.ReadToEndAsync(); $stderr = $process.StandardError.ReadToEndAsync()
  if (-not $process.WaitForExit(30000)) { throw 'Entry did not complete its handoff within 30 seconds.' }
  $output = $stdout.GetAwaiter().GetResult() + $stderr.GetAwaiter().GetResult()
  if ($process.ExitCode -ne $ExpectedExit) { throw "Entry exit $($process.ExitCode), expected ${ExpectedExit}: $output" }
  Write-Host $output.Trim()
}
function Wait-Result([string]$Attempt, [datetime]$After) {
  $path = Join-Path $Attempt 'updater\result.json'
  $deadline = [DateTime]::UtcNow.AddSeconds(45)
  while ([DateTime]::UtcNow -lt $deadline) {
    if ((Test-Path -LiteralPath $path) -and (Get-Item -LiteralPath $path).LastWriteTimeUtc -gt $After) {
      try { return (Get-Content -LiteralPath $path -Raw | ConvertFrom-Json) } catch { }
    }
    Start-Sleep -Milliseconds 100
  }
  throw "External worker did not produce a fresh final receipt: $Attempt"
}
function New-Case([string]$Name) {
  $root = Join-Path $FixtureRoot ($Name + '-' + [Guid]::NewGuid().ToString('N'))
  $env:NOVORA_UNINSTALL_FIXTURE_ROOT = $root
  foreach ($directory in @('install', 'data\config', 'data\postgres-data', 'desktop', 'startup', 'start-menu')) { New-Item -ItemType Directory -Path (Join-Path $root $directory) -Force | Out-Null }
  Set-Content -LiteralPath (Join-Path $root 'fixture.marker') -Value 'isolated uninstall system model'
  Copy-Item -LiteralPath (Join-Path $repo 'Novora.Uninstaller\Fixtures\SystemOperations.ps1') -Destination (Join-Path $root 'system-fixture.ps1')
  $install = Join-Path $root 'install'
  Copy-Item -LiteralPath $updaterBuild -Destination (Join-Path $install 'updater') -Recurse
  Copy-Item -Path (Join-Path $shimBuild '*') -Destination $install -Recurse
  foreach ($name in @('uninstall.ps1', 'operation-progress.ps1')) { Copy-Item -LiteralPath (Join-Path $repo $name) -Destination $install }
  # This is the real Recovery apphost; the smoke never executes recovery or installs a scheduled task.
  $recovery = Get-ChildItem -LiteralPath (Join-Path $repo 'Novora.Recovery\bin\Release') -Filter NovoraRecovery.exe -Recurse | Select-Object -First 1
  if (-not $recovery) { throw 'Build the Recovery project first; no installer/publish is needed.' }
  Copy-Item -LiteralPath $recovery.FullName -Destination $install
  Set-Content -LiteralPath (Join-Path $install 'program.bin') -Value 'managed program payload'
  Set-Content -LiteralPath (Join-Path $root 'data\config\business-config.txt') -Value 'isolated business config, no credentials'
  Set-Content -LiteralPath (Join-Path $root 'data\postgres-data\PG_VERSION') -Value 'fixture only; never a running database'
  foreach ($shortcut in @('desktop\Novora.lnk', 'startup\Novora 托盘.lnk', 'start-menu\Novora.lnk', 'start-menu\Novora 托盘.lnk')) { Set-Content -LiteralPath (Join-Path $root $shortcut) -Value 'fixture shortcut' }
  foreach ($service in @('Novora', 'NovoraPostgreSQL')) { Set-Content -LiteralPath (Join-Path $root ('service-' + $service)) -Value 'Running' }
  foreach ($entry in @('firewall', 'backup-task')) { Set-Content -LiteralPath (Join-Path $root $entry) -Value 'registered' }
  @{ format = 1; targetProduct = 'PikaNova/Novora'; version = '2.8.6'; buildId = 'aabbccddeeff'; files = @() } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $install 'payload-hashes.json') -Encoding utf8
  $inventory = @(Get-ChildItem -LiteralPath $install -File -Recurse | ForEach-Object { [IO.Path]::GetRelativePath($install, $_.FullName) }) + @('payload-files.json')
  $inventory | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $install 'payload-files.json') -Encoding utf8
  # Unknown files are deliberately not owned by the installer inventory.
  Set-Content -LiteralPath (Join-Path $install 'operator-note.txt') -Value 'unmanaged: keep'
  return $root
}
function Start-Uninstall([string]$Root, [switch]$Purge, [switch]$Legacy) {
  $arguments = @('--offline-uninstall', '--install-root', (Join-Path $Root 'install'), '--data-root', (Join-Path $Root 'data'), '--desktop-path', (Join-Path $Root 'desktop'), '--startup-path', (Join-Path $Root 'startup'))
  if ($Purge) { $arguments += @('--purge-data', 'true') }
  $executable = if ($Legacy) { Join-Path $Root 'install\updater\NovoraUpdater.exe' } else { Join-Path $Root 'install\NovoraUninstall.exe' }
  Run-Entry $executable $arguments $(if ($Legacy) { 10 } else { 0 })
  return (Get-ChildItem -LiteralPath (Join-Path $Root 'attempts') -Directory -Filter 'attempt-*' | Sort-Object CreationTimeUtc -Descending | Select-Object -First 1).FullName
}
$savedFixture = $env:NOVORA_UNINSTALL_FIXTURE_ROOT
try {
  if (-not $SkipBuild) {
    $manifest = Join-Path $FixtureRoot 'asInvoker.manifest'
    '<assembly manifestVersion="1.0" xmlns="urn:schemas-microsoft-com:asm.v1"><trustInfo xmlns="urn:schemas-microsoft-com:asm.v3"><security><requestedPrivileges><requestedExecutionLevel level="asInvoker" uiAccess="false" /></requestedPrivileges></security></trustInfo></assembly>' | Set-Content -LiteralPath $manifest
    foreach ($build in @(@('Novora.Updater\Novora.Updater.csproj', $updaterBuild), @('Novora.Uninstaller\Novora.Uninstaller.csproj', $shimBuild))) {
      Build @('build', (Join-Path $repo $build[0]), '-c', 'UninstallFixture', '-p:DefineConstants=NOVORA_UNINSTALL_FIXTURE', "-p:ApplicationManifest=$manifest", '-o', $build[1], '--nologo', '-v', 'minimal')
    }
    $coreProject = Join-Path $FixtureRoot 'FixtureCore.csproj'
    @"
<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><AssemblyName>Novora.MaintenanceCore</AssemblyName><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable><EnableDefaultCompileItems>false</EnableDefaultCompileItems></PropertyGroup><ItemGroup><Compile Include="$repo\Novora.MaintenanceCore\*.cs" Exclude="$repo\Novora.MaintenanceCore\MaintenanceRecoveryTask.cs" /><Compile Include="$repo\Novora.Uninstaller\Fixtures\MaintenanceRecoveryTask.cs.fixture" /></ItemGroup></Project>
"@ | Set-Content -LiteralPath $coreProject
    Build @('build', $coreProject, '-c', 'Release', '-o', $coreBuild, '--nologo', '-v', 'minimal')
    # Only the OS task adapter is replaced; coordinator, lock, journal and flag sources are unchanged.
    foreach ($output in @($updaterBuild, $shimBuild)) { Copy-Item -LiteralPath (Join-Path $coreBuild 'Novora.MaintenanceCore.dll') -Destination $output -Force }
  }
  if ($Scenario -eq 'all') {
  $case = New-Case 'preserve'
  $time = [DateTime]::UtcNow
  $attempt = Start-Uninstall $case
  $result = Wait-Result $attempt $time
  Assert ($result.ok) 'real updater + real script completes preserve-data uninstall'
  Assert ((Test-Path -LiteralPath (Join-Path $case 'data\config\business-config.txt')) -and -not (Test-Path -LiteralPath (Join-Path $case 'install\program.bin')) -and (Test-Path -LiteralPath (Join-Path $case 'install\operator-note.txt'))) 'managed files removed; business data and unmanaged install files retained'
  Assert ((Test-Path -LiteralPath (Join-Path $attempt 'NovoraRecovery.exe')) -and -not (Test-Path -LiteralPath (Join-Path $attempt 'recovery.flag')) -and @(Get-ChildItem -LiteralPath $case -Filter 'task-*.json').Count -eq 0) 'external recovery copy retained; successful terminal task and flag cleaned'
  Assert (-not (Test-Path -LiteralPath (Join-Path $case 'attempts\pending-uninstall.json'))) 'successful uninstall retires its pending locator'
  $case = New-Case 'purge-retry'
  Set-Content -LiteralPath (Join-Path $case 'fail-stop') -Value 'injected system failure'
  $time = [DateTime]::UtcNow; $attempt = Start-Uninstall $case -Purge
  $result = Wait-Result $attempt $time
  $journal = Get-Content -LiteralPath (Join-Path $attempt 'maintenance-transaction.json') -Raw | ConvertFrom-Json
  $transaction = $journal.TransactionId
  Assert (-not $result.ok -and $journal.Status -eq 'RecoveryRequired' -and $null -eq $journal.RecoveryFailure -and $journal.FailedStage -eq 'stop-system-entries') 'real script failure remains forward-only retryable, never rollback-failed'
  Assert ((Test-Path -LiteralPath (Join-Path $case 'install\program.bin')) -and (Test-Path -LiteralPath (Join-Path $case 'data')) -and (Test-Path -LiteralPath (Join-Path $attempt 'NovoraUninstall.exe')) -and (Test-Path -LiteralPath (Join-Path $case 'attempts\pending-uninstall.json')) -and (Test-Path -LiteralPath (Join-Path $attempt 'recovery.flag'))) 'failure retains program/data, external retry, pending locator and recovery flag'
  # A request without the original purge choice must not silently create a second transaction.
  $arguments = @('--offline-uninstall', '--install-root', (Join-Path $case 'install'), '--data-root', (Join-Path $case 'data'), '--desktop-path', (Join-Path $case 'desktop'), '--startup-path', (Join-Path $case 'startup'))
  Run-Entry (Join-Path $case 'install\NovoraUninstall.exe') $arguments 1
  Assert (@(Get-ChildItem -LiteralPath (Join-Path $case 'attempts') -Directory -Filter 'attempt-*').Count -eq 1) 'changed purge choice is rejected without a new attempt'
  Remove-Item -LiteralPath (Join-Path $case 'fail-stop') -Force
  Set-Content -LiteralPath (Join-Path $case 'fail-arp') -Value 'injected final-stage failure'
  $time = [DateTime]::UtcNow
  Run-Entry (Join-Path $attempt 'NovoraUninstall.exe') @('--offline-uninstall', '--attempt-dir', $attempt)
  $result = Wait-Result $attempt $time
  $journal = Get-Content -LiteralPath (Join-Path $attempt 'maintenance-transaction.json') -Raw | ConvertFrom-Json
  Assert (-not $result.ok -and $journal.FailedStage -eq 'remove-arp' -and $journal.TransactionId -eq $transaction -and -not (Test-Path -LiteralPath (Join-Path $case 'data')) -and (Test-Path -LiteralPath (Join-Path $attempt 'updater\NovoraUpdater.exe'))) 'full purge can fail after program/data removal and still retain the same executable transaction'
  $eventCount = @(Get-Content -LiteralPath (Join-Path $case 'system-events.txt')).Count
  Remove-Item -LiteralPath (Join-Path $case 'fail-arp') -Force
  $time = [DateTime]::UtcNow
  Run-Entry (Join-Path $attempt 'NovoraUninstall.exe') @('--offline-uninstall', '--attempt-dir', $attempt)
  $result = Wait-Result $attempt $time
  $journal = Get-Content -LiteralPath (Join-Path $attempt 'maintenance-transaction.json') -Raw | ConvertFrom-Json
  Assert ($result.ok -and $journal.TransactionId -eq $transaction -and @(Get-Content -LiteralPath (Join-Path $case 'system-events.txt')).Count -eq $eventCount -and -not (Test-Path -LiteralPath (Join-Path $case 'arp-retry.txt'))) 'retry skips completed stages and removes ARP last with the original transaction ID'
  $case = New-Case 'locked-data'
  $handle = [IO.File]::Open((Join-Path $case 'data\postgres-data\PG_VERSION'), 'Open', 'ReadWrite', 'None')
  try {
    $time = [DateTime]::UtcNow; $attempt = Start-Uninstall $case -Purge
    $result = Wait-Result $attempt $time
    $journal = Get-Content -LiteralPath (Join-Path $attempt 'maintenance-transaction.json') -Raw | ConvertFrom-Json
    $transaction = $journal.TransactionId
    $progress = Get-Content -LiteralPath (Join-Path $attempt 'updater\progress.json') -Raw | ConvertFrom-Json
    Assert (-not $result.ok -and $journal.Status -eq 'RecoveryRequired' -and $journal.FailedStage -eq 'remove-selected-data' -and $progress.status -eq 'failed' -and $progress.message -like '*文件被占用*') 'real file lock interrupts purge and records retryable residue'
    Assert ((Test-Path -LiteralPath (Join-Path $case 'attempts\pending-uninstall.json')) -and (Test-Path -LiteralPath (Join-Path $attempt 'NovoraUninstall.exe'))) 'partial purge retains external locator and runnable retry'
    $events = @(Get-Content -LiteralPath (Join-Path $case 'system-events.txt')).Count
  } finally { $handle.Dispose() }
  $time = [DateTime]::UtcNow
  Run-Entry (Join-Path $attempt 'NovoraUninstall.exe') @('--offline-uninstall', '--attempt-dir', $attempt)
  $result = Wait-Result $attempt $time
  $journal = Get-Content -LiteralPath (Join-Path $attempt 'maintenance-transaction.json') -Raw | ConvertFrom-Json
  Assert ($result.ok -and $journal.TransactionId -eq $transaction -and -not (Test-Path -LiteralPath (Join-Path $case 'data')) -and @(Get-Content -LiteralPath (Join-Path $case 'system-events.txt')).Count -eq $events) 'released data lock resumes the original purge stage without repeating system removal'
  $case = New-Case 'task-precondition'
  Set-Content -LiteralPath (Join-Path $case 'fail-task') -Value 'injected task creation failure'
  $time = [DateTime]::UtcNow; $attempt = Start-Uninstall $case
  $result = Wait-Result $attempt $time
  Assert (-not $result.ok -and (Test-Path -LiteralPath (Join-Path $case 'install\program.bin')) -and -not (Test-Path -LiteralPath (Join-Path $case 'system-events.txt'))) 'task registration failure prevents every destructive stage'
  Remove-Item -LiteralPath (Join-Path $case 'fail-task') -Force
  $time = [DateTime]::UtcNow
  Run-Entry (Join-Path $attempt 'NovoraUninstall.exe') @('--offline-uninstall', '--attempt-dir', $attempt)
  Assert (Wait-Result $attempt $time).ok 'task precondition can be retried through the same external attempt'
  }
  $case = New-Case 'unpublished-request'
  Set-Content -LiteralPath (Join-Path $case 'fail-task') -Value 'stop before destructive stages'
  $time = [DateTime]::UtcNow; $attempt = Start-Uninstall $case
  Assert (-not (Wait-Result $attempt $time).ok) 'unpublished-request fixture stops before deletion'
  # Model the prepare crash window: immutable request exists but locator and journal were never published.
  Remove-Item -LiteralPath (Join-Path $case 'attempts\pending-uninstall.json'), (Join-Path $attempt 'maintenance-transaction.json') -Force
  Run-Entry (Join-Path $attempt 'NovoraUninstall.exe') @('--offline-uninstall', '--attempt-dir', $attempt) 1
  Set-Content -LiteralPath (Join-Path $attempt 'uninstall-request.json') -Value '{'
  $time = [DateTime]::UtcNow; $replacement = Start-Uninstall $case
  Assert ($replacement -ne $attempt -and -not (Wait-Result $replacement $time).ok) 'unpublished stale request is not resumed; installed entry prepares a fresh snapshot'
  Remove-Item -LiteralPath (Join-Path $case 'fail-task') -Force
  $time = [DateTime]::UtcNow
  Run-Entry (Join-Path $replacement 'NovoraUninstall.exe') @('--offline-uninstall', '--attempt-dir', $replacement)
  Assert (Wait-Result $replacement $time).ok 'published replacement continues while unpublished orphan remains inert'
  if ($Scenario -eq 'all') {
  $case = New-Case 'legacy-handoff'
  $time = [DateTime]::UtcNow; $attempt = Start-Uninstall $case -Legacy
  Assert (Wait-Result $attempt $time).ok 'legacy installed updater returns non-success handoff and releases itself before the same coordinator completes'
  }
  Write-Host 'UNINSTALLER SMOKE PASS (real shim/Updater/PowerShell/journal/continuation; OS service/process/firewall/task/ARP adapters are isolated fixtures, not real Windows acceptance)'
}
finally {
  $env:NOVORA_UNINSTALL_FIXTURE_ROOT = $savedFixture
  Write-Host "Retained isolated fixtures: $FixtureRoot"
}
