#requires -Version 5.1
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$root = Join-Path $env:TEMP ('novora-full-install-' + [Guid]::NewGuid().ToString('N'))
$scripts = Join-Path $root 'scripts'
$install = Join-Path $root 'program'
$data = Join-Path $root 'data'
function Assert($Condition, $Description) { if (-not $Condition) { throw $Description }; Write-Output "PASS: $Description" }
New-Item -ItemType Directory -Force -Path $scripts, $install, $data | Out-Null
Copy-Item "$PSScriptRoot/operation-progress.ps1", "$PSScriptRoot/install-recovery.ps1", "$PSScriptRoot/prepare-install.ps1", "$PSScriptRoot/restore-install-services.ps1" $scripts
[IO.File]::WriteAllText((Join-Path $scripts 'provision-services.ps1'), 'exit 0')
[IO.File]::WriteAllText((Join-Path $scripts 'payload-files.json'), '[]')
# These overrides live only in disposable copies. No SCM or HTTP call reaches the machine.
[IO.File]::AppendAllText((Join-Path $scripts 'operation-progress.ps1'), @'

$script:NovoraProductVersion = '2.8.4'
$script:NovoraPostgresVersion = '16.10'
function Get-CimInstance {
  param($ClassName, $Filter, $ErrorAction)
  if ($ClassName -eq 'Win32_Process') { return @() }
  if ($Filter -match "Name='NovoraPostgreSQL'") {
    return [pscustomobject]@{ State=$global:NovoraFixtureServices.NovoraPostgreSQL; CheckPoint=0; WaitHint=0; ProcessId=0; ExitCode=0; PathName=('"{0}" runservice -N "NovoraPostgreSQL" -D "{1}" -w' -f (Join-Path $env:NOVORA_FIXTURE_INSTALL_ROOT 'postgres\bin\pg_ctl.exe'), (Join-Path $env:NOVORA_FIXTURE_DATA_ROOT 'postgres-data')) }
  }
  if ($Filter -match "Name='Novora'") { return [pscustomobject]@{ State=$global:NovoraFixtureServices.Novora; CheckPoint=0; WaitHint=0; ProcessId=0; ExitCode=0; PathName=('"{0}"' -f (Join-Path $env:NOVORA_FIXTURE_INSTALL_ROOT 'NovoraServiceHost.exe')) } }
  return $null
}
function Get-Service { param($Name, $ErrorAction) return [pscustomobject]@{Status=$global:NovoraFixtureServices[$Name]} }
function Get-Process { param($Name, $ErrorAction) return @() }
function Request-NovoraService($Name, $Action) {
  if ($Name -notin @('Novora','NovoraPostgreSQL')) { throw 'Unexpected service in fixture' }
  $global:NovoraFixtureServices[$Name] = if ($Action -eq 'start') { 'Running' } else { 'Stopped' }
}
function Invoke-NovoraNative { param($FilePath, $Arguments, $TimeoutSeconds) return [pscustomobject]@{ ExitCode = 0; Output = '' } }
function Wait-NovoraHealth { param($Port, $TimeoutSeconds) if ($global:NovoraFixtureFailHealth) { throw 'Simulated failed health' } }
'@, (New-Object Text.UTF8Encoding($false)))
$global:NovoraFixtureServices = @{Novora='Running'; NovoraPostgreSQL='Running'}
$global:NovoraFixtureFailHealth = $false
$env:NOVORA_FIXTURE_INSTALL_ROOT = $install
$env:NOVORA_FIXTURE_DATA_ROOT = $data
try {
  [IO.File]::WriteAllText((Join-Path $install 'package.json'), '{"version":"2.8.4"}')
  New-Item -ItemType Directory -Force -Path (Join-Path $install 'updater') | Out-Null
  $componentPointer = Join-Path $install 'updater\components.json'
  [IO.File]::WriteAllText($componentPointer, '{"web":{"version":"2.8.5","directory":"versions/web/2.8.5"},"api":{"version":"2.8.4","directory":"versions/api/2.8.4"}}')
  $componentDowngradeRejected = $false
  try { Assert-NovoraFullInstall $install -TargetVersion '2.8.4' } catch { $componentDowngradeRejected = $true }
  Assert $componentDowngradeRejected 'full installer refuses a component-version downgrade'
  $componentPathRejected = $false
  [IO.File]::WriteAllText($componentPointer, '{"web":{"version":"2.8.4","directory":"../web"},"api":{"version":"2.8.4","directory":"versions/api/2.8.4"}}')
  try { Assert-NovoraFullInstall $install -TargetVersion '2.8.4' } catch { $componentPathRejected = $true }
  Assert $componentPathRejected 'full installer refuses an invalid component directory'
  Remove-Item -LiteralPath (Join-Path $install 'package.json'), $componentPointer -Force
  [IO.File]::WriteAllText((Join-Path $install 'package.json'), '{"version":"2.8.3"}')
  [IO.File]::WriteAllText((Join-Path $install 'active-version.json'), '{"version":"2.8.3","directory":"versions/2.8.3"}')
  New-Item -ItemType Directory -Force -Path (Join-Path $install 'updater') | Out-Null
  [IO.File]::WriteAllText((Join-Path $install 'updater\NovoraUpdater.exe'), 'old updater')
  [IO.File]::WriteAllText((Join-Path $install 'updater\history.json'), 'retained history')
  [IO.File]::WriteAllText((Join-Path $install 'old.txt'), 'old program')
  [IO.File]::WriteAllText((Join-Path $install 'custom.txt'), 'user file')
  [IO.File]::WriteAllText((Join-Path $install 'uninstall.ps1'), 'old uninstall script')
  [IO.File]::WriteAllText((Join-Path $install 'unins000.exe'), 'installer-owned uninstaller')
  [IO.File]::WriteAllText((Join-Path $install 'payload-files.json'), '["package.json","old.txt","payload-files.json"]')
  [IO.File]::WriteAllText((Join-Path $install 'updater\components.json'), '{"web":{"version":"2.8.4","directory":"versions/web/2.8.4"},"api":{"version":"2.8.4","directory":"versions/api/2.8.4"}}')
  [IO.File]::WriteAllText((Join-Path $scripts 'payload-files.json'), '["package.json","new.txt","uninstall.ps1","updater/NovoraUpdater.exe","payload-files.json"]')
  New-Item -ItemType Directory -Path (Join-Path $data 'postgres-data') | Out-Null
  [IO.File]::WriteAllText((Join-Path $data 'postgres-data\sentinel'), 'retained database')
  & "$scripts/prepare-install.ps1" -InstallRoot $install -DataRoot $data -TargetVersion '2.8.4' -LockAlreadyHeld
  $journalPath = Join-Path $data 'config\windows-install-state.json'
  $journal = [IO.File]::ReadAllText($journalPath) | ConvertFrom-Json
  Assert ($journal.phase -eq 'program-root-cleaned' -and $journal.attemptId) 'install journal records protected snapshot phase and attempt'
  $statePath = Join-Path $data 'config\windows-install-recovery.json'
  $recoveryState = [IO.File]::ReadAllText($statePath) | ConvertFrom-Json
  Assert ($recoveryState.productVersion -eq '2.8.3' -and $recoveryState.targetVersion -eq '2.8.4' -and $recoveryState.programRootSnapshotReady -eq $true -and $recoveryState.programRootCleaned -eq $true) 'recovery records versions and a clean program-root transition'
  Assert ($global:NovoraFixtureServices.Novora -eq 'Stopped') 'preparation stops owned services after snapshot protection'
  $retryRejected = $false
  try { & "$scripts/prepare-install.ps1" -InstallRoot $install -DataRoot $data -LockAlreadyHeld } catch { $retryRejected = $true }
  Assert $retryRejected 'retry cannot overwrite original running state'
  Assert ((Test-Path (Join-Path $data 'install-recovery\engine\restore-install-services.ps1')) -and ((([IO.File]::ReadAllText($statePath) | ConvertFrom-Json).recoverySource) -eq [IO.Path]::GetFullPath((Join-Path $data 'install-recovery\engine')))) 'recovery scripts are persisted under ProgramData before deployment begins'
  $originalState = [IO.File]::ReadAllText($statePath)
  $otherAttempt = $originalState | ConvertFrom-Json
  $otherAttempt.recoverySource = 'C:\another-install-attempt'
  [IO.File]::WriteAllText($statePath, ($otherAttempt | ConvertTo-Json -Depth 4))
  & "$scripts/restore-install-services.ps1" -InstallRoot $install -DataRoot $data -Rollback -CurrentAttemptOnly -LockAlreadyHeld
  Assert ((Test-Path $statePath) -and $global:NovoraFixtureServices.Novora -eq 'Stopped') 'failed preflight cannot consume an earlier installation recovery record'
  [IO.File]::WriteAllText($statePath, $originalState)
  [IO.File]::WriteAllText((Join-Path $install 'package.json'), '{"version":"2.8.4"}')
  [IO.File]::WriteAllText((Join-Path $install 'new.txt'), 'new program')
  [IO.File]::WriteAllText((Join-Path $install 'stranded.novora-0123456789abcdef0123456789abcdef.previous'), 'partial switch')
  [IO.File]::WriteAllText((Join-Path $install 'uninstall.ps1'), 'new uninstall script')
  Copy-Item (Join-Path $scripts 'payload-files.json') $install -Force
  [IO.File]::WriteAllText((Join-Path $install 'package.json'), '{"version":"2.8.2"}')
  $versionRejected = $false
  try { & "$scripts/restore-install-services.ps1" -InstallRoot $install -DataRoot $data -LockAlreadyHeld } catch { $versionRejected = $_.Exception.Message -match '版本不匹配' }
  Assert ($versionRejected -and (Test-Path $statePath)) 'commit refuses a package version different from the recorded target'
  [IO.File]::WriteAllText((Join-Path $install 'package.json'), '{"version":"2.8.4"}')
  $global:NovoraFixtureFailHealth = $true
  $rejected = $false
  try { & "$scripts/restore-install-services.ps1" -InstallRoot $install -DataRoot $data -LockAlreadyHeld } catch { $rejected = $true }
  Assert $rejected 'failed new health retains recovery state'
  $global:NovoraFixtureFailHealth = $false
  & (Join-Path $data 'install-recovery\engine\restore-install-services.ps1') -InstallRoot $install -DataRoot $data -Rollback -LockAlreadyHeld
  $journal = [IO.File]::ReadAllText($journalPath) | ConvertFrom-Json
  Assert ($journal.phase -eq 'rolled-back' -and $journal.attemptId) 'rollback journal records terminal recovery phase'
  Assert (([IO.File]::ReadAllText((Join-Path $install 'package.json')) | ConvertFrom-Json).version -eq '2.8.3') 'rollback restores old payload'
  Assert (Test-Path (Join-Path $install 'active-version.json')) 'rollback restores independent active version'
  Assert (Test-Path (Join-Path $install 'updater\components.json')) 'rollback restores the independent web/api component pointer'
  Assert ([IO.File]::ReadAllText((Join-Path $install 'updater\NovoraUpdater.exe')) -eq 'old updater') 'old updater restored'
  Assert ([IO.File]::ReadAllText((Join-Path $install 'updater\history.json')) -eq 'retained history') 'updater history retained'
  Assert ([IO.File]::ReadAllText((Join-Path $install 'uninstall.ps1')) -eq 'old uninstall script') 'application uninstall script is included in snapshot'
  Assert (-not (Test-Path (Join-Path $install 'new.txt'))) 'rollback removes only new managed files'
  Assert (-not (Test-Path (Join-Path $install 'stranded.novora-0123456789abcdef0123456789abcdef.previous'))) 'rollback removes only recognized deployment temporary files'
  Assert ($global:NovoraFixtureServices.Novora -eq 'Running') 'rollback restores original running service'
  & "$scripts/prepare-install.ps1" -InstallRoot $install -DataRoot $data -TargetVersion '2.8.4' -LockAlreadyHeld
  [IO.File]::WriteAllText((Join-Path $install 'package.json'), '{"version":"2.8.4"}')
  [IO.File]::WriteAllText((Join-Path $install 'new.txt'), 'new program')
  Copy-Item (Join-Path $scripts 'payload-files.json') $install -Force
  & "$scripts/restore-install-services.ps1" -InstallRoot $install -DataRoot $data -LockAlreadyHeld
  Assert (-not (Test-Path (Join-Path $install 'active-version.json'))) 'full install switches from active update to root payload'
  Assert (-not (Test-Path (Join-Path $install 'updater\components.json'))) 'full install returns web/api component pointers to the root payload'
  Assert (([IO.File]::ReadAllText((Join-Path $install 'package.json')) | ConvertFrom-Json).version -eq '2.8.4') 'successful commit retains the new application manifest'
  Assert (-not (Test-Path (Join-Path $install 'old.txt'))) 'obsolete manifest-owned file removed'
  Assert (-not (Test-Path (Join-Path $install 'custom.txt'))) 'successful clean install removes stale files outside the new payload'
  Assert ([IO.File]::ReadAllText((Join-Path $data 'postgres-data\sentinel')) -eq 'retained database') 'database directory untouched by commit and rollback'
  Assert (-not (Test-Path (Join-Path $data 'config\windows-install-recovery.json'))) 'successful installation clears recovery marker'
  Assert (-not (Test-Path (Join-Path $data 'install-recovery\engine'))) 'successful installation clears its persisted recovery engine'
  $journal = [IO.File]::ReadAllText($journalPath) | ConvertFrom-Json
  Assert ($journal.phase -eq 'completed') 'successful installation records completed journal phase'
  . "$scripts/operation-progress.ps1"
  $script:NovoraMaintenanceLogPath = Join-Path $data 'logs\maintenance.log'
  $fixtureGetCim = (Get-Command Get-CimInstance -CommandType Function).Definition
  $global:NovoraFixtureServicePoll = 0
  function Get-CimInstance {
    param($ClassName, $Filter, $ErrorAction)
    $global:NovoraFixtureServicePoll++
    $state = if ($global:NovoraFixtureServicePoll -ge 5) { 'Running' } else { 'Start Pending' }
    return [pscustomobject]@{ State=$state; CheckPoint=$global:NovoraFixtureServicePoll; WaitHint=2000; ProcessId=0; ExitCode=0 }
  }
  $serviceWaitWatch = [Diagnostics.Stopwatch]::StartNew()
  Wait-NovoraService Novora Running service 'fixture progressing' 1 8
  Assert ($serviceWaitWatch.Elapsed.TotalSeconds -ge 1 -and [IO.File]::ReadAllText((Join-Path $data 'logs\maintenance.log')) -match 'transition progress') 'SCM checkpoint progress extends the initial timeout and records diagnostics'
  . ([scriptblock]::Create("function Get-CimInstance {$fixtureGetCim}"))
  $postgresRegistration = [pscustomobject]@{PathName=('"{0}" runservice -N "NovoraPostgreSQL" -D "{1}" -w' -f (Join-Path $install 'postgres\bin\pg_ctl.exe'), (Join-Path $data 'postgres-data'))}
  function Get-CimInstance { param($ClassName, $Filter, $ErrorAction) if ($ClassName -eq 'Win32_Process') { return @([pscustomobject]@{ExecutablePath=(Join-Path $install 'postgres\bin\pg_ctl.exe')}) }; return $postgresRegistration }
  Assert (-not (Test-NovoraPostgresQuiescent $postgresRegistration)) 'PostgreSQL stopped state is rejected while the owned pg_ctl wrapper remains'
  . ([scriptblock]::Create("function Get-CimInstance {$fixtureGetCim}"))
  Assert ((Get-NovoraPostgresMajorFromVersionOutput 'postgres (PostgreSQL) 16.10') -eq '16') 'PostgreSQL CLI version output with parenthesized product name is parsed'
  Assert ((Get-NovoraPostgresMajorFromVersionOutput 'postgres (PostgreSQL) 16.10 (Homebrew)') -eq '16') 'PostgreSQL CLI version output with build suffix is parsed'
  Assert (-not (Get-NovoraPostgresMajorFromVersionOutput 'postgres version unavailable')) 'unrecognized PostgreSQL CLI version output is rejected'
  $savedSource = Join-Path $root 'snapshot-source'
  $savedTarget = Join-Path $root 'snapshot-target'
  New-Item -ItemType Directory -Force -Path $savedSource, $savedTarget | Out-Null
  $snapshotFile = Join-Path $savedSource 'large.bin'
  $snapshotBytes = New-Object byte[] (4MB)
  (New-Object Random 7).NextBytes($snapshotBytes)
  [IO.File]::WriteAllBytes($snapshotFile, $snapshotBytes)
  $env:NOVORA_PROGRESS_FILE = Join-Path $root 'snapshot-progress.json'
  . "$scripts/install-recovery.ps1"
  Copy-NovoraPayloadFiles $savedSource $savedTarget @('large.bin')
  $snapshotProgress = [IO.File]::ReadAllText($env:NOVORA_PROGRESS_FILE) | ConvertFrom-Json
  Assert ($snapshotProgress.stage -eq 'snapshot' -and $snapshotProgress.status -eq 'succeeded' -and $snapshotProgress.bytesCurrent -eq $snapshotBytes.Length -and $snapshotProgress.filesCurrent -eq 1) 'program snapshot reports measured byte/file progress and a terminal event'
  Assert ([Linq.Enumerable]::SequenceEqual([byte[]]$snapshotBytes, [byte[]][IO.File]::ReadAllBytes((Join-Path $savedTarget 'large.bin'))) ) 'progress-reporting snapshot preserves the source file'
  [IO.File]::WriteAllText((Join-Path $data 'postgres-data\PG_VERSION'), '15')
  $rejected = $false
  try { Assert-NovoraPostgresMajor $install $data } catch { $rejected = $true }
  Assert $rejected 'cross-major PostgreSQL overwrite blocked'
  . "$scripts/install-recovery.ps1"
  $rejected = $false
  try { Resolve-NovoraPayloadFile $install '..\outside.txt' } catch { $rejected = $true }
  Assert $rejected 'manifest cannot escape installation directory'
  Write-Output 'FULL INSTALL SMOKE PASS (SCM and health mocked; disposable program/data directories)'
} finally {
  Remove-Variable NovoraFixtureServices,NovoraFixtureFailHealth -Scope Global -ErrorAction SilentlyContinue
  Write-Output "Retained fixtures: $root"
}
