#requires -Version 5.1
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$root = Join-Path $env:TEMP ('novora-install-recovery-' + [Guid]::NewGuid().ToString('N'))
$scripts = Join-Path $root 'scripts'
$install = Join-Path $root 'program'
$data = Join-Path $root 'data'
function Assert($Condition, $Description) { if (-not $Condition) { throw $Description }; Write-Output "PASS: $Description" }
$restoreSource = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'restore-install-services.ps1'))
$targetVersionCheck = $restoreSource.IndexOf('if ($state.snapshotReady -or -not $Rollback)')
$httpHealthCheck = $restoreSource.IndexOf('if ($serviceWasRunning)')
Assert ($targetVersionCheck -ge 0 -and $restoreSource.IndexOf('Assert-NovoraRecoveryVersion $expectedVersion', $targetVersionCheck) -gt $targetVersionCheck -and $httpHealthCheck -gt $targetVersionCheck) 'fresh installs and stopped-service recovery validate the target payload version; HTTP health runs only when restoring a previously running service'
New-Item -ItemType Directory -Force -Path $scripts, $install, $data, (Join-Path $data 'postgres-data') | Out-Null
Copy-Item "$PSScriptRoot/operation-progress.ps1", "$PSScriptRoot/install-recovery.ps1", "$PSScriptRoot/prepare-install.ps1", "$PSScriptRoot/restore-install-services.ps1" $scripts
[IO.File]::WriteAllText((Join-Path $scripts 'provision-services.ps1'), 'exit 0')
[IO.File]::WriteAllText((Join-Path $install 'app.txt'), 'old program')
[IO.File]::WriteAllText((Join-Path $install 'NovoraServiceHost.exe'), 'host')
[IO.File]::WriteAllText((Join-Path $data 'postgres-data\PG_VERSION'), '16')
[IO.File]::WriteAllText((Join-Path $data 'config-placeholder'), '')

$env:NOVORA_FIXTURE_INSTALL_ROOT = $install
# Overrides are confined to the copied operation-progress helper and never replace
# the machine's service, process, database, or filesystem APIs.
[IO.File]::AppendAllText((Join-Path $scripts 'operation-progress.ps1'), @'

if (-not (Get-Variable NovoraFixtureServices -Scope Global -ErrorAction SilentlyContinue)) {
  $global:NovoraFixtureServices = @{ Novora = 'Stopped'; NovoraPostgreSQL = 'Stopped' }
  $global:NovoraFixtureServicePath = '"' + (Join-Path $env:NOVORA_FIXTURE_INSTALL_ROOT 'versions\2.8.6-bbbbbbbbbbbb\NovoraServiceHost.exe') + '" --app-root "' + $env:NOVORA_FIXTURE_INSTALL_ROOT + '"'
  $global:NovoraFixtureBackupStarted = $false
  $global:NovoraFixtureProgress = @()
}
function Enter-NovoraMaintenance { return $null }
function Assert-NovoraUpdateReady { }
function Assert-NovoraFullInstall { }
function Assert-NovoraServicePath { }
function Get-NovoraServiceHostPath { param($InstallRoot, [switch]$Registered) Join-Path $InstallRoot 'NovoraServiceHost.exe' }
function Get-NovoraProductVersion { return '2.8.4' }
function Get-NovoraPayloadFiles { return @('app.txt') }
function Resolve-NovoraPayloadFile([string]$Root, [string]$Name) { return (Join-Path $Root $Name) }
function Copy-NovoraPayloadFiles([string]$Source, [string]$Destination, [string[]]$Names) {
  foreach ($name in $Names) { New-Item -ItemType Directory -Force -Path $Destination | Out-Null; Copy-Item (Join-Path $Source $name) (Join-Path $Destination $name) -Force }
}
function Get-Service { param([string]$Name, [string]$ErrorAction) return [pscustomobject]@{ Status = $global:NovoraFixtureServices[$Name] } }
function Get-Process { param([string]$Name, [string]$ErrorAction) return @() }
function Request-NovoraService { param([string]$Name, [string]$Action); if ($Action -eq 'start' -and $global:NovoraFixtureServices[$Name] -eq 'StartPending') { throw 'duplicate service start request' }; $global:NovoraFixtureServices[$Name] = if ($Action -eq 'start') { 'Running' } else { 'Stopped' } }
function Invoke-NovoraNative { param($FilePath, $Arguments, $TimeoutSeconds) return [pscustomobject]@{ ExitCode = 0; Output = '' } }
function Wait-NovoraService { param([string]$Name, [string]$State); if ($global:NovoraFixtureServices[$Name] -eq 'StartPending' -and $State -eq 'Running') { $global:NovoraFixtureServices[$Name] = 'Running' }; if ($global:NovoraFixtureServices[$Name] -ne $State) { throw "fixture service did not reach $State" } }
function Wait-NovoraHealth { param($Port, $TimeoutSeconds, $ExpectedVersion) }
function Assert-NovoraPostgresMajor { }
function Invoke-NovoraPreInstallBackup { $global:NovoraFixtureBackupStarted = $true; $global:NovoraFixtureServices.NovoraPostgreSQL = 'Running'; throw 'simulated backup process termination' }
function Write-NovoraProgress { param([string]$Stage, [string]$Item, [string]$Status = 'running'); $global:NovoraFixtureProgress += [pscustomobject]@{ Stage = $Stage; Item = $Item; Status = $Status } }
function Get-CimInstance { param($ClassName, $Filter, $ErrorAction); if ($Filter -like "*Name='Novora'*") { return [pscustomobject]@{ PathName = $global:NovoraFixtureServicePath } }; return $null }
function Invoke-CimMethod { param($InputObject, $MethodName, $Arguments); $global:NovoraFixtureServicePath = [string]$Arguments.PathName; return [pscustomobject]@{ ReturnValue = 0 } }
function Invoke-NovoraPowerShellScript { param($FilePath, $ScriptArguments, $TimeoutSeconds); $activePath = Join-Path $env:NOVORA_FIXTURE_INSTALL_ROOT 'active-version.json'; if (Test-Path -LiteralPath $activePath -PathType Leaf) { $pointer = [IO.File]::ReadAllText($activePath) | ConvertFrom-Json; $hostExe = Join-Path $env:NOVORA_FIXTURE_INSTALL_ROOT (($pointer.directory -replace '/', '\') + '\NovoraServiceHost.exe'); $global:NovoraFixtureServicePath = '"' + $hostExe + '" --app-root "' + $env:NOVORA_FIXTURE_INSTALL_ROOT + '"' } else { $global:NovoraFixtureServicePath = '"' + (Join-Path $env:NOVORA_FIXTURE_INSTALL_ROOT 'NovoraServiceHost.exe') + '" --app-root "' + $env:NOVORA_FIXTURE_INSTALL_ROOT + '"' } }
'@, (New-Object Text.UTF8Encoding($false)))

try {
  # A stopped database is temporarily started by the backup path, then the worker
  # fails. The persisted marker must drive it back to Stopped without touching files.
  $failed = $false
  try { & "$scripts/prepare-install.ps1" -InstallRoot $install -DataRoot $data -LockAlreadyHeld } catch { $failed = $true }
  Assert $failed 'backup interruption is surfaced as a failed preparation'
  $statePath = Join-Path $data 'config\windows-install-recovery.json'
  Assert ((Test-Path $statePath) -and $global:NovoraFixtureBackupStarted) 'pre-backup recovery marker survives the failed backup'
  & "$scripts/restore-install-services.ps1" -InstallRoot $install -DataRoot $data -LockAlreadyHeld -Rollback
  Assert ($global:NovoraFixtureServices.NovoraPostgreSQL -eq 'Stopped') 'backup interruption restores an originally stopped PostgreSQL service'
  Assert ($global:NovoraFixtureServices.Novora -eq 'Stopped') 'backup interruption preserves an originally stopped Novora service'
  Assert (-not (Test-Path $statePath)) 'backup interruption recovery clears the marker'

  # A service transition is rejected before the marker or backup path is entered.
  $global:NovoraFixtureServices.Novora = 'StartPending'
  $global:NovoraFixtureBackupStarted = $false
  $transitionRejected = $false
  try { & "$scripts/prepare-install.ps1" -InstallRoot $install -DataRoot $data -LockAlreadyHeld } catch { $transitionRejected = $true }
  Assert $transitionRejected 'service transition state is rejected before protection starts'
  Assert (-not $global:NovoraFixtureBackupStarted) 'service transition rejection does not enter the backup path'
  Assert (-not (Test-Path $statePath)) 'service transition rejection does not create a recovery marker'
  $lastPhase = ([IO.File]::ReadAllText((Join-Path $data 'config\windows-install-state.json')) | ConvertFrom-Json).phase
  Assert ($lastPhase -eq 'rolled-back') 'rejected preflight leaves the previous terminal journal available for a new attempt'
  $global:NovoraFixtureServices.Novora = 'Running'

  # A service can still be StartPending when recovery is retried. Waiting for
  # the existing transition avoids issuing a duplicate Start-Service request.
  $oldPointerJson = '{"version":"2.8.4","directory":"versions/2.8.4-aaaaaaaaaaaa","buildId":"aaaaaaaaaaaa"}'
  New-Item -ItemType Directory -Force -Path (Join-Path $install 'versions\2.8.4-aaaaaaaaaaaa'), (Join-Path $install 'versions\2.8.6-bbbbbbbbbbbb') | Out-Null
  [IO.File]::WriteAllText((Join-Path $install 'versions\2.8.4-aaaaaaaaaaaa\NovoraServiceHost.exe'), 'old-host')
  [IO.File]::WriteAllText((Join-Path $install 'versions\2.8.6-bbbbbbbbbbbb\NovoraServiceHost.exe'), 'new-host')
  [IO.File]::WriteAllText((Join-Path $install 'active-version.json'), '{"version":"2.8.6","directory":"versions/2.8.6-bbbbbbbbbbbb","buildId":"bbbbbbbbbbbb"}')
  $global:NovoraFixtureServicePath = '"' + (Join-Path $install 'versions\2.8.6-bbbbbbbbbbbb\NovoraServiceHost.exe') + '" --app-root "' + $install + '"'
  $global:NovoraFixtureServices.Novora = 'StartPending'
  . "$scripts/operation-progress.ps1"
  $pendingAttempt = [Guid]::NewGuid().ToString('D')
  Update-NovoraInstallJournal -DataRoot $data -Phase 'snapshot-ready' -AttemptId $pendingAttempt | Out-Null
  [IO.File]::WriteAllText($statePath, (@{ attemptId = $pendingAttempt; installRoot = [IO.Path]::GetFullPath($install); recoverySource = [IO.Path]::GetFullPath($scripts); snapshotReady = $false; oldFiles = @(); productVersion = '2.8.4'; targetVersion = '2.8.6'; serviceWasRunning = $true; databaseWasRunning = $false; port = 3000; activeVersionPointerExisted = $true; activeVersionPointerJson = $oldPointerJson; servicePathName = ('"' + (Join-Path $install 'versions\2.8.4-aaaaaaaaaaaa\NovoraServiceHost.exe') + '" --app-root "' + $install + '"') } | ConvertTo-Json -Depth 4))
  & "$scripts/restore-install-services.ps1" -InstallRoot $install -DataRoot $data -LockAlreadyHeld -Rollback
  Assert ($global:NovoraFixtureServices.Novora -eq 'Running') 'recovery waits for a pending service start instead of restarting it'
  Assert ($global:NovoraFixtureServicePath -ceq ('"' + (Join-Path $install 'versions\2.8.4-aaaaaaaaaaaa\NovoraServiceHost.exe') + '" --app-root "' + $install + '"')) 'rollback restores the exact saved SCM PathName after restoring the old active pointer'

  $global:NovoraFixtureServices.Novora = 'StartPending'
  $pendingState = @{ attemptId = $pendingAttempt; installRoot = [IO.Path]::GetFullPath($install); recoverySource = [IO.Path]::GetFullPath($scripts); snapshotReady = $false; oldFiles = @(); productVersion = '2.8.4'; targetVersion = '2.8.6'; serviceWasRunning = $false; databaseWasRunning = $false; port = 3000 }
  [IO.File]::WriteAllText($statePath, ($pendingState | ConvertTo-Json -Depth 4))
  . "$scripts/operation-progress.ps1"
  Update-NovoraInstallJournal -DataRoot $data -Phase 'snapshot-ready' -AttemptId $pendingAttempt | Out-Null
  & "$scripts/restore-install-services.ps1" -InstallRoot $install -DataRoot $data -LockAlreadyHeld -Rollback
  Assert ($global:NovoraFixtureServices.Novora -eq 'Stopped') 'recovery waits for a pending start before restoring the original stopped state'

  # Simulate a crash after the terminal journal write but before cleanup. A second
  # recovery invocation must only clean artifacts and remain safe to repeat.
  $snapshot = Join-Path $data 'install-recovery\files'
  $global:NovoraFixtureSnapshotPath = $snapshot
  New-Item -ItemType Directory -Force -Path $snapshot | Out-Null
  [IO.File]::WriteAllText((Join-Path $snapshot 'app.txt'), 'snapshot')
  $currentJournal = [IO.File]::ReadAllText((Join-Path $data 'config\windows-install-state.json')) | ConvertFrom-Json
  $terminalState = [ordered]@{ attemptId = [string]$currentJournal.attemptId; installRoot = [IO.Path]::GetFullPath($install); recoverySource = [IO.Path]::GetFullPath($scripts); snapshotReady = $true; oldFiles = @('app.txt'); productVersion = '2.8.4'; targetVersion = '2.8.6'; serviceWasRunning = $true; databaseWasRunning = $false; port = 3000 }
  New-Item -ItemType Directory -Force -Path (Join-Path $data 'config') | Out-Null
  [IO.File]::WriteAllText($statePath, ($terminalState | ConvertTo-Json -Depth 4))
  . "$scripts/operation-progress.ps1"
  Update-NovoraInstallJournal -DataRoot $data -Phase 'completed' -AttemptId $terminalState.attemptId -CommittedVersion '2.8.6' `
    -CommittedInstallRoot $install -CommittedBuildId 'abcdef123456' -CommittedManifestSha256 ('a' * 64) | Out-Null
  $global:NovoraFixtureProgress = @()
  $global:NovoraFixtureSnapshotHandle = [IO.File]::Open((Join-Path $snapshot 'app.txt'), 'Open', 'Read', 'None')
  $cleanupFailed = $false
  try { & "$scripts/restore-install-services.ps1" -InstallRoot $install -DataRoot $data -LockAlreadyHeld -Rollback } catch { $cleanupFailed = $true }
  Assert $cleanupFailed 'terminal recovery cleanup failure is surfaced as a failed recovery command'
  Assert ((Test-Path $statePath) -and (Test-Path $snapshot)) 'failed snapshot cleanup retains recovery marker and snapshot for retry'
  $failedJournal = [IO.File]::ReadAllText((Join-Path $data 'config\windows-install-state.json')) | ConvertFrom-Json
  Assert ($failedJournal.phase -eq 'completed' -and [string]$failedJournal.attemptId -eq $terminalState.attemptId -and
    $failedJournal.committedBuildId -eq 'abcdef123456' -and $failedJournal.committedManifestSha256 -eq ('a' * 64) -and
    $failedJournal.metadataPending -eq $true) 'cleanup failure preserves terminal attempt, build identity and pending registration'
  Assert (-not @($global:NovoraFixtureProgress | Where-Object Status -eq 'succeeded')) 'cleanup failure does not report a successful recovery progress state'
  $global:NovoraFixtureSnapshotHandle.Dispose()
  $global:NovoraFixtureSnapshotHandle = $null
  & "$scripts/restore-install-services.ps1" -InstallRoot $install -DataRoot $data -LockAlreadyHeld -Rollback
  Assert (-not (Test-Path $statePath) -and -not (Test-Path $snapshot)) 'terminal recovery cleanup is idempotent after an interrupted cleanup'

  $conflictingState = @{ attemptId = 'different-attempt'; installRoot = [IO.Path]::GetFullPath($install); recoverySource = [IO.Path]::GetFullPath($scripts); snapshotReady = $false; oldFiles = @(); productVersion = '2.8.4'; targetVersion = '2.8.6'; serviceWasRunning = $false; databaseWasRunning = $false; port = 3000 }
  [IO.File]::WriteAllText($statePath, ($conflictingState | ConvertTo-Json -Depth 4))
  $attemptMismatchRejected = $false
  try { & "$scripts/restore-install-services.ps1" -InstallRoot $install -DataRoot $data -LockAlreadyHeld -Rollback } catch { $attemptMismatchRejected = $true }
  $preservedJournal = [IO.File]::ReadAllText((Join-Path $data 'config\windows-install-state.json')) | ConvertFrom-Json
  Assert ($attemptMismatchRejected -and $preservedJournal.phase -eq 'completed' -and [string]$preservedJournal.attemptId -eq $terminalState.attemptId) 'attemptId mismatch is rejected without downgrading the terminal journal'

  [IO.File]::WriteAllText($statePath, '{"attemptId":"blocked-maintenance"}')
  $maintenanceBlocked = $false
  try { Assert-NovoraInstallRecoveryReady $data } catch { $maintenanceBlocked = $true }
  Assert $maintenanceBlocked 'ordinary maintenance is blocked while a full-install recovery marker remains'
  Write-Output 'INSTALL RECOVERY RESILIENCE SMOKE PASS (isolated fixtures only)'
} finally {
  if ($global:NovoraFixtureSnapshotHandle) { $global:NovoraFixtureSnapshotHandle.Dispose() }
  Remove-Variable NovoraFixtureServices,NovoraFixtureBackupStarted,NovoraFixtureProgress,NovoraFixtureSnapshotHandle,NovoraFixtureSnapshotPath -Scope Global -ErrorAction SilentlyContinue
  Write-Output "Retained isolated fixtures: $root"
}
