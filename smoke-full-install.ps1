#requires -Version 5.1
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$root = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) ('Temp\novora-full-install-' + [Guid]::NewGuid().ToString('N'))
$scripts = Join-Path $root 'scripts'
$install = Join-Path $root 'program'
$data = Join-Path $root 'data'
function Assert($Condition, $Description) { if (-not $Condition) { throw $Description }; Write-Output "PASS: $Description" }
$updaterSource = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'Novora.Updater\Program.cs'))
$runnerSource = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'install-runner.ps1'))
$invocationSource = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'Novora.Updater\UpdateInvocation.cs'))
$coordinatorSource = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'Novora.MaintenanceCore\MaintenanceCoordinator.cs'))
Assert ($updaterSource.Contains('CreateOfflineFullInstallPlan(invocation,') -and
  $updaterSource.Contains('new("init"') -and
  $updaterSource.Contains('new("precheck"') -and
  $updaterSource.Contains('new("confirm"') -and
  $updaterSource.Contains('new("verify-package"') -and
  $updaterSource.Contains('new("write-freeze"') -and
  $updaterSource.Contains('new("db-backup"') -and
  $updaterSource.Contains('new("snapshot-program"') -and
  $updaterSource.Contains('new("deploy-version"') -and
  $updaterSource.Contains('new("staged-self-test"') -and
  $updaterSource.Contains('new("activate-version"') -and
  $updaterSource.Contains('new MaintenanceStage("base-install"') -and
  $updaterSource.Contains('new MaintenanceStage("create-shortcuts"') -and
  $updaterSource.Contains('new MaintenanceStage("update-service-path"') -and
  $updaterSource.Contains('new MaintenanceStage("start-services"') -and
  $updaterSource.Contains('new MaintenanceStage("health-check"') -and
  $updaterSource.Contains('new MaintenanceStage("commit-application"') -and
  $updaterSource.Contains('"-PreparationStage", "FreezeWrites"') -and $updaterSource.Contains('"-DeployVersionOnly"') -and
  $updaterSource.Contains('"-StagedSelfTestOnly"') -and $updaterSource.Contains('"-ActivateVersionOnly"') -and
  $updaterSource.Contains('"-BaseInstallOnly"') -and $updaterSource.Contains('"-ShortcutsOnly"') -and
  $updaterSource.Contains('"-FullInstallStage", "CommitApplication"') -and
  $updaterSource.Contains('if (invocation.InstallKind == "existing") start.ArgumentList.Add("-PreservePostgres");') -and
  -not $updaterSource.Contains('new MaintenanceStage("deploy-full-install"')) 'full install exposes journal-visible stages while existing installs preserve PostgreSQL'
Assert ($runnerSource.Contains('$fullInstallContinuationMode = $MigrateOnly -or $DeployStagedOnly -or $DeployVersionOnly -or $StagedSelfTestOnly -or $ActivateVersionOnly -or $BaseInstallOnly -or $ShortcutsOnly -or $FinalizeFullInstallOnly') -and
  $runnerSource.Contains("(Quote '-Mode') + ',' + (Quote `$deployMode)") -and
  $runnerSource.Contains('$markDeploying = $DeployStagedOnly -or $DeployVersionOnly -or ($FullInstall -and $script:step -eq 1)') -and
  $runnerSource.Contains("if (`$markDeploying) { `$guard += 'Update-NovoraInstallJournal") -and
  $runnerSource.Contains("[string]::IsNullOrWhiteSpace(`$env:NOVORA_ATTEMPT_ID)") -and
  $runnerSource.Contains("[Guid]::TryParseExact(`$env:NOVORA_ATTEMPT_ID, 'D', [ref]`$parsedAttemptId)") -and
  $runnerSource.Contains("[string]`$recoveryState.attemptId).Equals(`$expectedAttemptId") -and
  $runnerSource.Contains("[string]`$installJournal.attemptId).Equals(`$expectedAttemptId")) 'split version stages preserve the current attempt and keep self-test or activation journal phases intact'
Assert ($invocationSource.Contains('var attemptId = Required("--attempt-id");') -and
  $updaterSource.Contains('start.Environment["NOVORA_ATTEMPT_ID"] = invocation.AttemptId!;')) 'offline full-install stages reuse the UI attempt id'
$stableRecoveryIndex = $updaterSource.IndexOf('var script = Path.Combine(invocation.DataRoot!, "install-recovery", "engine", "restore-install-services.ps1");')
$attemptRecoveryIndex = $updaterSource.IndexOf('if (!File.Exists(script)) script = Path.Combine(invocation.AttemptRoot!, "restore-install-services.ps1");')
Assert ($stableRecoveryIndex -ge 0 -and $attemptRecoveryIndex -gt $stableRecoveryIndex) 'interrupted full installs prefer the persisted recovery engine over a new attempt payload'
$recoveryGuardIndex = $coordinatorSource.IndexOf('if (plan.IsRecovery)')
$rollbackIndex = $coordinatorSource.IndexOf('var rollbackStages =')
Assert ($recoveryGuardIndex -ge 0 -and $rollbackIndex -gt $recoveryGuardIndex -and
  $coordinatorSource.Contains('RecoveryFailure = SafeMessage(failure)')) 'recovery-plan failures preserve the original recovery error without recursive compensation'
$registrationStage = $updaterSource.IndexOf('InstallRegistration.Register(invocation.InstallRoot!, invocation.Version!, invocation.DataRoot!);')
$markerDelete = $updaterSource.IndexOf('File.Delete(marker);', $registrationStage)
$clearPending = $updaterSource.IndexOf('state["metadataPending"] = false;', $registrationStage)
$markerWrite = $updaterSource.IndexOf('UpdatePackage.WriteAtomic(marker, new { version = invocation.Version, buildId = payload.BuildId')
Assert ($registrationStage -ge 0 -and $markerDelete -gt $registrationStage -and $clearPending -gt $markerDelete -and $markerWrite -gt $clearPending -and
  $updaterSource.Contains('IsApplicationCommitted: () => IsThisApplicationCommitted(invocation)')) 'post-commit ARP failures retain retry state without compensating the application'
$healthStage = $updaterSource.IndexOf('new MaintenanceStage("health-check"')
$commitStage = $updaterSource.IndexOf('new MaintenanceStage("commit-application"')
$metadataStage = $updaterSource.IndexOf('new MaintenanceStage("finalize-metadata"', $commitStage)
Assert ($updaterSource.Contains('new MaintenanceStage("launch-clients"') -and $updaterSource.Contains('new MaintenanceStage("done"')) 'client launch and terminal stages are explicit in the full-install plan'
Assert ($healthStage -ge 0 -and $commitStage -gt $healthStage -and $metadataStage -gt $commitStage) 'target-version service verification completes before ARP metadata finalization'
Assert ($updaterSource.Contains('if (InstallRegistration.MatchesCommittedBuild(pendingInstall,') -and
  ([IO.File]::ReadAllText((Join-Path $PSScriptRoot 'Novora.Updater\InstallRegistrationRecovery.cs'))).Contains('if (state is null || !InstallRegistration.MatchesCommittedBuild(state,') -and
  $updaterSource.Contains('WriteOfflineResult(receiptInvocation, "full-install", registration.Pending);')) 'only matching metadata retries bypass deployment and recheck identity under the maintenance lock'
Assert ($updaterSource.Contains('IsCommittedFullInstallCleanupPending(invocation)') -and
  $updaterSource.Contains('WriteOfflineResult(receiptInvocation, "full-install", true);') -and
  $updaterSource.Contains('if (stage == "CommitApplication" && IsCommittedFullInstallCleanupPending(invocation)) return;') -and
  $updaterSource.Contains('previous?.PlanId is "full-install-fresh" or "full-install-existing"') -and
  $updaterSource.Contains('HasTerminalFullInstallCleanupPending(invocation)')) 'committed full installs with pending cleanup do not enter ordinary rollback and are cleaned before a later plan'
New-Item -ItemType Directory -Force -Path $scripts, $install, $data | Out-Null
New-Item -ItemType Directory -Force -Path (Join-Path $install 'runtime\postgres\bin') | Out-Null
[IO.File]::WriteAllText((Join-Path $install 'runtime\postgres\bin\pg_ctl.exe'), 'fixture')
Copy-Item "$PSScriptRoot/operation-progress.ps1", "$PSScriptRoot/install-recovery.ps1", "$PSScriptRoot/prepare-install.ps1", "$PSScriptRoot/restore-install-services.ps1" $scripts
[IO.File]::WriteAllText((Join-Path $scripts 'provision-services.ps1'), 'exit 0')
[IO.File]::WriteAllText((Join-Path $scripts 'payload-files.json'), '[]')
# These overrides live only in disposable copies. No SCM or HTTP call reaches the machine.
[IO.File]::AppendAllText((Join-Path $scripts 'operation-progress.ps1'), @'

$script:NovoraProductVersion = '2.8.4'
$script:NovoraPostgresVersion = '16.10'
function Get-CimInstance {
  param($ClassName, $Filter, $ErrorAction)
  if ($ClassName -eq 'Win32_Process') { return @([pscustomobject]@{ ProcessId=24681; ParentProcessId=24680 }) }
  if ($Filter -match "Name='NovoraPostgreSQL'" -and $global:NovoraFixtureServices.ContainsKey('NovoraPostgreSQL')) {
    return [pscustomobject]@{ State=$global:NovoraFixtureServices.NovoraPostgreSQL; CheckPoint=0; WaitHint=0; ProcessId=0; ExitCode=0; PathName=('"{0}" runservice -N "NovoraPostgreSQL" -D "{1}" -w' -f (Join-Path $env:NOVORA_FIXTURE_INSTALL_ROOT 'runtime\postgres\bin\pg_ctl.exe'), (Join-Path $env:NOVORA_FIXTURE_DATA_ROOT 'postgres-data')) }
  }
  if ($Filter -match "Name='Novora'" -and $global:NovoraFixtureServices.ContainsKey('Novora')) {
    $pathName = if ($global:NovoraFixturePath) { $global:NovoraFixturePath } else { '"{0}" --app-root "{1}"' -f (Get-NovoraServiceHostPath $env:NOVORA_FIXTURE_INSTALL_ROOT), $env:NOVORA_FIXTURE_INSTALL_ROOT }
    return [pscustomobject]@{ State=$global:NovoraFixtureServices.Novora; CheckPoint=0; WaitHint=0; ProcessId=24680; ExitCode=0; StartMode=$global:NovoraFixtureServiceStartMode; PathName=$pathName }
  }
  return $null
}
function Invoke-CimMethod { param($InputObject, $MethodName, $Arguments)
  if ($MethodName -ne 'Change' -or $Arguments.Count -ne 1 -or -not $Arguments.PathName) { throw 'Unexpected fixture SCM change' }
  $global:NovoraFixturePath = $Arguments.PathName
  return @{ ReturnValue=0 }
}
function Get-Service { param($Name, $ErrorAction) if ($global:NovoraFixtureServices.ContainsKey($Name)) { return [pscustomobject]@{Status=$global:NovoraFixtureServices[$Name]} } }
function Get-Process { param($Name, $ErrorAction) return @() }
function Request-NovoraService($Name, $Action) {
  if ($Name -notin @('Novora','NovoraPostgreSQL')) { throw 'Unexpected service in fixture' }
  $global:NovoraFixtureServices[$Name] = if ($Action -eq 'start') { 'Running' } else { 'Stopped' }
}
function Invoke-NovoraNative {
  param($FilePath, $Arguments, $TimeoutSeconds)
  $global:NovoraFixtureNativeCalls += [pscustomobject]@{ FilePath = $FilePath; Arguments = @($Arguments) }
  return [pscustomobject]@{ ExitCode = 0; Output = '' }
}
function Get-NetTCPConnection { param($LocalPort, $State, $ErrorAction)
  return [pscustomobject]@{LocalAddress='127.0.0.1'; OwningProcess=$global:NovoraFixtureListener}
}
function Wait-NovoraHealth {
  param($Port, $TimeoutSeconds, $ExpectedVersion, [switch]$RequireOwnedListener)
  $global:NovoraFixtureHealthVersions += $ExpectedVersion
  if ($global:NovoraFixtureFailHealth) { throw 'Simulated failed health' }
  if ($RequireOwnedListener) { Assert-NovoraHealthListener -Port $Port }
}
function Assert-NovoraRunningFullInstallDatabase {
  param($InstallRoot, $DataRoot, [switch]$AllowLegacyPostgres)
  if ($global:NovoraFixtureServices.NovoraPostgreSQL -ne 'Running') { throw 'NovoraPostgreSQL 未运行' }
}
function Assert-NovoraProtectedInitializationPath {
  param($Path)
  if (-not (Test-Path -LiteralPath $Path)) { throw "Missing synthetic initialization path: $Path" }
}
'@, (New-Object Text.UTF8Encoding($false)))
$global:NovoraFixtureServices = @{Novora='Running'; NovoraPostgreSQL='Running'}
$global:NovoraFixtureFailHealth = $false
$global:NovoraFixtureNativeCalls = @()
$global:NovoraFixtureHealthVersions = @()
$global:NovoraFixturePath = $null
$global:NovoraFixtureListener = 24681
$global:NovoraFixtureServiceStartMode = 'Manual'
$env:NOVORA_FIXTURE_INSTALL_ROOT = $install
$env:NOVORA_FIXTURE_DATA_ROOT = $data
. "$scripts/operation-progress.ps1"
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
  New-Item -ItemType Directory -Force -Path (Join-Path $install 'versions/2.8.3') | Out-Null
  [IO.File]::WriteAllText((Join-Path $install 'versions/2.8.3/package.json'), '{"version":"2.8.3"}')
  [IO.File]::WriteAllText((Join-Path $install 'versions/2.8.3/NovoraServiceHost.exe'), 'legacy-host')
  [IO.File]::WriteAllText((Join-Path $install 'active-version.json'), '{"version":"2.8.3","directory":"versions/2.8.3-abcdef123456","buildId":"abcdef123456"}')
  Assert-NovoraFullInstall $install -TargetVersion '2.8.4'
  Assert $true 'full installer accepts a build-specific active version directory'
  [IO.File]::WriteAllText((Join-Path $install 'active-version.json'), '{"version":"2.8.3","directory":"versions/2.8.3-other","buildId":"abcdef123456"}')
  $activePointerRejected = $false
  try { Assert-NovoraFullInstall $install -TargetVersion '2.8.4' } catch { $activePointerRejected = $true }
  Assert $activePointerRejected 'full installer rejects a mismatched build-specific active version directory'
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
  New-Item -ItemType Directory -Force -Path (Join-Path $install 'runtime\postgres\bin') | Out-Null
  [IO.File]::WriteAllText((Join-Path $install 'runtime\postgres\bin\pg_ctl.exe'), 'new PostgreSQL runtime')
  [IO.File]::WriteAllText((Join-Path $install 'package.json'), '{"version":"2.8.4"}')
  [IO.File]::WriteAllText((Join-Path $install 'new.txt'), 'new program')
  [IO.File]::WriteAllText((Join-Path $install 'stranded.novora-0123456789abcdef0123456789abcdef.previous'), 'partial switch')
  [IO.File]::WriteAllText((Join-Path $install 'uninstall.ps1'), 'new uninstall script')
  Copy-Item (Join-Path $scripts 'payload-files.json') $install -Force
  [IO.File]::WriteAllText((Join-Path $install 'package.json'), '{"version":"2.8.2"}')
  New-Item -ItemType Directory -Force -Path (Join-Path $install 'versions/2.8.2-111111111111') | Out-Null
  [IO.File]::WriteAllText((Join-Path $install 'versions/2.8.2-111111111111/NovoraServiceHost.exe'), 'bad-version-host')
  [IO.File]::WriteAllText((Join-Path $install 'active-version.json'), '{"version":"2.8.2","directory":"versions/2.8.2-111111111111","buildId":"111111111111"}')
  $versionRejected = $false
  try { & "$scripts/restore-install-services.ps1" -InstallRoot $install -DataRoot $data -LockAlreadyHeld } catch { $versionRejected = $_.Exception.Message -match '版本不匹配' }
  Assert ($versionRejected -and (Test-Path $statePath)) 'commit refuses a package version different from the recorded target'
  [IO.File]::WriteAllText((Join-Path $install 'package.json'), '{"version":"2.8.4"}')
  New-Item -ItemType Directory -Force -Path (Join-Path $install 'versions/2.8.4-222222222222') | Out-Null
  [IO.File]::WriteAllText((Join-Path $install 'versions/2.8.4-222222222222/NovoraServiceHost.exe'), 'new-host')
  [IO.File]::WriteAllText((Join-Path $install 'active-version.json'), '{"version":"2.8.4","directory":"versions/2.8.4-222222222222","buildId":"222222222222"}')
  $global:NovoraFixtureFailHealth = $true
  $rejected = $false
  try { & "$scripts/restore-install-services.ps1" -InstallRoot $install -DataRoot $data -LockAlreadyHeld } catch { $rejected = $true }
  Assert $rejected 'failed new health retains recovery state'
  $global:NovoraFixtureFailHealth = $false
  & (Join-Path $data 'install-recovery\engine\restore-install-services.ps1') -InstallRoot $install -DataRoot $data -Rollback -LockAlreadyHeld
  $journal = [IO.File]::ReadAllText($journalPath) | ConvertFrom-Json
  Assert ($journal.phase -eq 'rolled-back' -and $journal.attemptId) 'rollback journal records terminal recovery phase'
  Assert ($global:NovoraFixtureHealthVersions[-1] -eq '2.8.4') 'rollback health verifies the restored API component rather than the base package version'
  Assert (([IO.File]::ReadAllText((Join-Path $install 'package.json')) | ConvertFrom-Json).version -eq '2.8.3') 'rollback restores old payload'
  Assert (Test-Path (Join-Path $install 'active-version.json')) 'rollback restores independent active version'
  Assert (Test-Path (Join-Path $install 'updater\components.json')) 'rollback restores the independent web/api component pointer'
  Assert ([IO.File]::ReadAllText((Join-Path $install 'updater\NovoraUpdater.exe')) -eq 'old updater') 'old updater restored'
  Assert ([IO.File]::ReadAllText((Join-Path $install 'updater\history.json')) -eq 'retained history') 'updater history retained'
  Assert ([IO.File]::ReadAllText((Join-Path $install 'uninstall.ps1')) -eq 'old uninstall script') 'application uninstall script is included in snapshot'
  Assert ([IO.File]::ReadAllText((Join-Path $install 'unins000.exe')) -eq 'installer-owned uninstaller') 'rollback keeps the Inno-owned uninstall entry'
  Assert (-not (Test-Path (Join-Path $install 'new.txt'))) 'rollback removes only new managed files'
  Assert (-not (Test-Path (Join-Path $install 'stranded.novora-0123456789abcdef0123456789abcdef.previous'))) 'rollback removes only recognized deployment temporary files'
  Assert ($global:NovoraFixtureServices.Novora -eq 'Running') 'rollback restores original running service'
  & "$scripts/prepare-install.ps1" -InstallRoot $install -DataRoot $data -TargetVersion '2.8.4' -LockAlreadyHeld
  New-Item -ItemType Directory -Force -Path (Join-Path $install 'runtime\postgres\bin') | Out-Null
  [IO.File]::WriteAllText((Join-Path $install 'runtime\postgres\bin\pg_ctl.exe'), 'new PostgreSQL runtime')
  [IO.File]::WriteAllText((Join-Path $install 'package.json'), '{"version":"2.8.4"}')
  New-Item -ItemType Directory -Force -Path (Join-Path $install 'versions/2.8.4-abcdef123456') | Out-Null
  [IO.File]::WriteAllText((Join-Path $install 'versions/2.8.4-abcdef123456/NovoraServiceHost.exe'), 'new-host')
  [IO.File]::WriteAllText((Join-Path $install 'versions/2.8.4-abcdef123456/package.json'), '{"version":"2.8.4"}')
  [IO.File]::WriteAllText((Join-Path $install 'active-version.json'), '{"version":"2.8.4","directory":"versions/2.8.4-abcdef123456","buildId":"abcdef123456"}')
  [IO.File]::WriteAllText((Join-Path $install 'new.txt'), 'new program')
  Copy-Item (Join-Path $scripts 'payload-files.json') $install -Force
  & "$scripts/restore-install-services.ps1" -InstallRoot $install -DataRoot $data -LockAlreadyHeld
  Assert ($global:NovoraFixtureHealthVersions[-1] -eq '2.8.4') 'successful commit health check verifies the target application version'
  Assert (([IO.File]::ReadAllText((Join-Path $install 'active-version.json')) | ConvertFrom-Json).directory -eq 'versions/2.8.4-abcdef123456') 'successful full install retains its committed version pointer'
  Assert (-not (Test-Path (Join-Path $install 'updater\components.json'))) 'full install returns web/api component pointers to the root payload'
  Assert (([IO.File]::ReadAllText((Join-Path $install 'package.json')) | ConvertFrom-Json).version -eq '2.8.4') 'successful commit retains the new application manifest'
  Assert (-not (Test-Path (Join-Path $install 'old.txt'))) 'obsolete manifest-owned file removed'
  Assert ([IO.File]::ReadAllText((Join-Path $install 'unins000.exe')) -eq 'installer-owned uninstaller') 'successful full install keeps the executable referenced by ARP'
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
  $postgresRegistration = [pscustomobject]@{PathName=('"{0}" runservice -N "NovoraPostgreSQL" -D "{1}" -w' -f (Join-Path $install 'runtime\postgres\bin\pg_ctl.exe'), (Join-Path $data 'postgres-data'))}
  function Get-CimInstance { param($ClassName, $Filter, $ErrorAction) if ($ClassName -eq 'Win32_Process') { return @([pscustomobject]@{ExecutablePath=(Join-Path $install 'runtime\postgres\bin\pg_ctl.exe')}) }; return $postgresRegistration }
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
  $preserveRoot = Join-Path $root 'preserve-postgres-program'
  $preserveSnapshot = Join-Path $root 'preserve-postgres-snapshot'
  New-Item -ItemType Directory -Force -Path (Join-Path $preserveRoot 'runtime\postgres'), (Join-Path $preserveRoot 'postgres') | Out-Null
  [IO.File]::WriteAllText((Join-Path $preserveRoot 'runtime\postgres\sentinel'), 'stable-runtime')
  [IO.File]::WriteAllText((Join-Path $preserveRoot 'postgres\sentinel'), 'legacy-runtime')
  [IO.File]::WriteAllText((Join-Path $preserveRoot 'runtime\node.exe'), 'old-node')
  Copy-NovoraProgramRootSnapshot $preserveRoot $preserveSnapshot -PreservePostgres
  Assert ((Test-Path (Join-Path $preserveSnapshot 'runtime\node.exe')) -and -not (Test-Path (Join-Path $preserveSnapshot 'runtime\postgres')) -and -not (Test-Path (Join-Path $preserveSnapshot 'postgres'))) 'PostgreSQL binaries are excluded from a preserve-mode application snapshot'
  Clear-NovoraProgramRoot $preserveRoot -PreservePostgres
  Assert (([IO.File]::ReadAllText((Join-Path $preserveRoot 'runtime\postgres\sentinel')) -eq 'stable-runtime') -and ([IO.File]::ReadAllText((Join-Path $preserveRoot 'postgres\sentinel')) -eq 'legacy-runtime') -and -not (Test-Path (Join-Path $preserveRoot 'runtime\node.exe'))) 'preserve-mode cleanup keeps both current and legacy PostgreSQL runtimes'
  Restore-NovoraProgramRootSnapshot $preserveSnapshot $preserveRoot -PreservePostgres
  Assert (([IO.File]::ReadAllText((Join-Path $preserveRoot 'runtime\postgres\sentinel')) -eq 'stable-runtime') -and (Test-Path (Join-Path $preserveRoot 'runtime\node.exe'))) 'preserve-mode rollback restores application runtime without touching PostgreSQL'
  $flatInstall = Join-Path $root 'flat-program'
  $flatData = Join-Path $root 'flat-data'
  New-Item -ItemType Directory -Force -Path (Join-Path $flatInstall 'server-build'), (Join-Path $flatInstall 'runtime\postgres\bin'), $flatData | Out-Null
  [IO.File]::WriteAllText((Join-Path $flatInstall 'package.json'), '{"version":"2.8.3"}')
  [IO.File]::WriteAllText((Join-Path $flatInstall 'server-build\serve.js'), 'legacy-server')
  [IO.File]::WriteAllText((Join-Path $flatInstall 'NovoraServiceHost.exe'), 'legacy-host')
  [IO.File]::WriteAllText((Join-Path $flatInstall 'runtime\postgres\bin\pg_ctl.exe'), 'stable-postgres')
  [IO.File]::WriteAllText((Join-Path $flatInstall 'payload-files.json'), (@('package.json','server-build/serve.js','NovoraServiceHost.exe','runtime/postgres/bin/pg_ctl.exe','payload-files.json') | ConvertTo-Json))
  $env:NOVORA_FIXTURE_INSTALL_ROOT = $flatInstall
  $env:NOVORA_FIXTURE_DATA_ROOT = $flatData
  $global:NovoraFixtureServices = @{Novora='Running'; NovoraPostgreSQL='Running'}
  $global:NovoraFixtureNativeCalls = @()
  & "$scripts/prepare-install.ps1" -InstallRoot $flatInstall -DataRoot $flatData -TargetVersion '2.8.4' -PreservePostgres -LockAlreadyHeld
  $flatActive = [IO.File]::ReadAllText((Join-Path $flatInstall 'active-version.json')) | ConvertFrom-Json
  Assert ($flatActive.buildId -cmatch '^[0-9a-f]{12}$' -and $flatActive.directory -ceq "versions/2.8.3-$($flatActive.buildId)" -and
    ([IO.File]::ReadAllText((Join-Path $flatInstall ($flatActive.directory.Replace('/', '\') + '\server-build\serve.js'))) -eq 'legacy-server') -and
    -not @(Get-ChildItem -LiteralPath (Join-Path $flatInstall 'versions') -Directory -Filter '*.staging-*')) 'first flat-layout migration publishes a complete immutable legacy version before writing its pointer'
  Assert ([IO.File]::ReadAllText((Join-Path $flatInstall 'runtime\postgres\bin\pg_ctl.exe')) -eq 'stable-postgres') 'first flat-layout migration preserves the stable PostgreSQL runtime'
  $postgresDeleteCalls = @($global:NovoraFixtureNativeCalls | Where-Object { $_.Arguments.Count -ge 2 -and $_.Arguments[0] -eq 'delete' -and $_.Arguments[1] -eq 'NovoraPostgreSQL' })
  Assert ($postgresDeleteCalls.Count -eq 0 -and $global:NovoraFixtureServices.NovoraPostgreSQL -eq 'Running') 'preserve-mode preparation leaves the running PostgreSQL service registered'

  $pollutedInstall = Join-Path $root 'polluted-flat-program'
  $pollutedData = Join-Path $root 'polluted-flat-data'
  New-Item -ItemType Directory -Force -Path (Join-Path $pollutedInstall 'server-build'), (Join-Path $pollutedInstall 'runtime\postgres\bin'), $pollutedData | Out-Null
  [IO.File]::WriteAllText((Join-Path $pollutedInstall 'package.json'), '{"version":"2.8.3"}')
  [IO.File]::WriteAllText((Join-Path $pollutedInstall 'server-build\serve.js'), 'legacy-server')
  [IO.File]::WriteAllText((Join-Path $pollutedInstall 'runtime\postgres\bin\pg_ctl.exe'), 'stable-postgres')
  [IO.File]::WriteAllText((Join-Path $pollutedInstall 'payload-files.json'), (@('package.json','server-build/serve.js','runtime/postgres/bin/pg_ctl.exe','payload-files.json') | ConvertTo-Json))
  $legacyHashInput = @('package.json','server-build/serve.js') | Sort-Object -CaseSensitive | ForEach-Object {
    $_ + ':' + (Get-FileHash -LiteralPath (Join-Path $pollutedInstall $_.Replace('/', '\')) -Algorithm SHA256).Hash
  }
  $legacySha = [Security.Cryptography.SHA256]::Create()
  try { $pollutedBuildId = ([BitConverter]::ToString($legacySha.ComputeHash([Text.Encoding]::UTF8.GetBytes(($legacyHashInput -join "`n"))))).Replace('-', '').Substring(0, 12).ToLowerInvariant() }
  finally { $legacySha.Dispose() }
  $pollutedLegacyRoot = Join-Path $pollutedInstall "versions\2.8.3-$pollutedBuildId"
  New-Item -ItemType Directory -Force -Path (Join-Path $pollutedLegacyRoot 'server-build') | Out-Null
  Copy-Item -LiteralPath (Join-Path $pollutedInstall 'package.json') -Destination (Join-Path $pollutedLegacyRoot 'package.json')
  Copy-Item -LiteralPath (Join-Path $pollutedInstall 'server-build\serve.js') -Destination (Join-Path $pollutedLegacyRoot 'server-build\serve.js')
  [IO.File]::WriteAllText((Join-Path $pollutedLegacyRoot 'unexpected.txt'), 'unexpected')
  $env:NOVORA_FIXTURE_INSTALL_ROOT = $pollutedInstall
  $env:NOVORA_FIXTURE_DATA_ROOT = $pollutedData
  $global:NovoraFixtureServices = @{Novora='Stopped'; NovoraPostgreSQL='Running'}
  $pollutedRejected = $false
  try { & "$scripts/prepare-install.ps1" -InstallRoot $pollutedInstall -DataRoot $pollutedData -TargetVersion '2.8.4' -PreservePostgres -LockAlreadyHeld } catch { $pollutedRejected = $true }
  Assert ($pollutedRejected -and -not (Test-Path -LiteralPath (Join-Path $pollutedInstall 'active-version.json'))) 'first flat-layout migration rejects an existing legacy version directory with extra files'
  $env:NOVORA_FIXTURE_INSTALL_ROOT = $install
  $env:NOVORA_FIXTURE_DATA_ROOT = $data
  $env:NOVORA_ATTEMPT_ID = [Guid]::NewGuid().ToString('D')
  $env:NOVORA_HEALTH_LEASE_ID = [Guid]::NewGuid().ToString('D')
  $global:NovoraFixtureServices = @{Novora='Stopped'; NovoraPostgreSQL='Running'}
  $global:NovoraFixtureNativeCalls = @()
  $oldPointer = [IO.File]::ReadAllText((Join-Path $install 'active-version.json'))
  $oldPath = '"{0}" --app-root "{1}"' -f (Get-NovoraServiceHostPath $install), $install
  $global:NovoraFixturePath = $oldPath
  # This scenario tests SCM and journal behavior; the earlier major-version fixture is not a live cluster.
  Remove-Item -LiteralPath (Join-Path $data 'postgres-data\PG_VERSION')
  [IO.File]::WriteAllText((Join-Path $data 'config\.env'), 'PORT=3000')
  & "$scripts/prepare-install.ps1" -InstallRoot $install -DataRoot $data -TargetVersion '2.8.5' -PreservePostgres -LockAlreadyHeld -KeepNovoraRegistration
  Assert (-not @($global:NovoraFixtureNativeCalls | Where-Object { $_.Arguments[0] -eq 'delete' }).Count) 'split preparation preserves both SCM registrations'
  $active = Join-Path $install 'active-version.json'
  New-Item -ItemType Directory -Force -Path (Join-Path $install 'versions\2.8.5-bbbbbbbbbbbb') | Out-Null
  [IO.File]::WriteAllText((Join-Path $install 'versions\2.8.5-bbbbbbbbbbbb\NovoraServiceHost.exe'), 'target-host')
  [IO.File]::WriteAllText($active, '{"version":"2.8.5","directory":"versions/2.8.5-bbbbbbbbbbbb","buildId":"bbbbbbbbbbbb"}')
  Update-NovoraInstallJournal -DataRoot $data -Phase 'files-switched' -AttemptId $env:NOVORA_ATTEMPT_ID | Out-Null
  $restoreArguments = @{ InstallRoot=$install; DataRoot=$data; LockAlreadyHeld=$true; PreservePostgres=$true }
  & "$scripts/restore-install-services.ps1" @restoreArguments -FullInstallStage UpdateServicePath
  & "$scripts/restore-install-services.ps1" @restoreArguments -FullInstallStage UpdateServicePath
  Assert ($global:NovoraFixturePath.Contains('2.8.5-bbbbbbbbbbbb') -and $global:NovoraFixtureServices.Novora -eq 'Stopped') 'service path stage is idempotent and does not start Novora'
  $global:NovoraFixtureServiceStartMode = 'Disabled'
  $disabledRejected = $false
  try { Assert-NovoraFullInstallServiceRegistration $install $data } catch {
    $disabledRejected = $_.Exception.Message -like '*禁用*'
    if (-not $disabledRejected) { throw }
  }
  Assert ($disabledRejected -and $global:NovoraFixtureServices.Novora -eq 'Stopped' -and
    $global:NovoraFixtureServiceStartMode -eq 'Disabled') 'disabled service is not started, reconfigured, or accepted for commit'
  $global:NovoraFixtureServiceStartMode = 'Manual'
  & "$scripts/restore-install-services.ps1" @restoreArguments -FullInstallStage StartServices
  Assert ($global:NovoraFixtureServices.Novora -eq 'Running') 'configured stopped Novora is temporarily started for verification'
  $global:NovoraFixtureListener = 70001
  $rejected = $false
  try { & "$scripts/restore-install-services.ps1" @restoreArguments -FullInstallStage HealthCheck } catch { $rejected = $_.Exception.Message -match '监听进程不属于' }
  Assert ($rejected -and (Test-Path -LiteralPath $statePath)) 'the right HTTP version from an unrelated listener is rejected and leaves rollback state'
  $global:NovoraFixtureListener = 24681
  & "$scripts/restore-install-services.ps1" @restoreArguments -Rollback -ExpectedAttemptId $env:NOVORA_ATTEMPT_ID
  Assert ($global:NovoraFixturePath -ceq $oldPath) 'split rollback restores the exact SCM path'
  Assert ([IO.File]::ReadAllText($active) -ceq $oldPointer) 'split rollback restores the exact active version pointer'
  Assert ($global:NovoraFixtureServices.Novora -eq 'Stopped' -and $global:NovoraFixtureServices.NovoraPostgreSQL -eq 'Running') "split rollback restores prior service state (Novora=$($global:NovoraFixtureServices.Novora); PG=$($global:NovoraFixtureServices.NovoraPostgreSQL))"

  $env:NOVORA_FULL_INSTALL_BUILD_ID = 'bbbbbbbbbbbb'
  $env:NOVORA_FULL_INSTALL_MANIFEST_SHA256 = 'a' * 64
  function Write-ArpFixtureTarget([string]$FixtureData) {
    $target = @{ schemaVersion=1; attemptId=$env:NOVORA_ATTEMPT_ID; targetVersion='2.8.5'; targetBuildId=$env:NOVORA_FULL_INSTALL_BUILD_ID
      targetDirectory='versions/2.8.5-bbbbbbbbbbbb'; selfTestPassed=$true }
    [IO.File]::WriteAllText((Join-Path $FixtureData 'config\windows-install-target.json'), ($target | ConvertTo-Json))
  }
  foreach ($wrongBuild in @($true, $false)) {
    $env:NOVORA_ATTEMPT_ID = [Guid]::NewGuid().ToString('D')
    & "$scripts/prepare-install.ps1" -InstallRoot $install -DataRoot $data -TargetVersion '2.8.5' -PreservePostgres -LockAlreadyHeld -KeepNovoraRegistration
    [IO.File]::WriteAllText($active, '{"version":"2.8.5","directory":"versions/2.8.5-bbbbbbbbbbbb","buildId":"bbbbbbbbbbbb"}')
    Write-ArpFixtureTarget $data
    Update-NovoraInstallJournal -DataRoot $data -Phase 'files-switched' -AttemptId $env:NOVORA_ATTEMPT_ID | Out-Null
    foreach ($stage in @('UpdateServicePath','StartServices','HealthCheck')) {
      & "$scripts/restore-install-services.ps1" @restoreArguments -FullInstallStage $stage
    }
    if ($wrongBuild) {
      [IO.File]::WriteAllText($active, '{"version":"2.8.5","directory":"versions/2.8.5-aaaaaaaaaaaa","buildId":"aaaaaaaaaaaa"}')
      $commitRejected = $false
      try { & "$scripts/restore-install-services.ps1" @restoreArguments -FullInstallStage CommitApplication }
      catch { $commitRejected = $_.Exception.Message -like '*构建不一致*' }
      $journal = [IO.File]::ReadAllText($journalPath) | ConvertFrom-Json
      Assert ($commitRejected -and $journal.phase -ne 'completed' -and -not $journal.metadataPending -and
        (Test-Path -LiteralPath $statePath)) 'pointer switch to another build of the same version cannot commit and leaves rollback materials'
      & "$scripts/restore-install-services.ps1" @restoreArguments -Rollback -ExpectedAttemptId $env:NOVORA_ATTEMPT_ID
    } else {
      & "$scripts/restore-install-services.ps1" @restoreArguments -FullInstallStage CommitApplication
    }
  }
  $journal = [IO.File]::ReadAllText($journalPath) | ConvertFrom-Json
  Assert ($journal.phase -eq 'completed' -and $journal.committedVersion -eq '2.8.5' -and $journal.healthStatus -eq 'verified' -and
      $journal.committedBuildId -eq $env:NOVORA_FULL_INSTALL_BUILD_ID -and $journal.committedManifestSha256 -eq $env:NOVORA_FULL_INSTALL_MANIFEST_SHA256 -and
      $journal.metadataPending -eq $true -and $global:NovoraFixtureServices.Novora -eq 'Stopped') 'split commit atomically records verified app and payload identities plus pending registration, and restores original stopped state'

  $freshInstall = Join-Path $root 'fresh-program'
  $freshData = Join-Path $root 'fresh-data'
  New-Item -ItemType Directory -Path $freshInstall, $freshData | Out-Null
  $env:NOVORA_FIXTURE_INSTALL_ROOT = $freshInstall
  $env:NOVORA_FIXTURE_DATA_ROOT = $freshData
  $env:NOVORA_ATTEMPT_ID = [Guid]::NewGuid().ToString('D')
  $global:NovoraFixtureServices = @{}
  $global:NovoraFixturePath = $null
  $healthCount = $global:NovoraFixtureHealthVersions.Count
  $freshPreparation = @{ InstallRoot=$freshInstall; DataRoot=$freshData; TargetVersion='2.8.5'; LockAlreadyHeld=$true; KeepNovoraRegistration=$true }
  $freshJournalPath = Join-Path $freshData 'config\windows-install-state.json'
  $preparationModes = [ordered]@{ FreezeWrites='write-frozen'; ProtectDatabase='database-protected'; SnapshotProgram='program-root-cleaned' }
  foreach ($mode in $preparationModes.Keys) {
    & "$scripts/prepare-install.ps1" @freshPreparation -Mode $mode
    & "$scripts/prepare-install.ps1" @freshPreparation -Mode $mode
    $step = [IO.File]::ReadAllText($freshJournalPath) | ConvertFrom-Json
    Assert ($step.phase -eq $preparationModes[$mode]) "split preparation $mode can safely be called again"
  }
  New-Item -ItemType Directory -Force -Path (Join-Path $freshInstall 'versions\2.8.5-bbbbbbbbbbbb') | Out-Null
  [IO.File]::WriteAllText((Join-Path $freshInstall 'versions\2.8.5-bbbbbbbbbbbb\NovoraServiceHost.exe'), 'target-host')
  [IO.File]::WriteAllText((Join-Path $freshInstall 'active-version.json'), '{"version":"2.8.5","directory":"versions/2.8.5-bbbbbbbbbbbb","buildId":"bbbbbbbbbbbb"}')
  Write-ArpFixtureTarget $freshData
  $env:NOVORA_ATTEMPT_DIR = Join-Path $freshData 'Updates\attempt-initialization'
  $env:NOVORA_FULL_INSTALL_SILENT = 'false'
  New-Item -ItemType Directory -Force -Path (Join-Path $env:NOVORA_ATTEMPT_DIR 'updater'), ($env:NOVORA_ATTEMPT_DIR + '-bundle') | Out-Null
  [IO.File]::WriteAllText((Join-Path $env:NOVORA_ATTEMPT_DIR 'updater\NovoraUpdater.exe'), 'fixture; never executed')
  Update-NovoraInstallJournal -DataRoot $freshData -Phase 'files-switched' -AttemptId $env:NOVORA_ATTEMPT_ID | Out-Null
  $freshRestore = @{ InstallRoot=$freshInstall; DataRoot=$freshData; LockAlreadyHeld=$true }
  & "$scripts/restore-install-services.ps1" @freshRestore -FullInstallStage AwaitInitialization
  $journal = [IO.File]::ReadAllText((Join-Path $freshData 'config\windows-install-state.json')) | ConvertFrom-Json
  $earlyCommitRejected = $false
  try { & "$scripts/restore-install-services.ps1" @freshRestore -FullInstallStage CommitApplication } catch { $earlyCommitRejected = $true }
  Assert ($journal.phase -eq 'awaiting-initialization' -and $journal.healthStatus -eq 'pending' -and
    -not $journal.metadataPending -and $earlyCommitRejected -and
    $global:NovoraFixtureHealthVersions.Count -eq $healthCount) 'fresh deployment is not committed or registered before initialization'
  $global:NovoraFixtureServices = @{Novora='Running'; NovoraPostgreSQL='Running'}
  $global:NovoraFixturePath = Get-NovoraFullInstallServiceImagePath $freshInstall $freshData
  Update-NovoraInstallJournal -DataRoot $freshData -Phase 'initialization-verified' -AttemptId $env:NOVORA_ATTEMPT_ID -HealthStatus verified -InitializationVerifiedPort 3000 | Out-Null
  & "$scripts/restore-install-services.ps1" @freshRestore -FullInstallStage CommitApplication
  $journal = [IO.File]::ReadAllText($freshJournalPath) | ConvertFrom-Json
  Assert ($journal.phase -eq 'completed' -and $journal.healthStatus -eq 'verified' -and $journal.metadataPending -and
    $global:NovoraFixtureServices.Novora -eq 'Running') 'fresh initialization allows verified commit without stopping newly initialized services'
  Write-Output 'FULL INSTALL SMOKE PASS (SCM and health mocked; disposable program/data directories)'
} finally {
  Remove-Item Env:NOVORA_HEALTH_LEASE_ID, Env:NOVORA_ATTEMPT_ID, Env:NOVORA_ATTEMPT_DIR, Env:NOVORA_FULL_INSTALL_SILENT, Env:NOVORA_FULL_INSTALL_BUILD_ID, Env:NOVORA_FULL_INSTALL_MANIFEST_SHA256 -ErrorAction SilentlyContinue
  Remove-Variable NovoraFixtureServices,NovoraFixtureFailHealth,NovoraFixtureNativeCalls,NovoraFixtureHealthVersions,NovoraFixturePath,NovoraFixtureListener,NovoraFixtureServiceStartMode -Scope Global -ErrorAction SilentlyContinue
  Write-Output "Retained fixtures: $root"
}
