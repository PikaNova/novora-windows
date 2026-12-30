#requires -Version 5.1
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$root = Join-Path ([IO.Path]::GetFullPath($env:TEMP)) ('novora-repair-install-' + [Guid]::NewGuid().ToString('N'))
$scripts = Join-Path $root 'scripts'
$install = Join-Path $root 'program'
$data = Join-Path $root 'data'
$stage = Join-Path $data 'Updates\attempt-2.8.4-fixture'
$activeDirectory = 'versions\2.8.4-abcdef123456'
$activeRoot = Join-Path $install $activeDirectory
$activeHost = Join-Path $activeRoot 'NovoraServiceHost.exe'
$stableHost = Join-Path $install 'NovoraServiceHost.exe'
$markerPath = Join-Path $data 'config\windows-install-repair.json'
function Assert($Condition, $Description) { if (-not $Condition) { throw $Description }; Write-Output "PASS: $Description" }
function Write-ManifestIdentity([string]$BuildId) {
  [IO.File]::WriteAllText((Join-Path $stage 'payload-hashes.json'), ([ordered]@{ targetProduct = 'PikaNova/Novora'; version = '2.8.4'; buildId = $BuildId; files = @(@{ path = 'NovoraServiceHost.exe'; sha256 = $stagedHostHash }) } | ConvertTo-Json -Depth 4))
}
New-Item -ItemType Directory -Force -Path $scripts, $install, (Join-Path $install 'runtime\postgres\bin'), $activeRoot, (Join-Path $activeRoot 'server-build\server'), (Join-Path $activeRoot 'dist'), (Join-Path $activeRoot 'node_modules\fixture'), $data, (Join-Path $data 'config'), (Join-Path $data 'logs'), (Join-Path $data 'backups'), (Join-Path $data 'postgres-data'), (Join-Path $stage 'server-build\server'), (Join-Path $stage 'dist'), (Join-Path $stage 'node_modules\fixture'), (Join-Path $stage 'runtime\postgres\bin') | Out-Null
Copy-Item "$PSScriptRoot\operation-progress.ps1", "$PSScriptRoot\install-recovery.ps1", "$PSScriptRoot\repair-install.ps1" $scripts
[IO.File]::WriteAllText((Join-Path $install 'NovoraServiceHost.exe'), 'host')
[IO.File]::WriteAllText((Join-Path $activeRoot 'NovoraServiceHost.exe'), 'version-host')
[IO.File]::WriteAllText((Join-Path $install 'runtime\node.exe'), 'node')
[IO.File]::WriteAllText((Join-Path $install 'active-version.json'), '{"version":"2.8.4","directory":"versions/2.8.4-abcdef123456","buildId":"abcdef123456"}')
[IO.File]::WriteAllText((Join-Path $install 'repair-helper.txt'), 'old-helper')
[IO.File]::WriteAllText((Join-Path $activeRoot 'server-build\server\serve.js'), 'old-entry')
[IO.File]::WriteAllText((Join-Path $activeRoot 'dist\index.html'), 'old-dist')
[IO.File]::WriteAllText((Join-Path $activeRoot 'node_modules\fixture\index.js'), 'old-module')
[IO.File]::WriteAllText((Join-Path $activeRoot 'package.json'), '{"version":"2.8.4","state":"old"}')
[IO.File]::WriteAllText((Join-Path $activeRoot 'package-lock.json'), '{"lockfileVersion":3,"state":"old"}')
[IO.File]::WriteAllText((Join-Path $stage 'repair-helper.txt'), 'repaired-helper')
[IO.File]::WriteAllText((Join-Path $stage 'server-build\server\serve.js'), 'repaired-entry')
[IO.File]::WriteAllText((Join-Path $stage 'dist\index.html'), 'repaired-dist')
[IO.File]::WriteAllText((Join-Path $stage 'node_modules\fixture\index.js'), 'repaired-module')
[IO.File]::WriteAllText((Join-Path $stage 'package.json'), '{"version":"2.8.4","state":"repaired"}')
[IO.File]::WriteAllText((Join-Path $stage 'package-lock.json'), '{"lockfileVersion":3,"state":"repaired"}')
[IO.File]::WriteAllText((Join-Path $stage 'NovoraServiceHost.exe'), 'repaired-host')
[IO.File]::WriteAllText((Join-Path $stage 'runtime\postgres\bin\postgres.exe'), 'repair-must-not-touch')
[IO.File]::WriteAllText((Join-Path $stage 'payload-files.json'), (@('repair-helper.txt','server-build/server/serve.js','dist/index.html','node_modules/fixture/index.js','package.json','package-lock.json','NovoraServiceHost.exe','runtime/postgres/bin/postgres.exe') | ConvertTo-Json))
$stagedHostHash = (Get-FileHash -LiteralPath (Join-Path $stage 'NovoraServiceHost.exe') -Algorithm SHA256).Hash
Write-ManifestIdentity 'abcdef123456'
$sentinels = @{
  (Join-Path $data 'config\.env') = 'config-sentinel'
  (Join-Path $data 'logs\keep.log') = 'log-sentinel'
  (Join-Path $data 'backups\keep.dump') = 'backup-sentinel'
  (Join-Path $data 'postgres-data\PG_VERSION') = '16'
  (Join-Path $install 'runtime\postgres\bin\postgres.exe') = 'installed-postgres'
}
$global:RepairSmokePostgresServiceQueries = 0
$global:RepairSmokeServicePath = '"' + (Join-Path $install 'NovoraServiceHost.exe') + '" --old-options'
$global:RepairSmokeFailNextServiceChange = $false
foreach($entry in $sentinels.GetEnumerator()){ New-Item -ItemType Directory -Force -Path (Split-Path $entry.Key) | Out-Null; [IO.File]::WriteAllText($entry.Key,$entry.Value) }
[IO.File]::AppendAllText((Join-Path $scripts 'operation-progress.ps1'), @'
function Assert-NovoraUpdateReady { }
function Get-CimInstance { param($ClassName, $Filter, $ErrorAction) if ($Filter -like "*Name='NovoraPostgreSQL'*") { $global:RepairSmokePostgresServiceQueries++; return $null }; if ($Filter -like "*Name='Novora'*" -and $global:RepairSmokeServicePath) { return [pscustomobject]@{ PathName = $global:RepairSmokeServicePath; Name = 'Novora' } }; return $null }
function Invoke-CimMethod { param($InputObject, $MethodName, $Arguments); $global:RepairSmokeServicePath = [string]$Arguments.PathName; if ($global:RepairSmokeFailNextServiceChange) { $global:RepairSmokeFailNextServiceChange = $false; return [pscustomobject]@{ ReturnValue = 5 } }; return [pscustomobject]@{ ReturnValue = 0 } }
function Invoke-NovoraNative { throw 'Unexpected native service operation in repair fixture.' }
function New-Service { throw 'Unexpected service creation in repair fixture.' }
'@, (New-Object Text.UTF8Encoding($false)))
try {
  [IO.File]::WriteAllText((Join-Path $install 'active-version.json'), '{"version":"2.8.4","directory":"versions/2.8.4-other","buildId":"abcdef123456"}')
  $invalidPointerRejected = $false
  try { & "$scripts\repair-install.ps1" -InstallRoot $install -DataRoot $data -StagingRoot $stage -TargetVersion '2.8.4' -LockAlreadyHeld } catch { $invalidPointerRejected = $true }
  Assert $invalidPointerRejected 'repair rejects a mismatched build-specific active version pointer'
  [IO.File]::WriteAllText((Join-Path $install 'active-version.json'), '{"version":"2.8.4","directory":"versions/2.8.4-abcdef123456","buildId":"abcdef123456"}')
  $wrongVersionRejected = $false
  try { & "$scripts\repair-install.ps1" -InstallRoot $install -DataRoot $data -StagingRoot $stage -TargetVersion '2.8.3' -LockAlreadyHeld } catch { $wrongVersionRejected = $true }
  Assert $wrongVersionRejected 'repair refuses a package that does not exactly match the active application version'
  Write-ManifestIdentity '123456abcdef'
  $wrongBuildRejected = $false
  try { & "$scripts\repair-install.ps1" -InstallRoot $install -DataRoot $data -StagingRoot $stage -TargetVersion '2.8.4' -LockAlreadyHeld } catch { $wrongBuildRejected = $_.Exception.Message -like '*build ID*' }
  Assert ($wrongBuildRejected -and [IO.File]::ReadAllText($activeHost) -eq 'version-host' -and -not (Test-Path $markerPath)) 'same-version different build is rejected before snapshot or overwriting the active host'
  Write-ManifestIdentity 'abcdef123456'
  $global:RepairSmokeServicePath = '"' + (Join-Path $install 'different.exe') + '"'
  $foreignServiceRejected = $false
  try { & "$scripts\repair-install.ps1" -InstallRoot $install -DataRoot $data -StagingRoot $stage -TargetVersion '2.8.4' -LockAlreadyHeld } catch { $foreignServiceRejected = $true }
  Assert ($foreignServiceRejected -and [IO.File]::ReadAllText($activeHost) -eq 'version-host' -and -not (Test-Path $markerPath)) 'repair rejects a same-named service not running a managed host'
  $global:RepairSmokeServicePath = '"' + $activeHost + '" --old-options'
  Remove-Item -LiteralPath $activeHost
  & "$scripts\repair-install.ps1" -InstallRoot $install -DataRoot $data -StagingRoot $stage -TargetVersion '2.8.4' -LockAlreadyHeld
  Assert ($LASTEXITCODE -eq 0 -or $null -eq $LASTEXITCODE) 'repair exits successfully in the isolated fixture'
  Assert ([IO.File]::ReadAllText((Join-Path $activeRoot 'server-build\server\serve.js')) -eq 'repaired-entry') 'repair restores server payload inside the active version directory'
  Assert ([IO.File]::ReadAllText((Join-Path $activeRoot 'dist\index.html')) -eq 'repaired-dist') 'repair restores web payload inside the active version directory'
  Assert ([IO.File]::ReadAllText((Join-Path $activeRoot 'node_modules\fixture\index.js')) -eq 'repaired-module') 'repair restores dependencies inside the active version directory'
  Assert (([IO.File]::ReadAllText((Join-Path $activeRoot 'package.json')) | ConvertFrom-Json).state -eq 'repaired') 'repair restores package metadata inside the active version directory'
  Assert ([IO.File]::ReadAllText((Join-Path $install 'repair-helper.txt')) -eq 'repaired-helper') 'repair keeps stable managed files in the installation root'
  Assert ([IO.File]::ReadAllText($activeHost) -eq 'repaired-host' -and [IO.File]::ReadAllText($stableHost) -eq 'host') 'same-build repair restores a missing registered versioned host without overwriting the stable legacy host'
  Assert (-not (Test-Path (Join-Path $install 'server-build')) -and -not (Test-Path (Join-Path $install 'dist')) -and -not (Test-Path (Join-Path $install 'node_modules')) -and -not (Test-Path (Join-Path $install 'package.json'))) 'repair does not recreate business payload in the installation root'
  Assert ($global:RepairSmokeServicePath -match [regex]::Escape('"' + [IO.Path]::GetFullPath((Join-Path $activeRoot 'NovoraServiceHost.exe')) + '"') -and $global:RepairSmokeServicePath -match [regex]::Escape('--app-root "' + $install + '"') -and $global:RepairSmokeServicePath -notmatch '--entrypoint') 'repair commits SCM ImagePath to the active version Host and keeps --app-root at the stable installation root'
  Assert ([IO.File]::ReadAllText((Join-Path $install 'runtime\postgres\bin\postgres.exe')) -eq 'installed-postgres') 'PostgreSQL program file is not touched by repair'
  foreach($entry in $sentinels.GetEnumerator()){ Assert ([IO.File]::ReadAllText($entry.Key) -eq $entry.Value) "repair preserves sentinel $($entry.Key)" }
  Assert (-not (Test-Path (Join-Path $data 'config\windows-install-repair.json'))) 'successful repair clears its marker'
  $repairJournal = [IO.File]::ReadAllText((Join-Path $data 'config\windows-install-state.json')) | ConvertFrom-Json
  Assert ($repairJournal.phase -eq 'completed') 'successful repair records a reusable terminal install journal phase'
  Assert ($global:RepairSmokePostgresServiceQueries -eq 0) 'repair never queries or changes PostgreSQL service registration'
  $runningHost = [IO.File]::Open($activeHost, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
  try {
    [IO.File]::WriteAllText((Join-Path $activeRoot 'dist\index.html'), 'damaged-with-host-open')
    & "$scripts\repair-install.ps1" -InstallRoot $install -DataRoot $data -StagingRoot $stage -TargetVersion '2.8.4' -LockAlreadyHeld
    Assert ([IO.File]::ReadAllText((Join-Path $activeRoot 'dist\index.html')) -eq 'repaired-dist') 'an intact host open for reading does not block repair of other program files'
  } finally { $runningHost.Dispose() }

  $legacyRoot = Join-Path $install 'versions\2.8.4'
  New-Item -ItemType Directory -Force -Path (Join-Path $legacyRoot 'server-build\server'), (Join-Path $legacyRoot 'dist'), (Join-Path $legacyRoot 'node_modules\fixture') | Out-Null
  Copy-Item (Join-Path $activeRoot 'package.json'), (Join-Path $activeRoot 'package-lock.json') $legacyRoot
  [IO.File]::WriteAllText((Join-Path $legacyRoot 'server-build\server\serve.js'), 'legacy-old')
  [IO.File]::WriteAllText((Join-Path $legacyRoot 'NovoraServiceHost.exe'), 'legacy-host')
  [IO.File]::WriteAllText((Join-Path $legacyRoot 'dist\index.html'), 'legacy-old')
  [IO.File]::WriteAllText((Join-Path $legacyRoot 'node_modules\fixture\index.js'), 'legacy-old')
  [IO.File]::WriteAllText((Join-Path $install 'active-version.json'), '{"version":"2.8.4","directory":"versions/2.8.4"}')
  [IO.File]::WriteAllText((Join-Path $stage 'server-build\server\serve.js'), 'legacy-repaired')
  & "$scripts\repair-install.ps1" -InstallRoot $install -DataRoot $data -StagingRoot $stage -TargetVersion '2.8.4' -LockAlreadyHeld
  Assert ([IO.File]::ReadAllText((Join-Path $legacyRoot 'server-build\server\serve.js')) -eq 'legacy-repaired') 'repair remains compatible with a legacy active pointer without buildId'
  Assert ([IO.File]::ReadAllText($stableHost) -eq 'repaired-host' -and [IO.File]::ReadAllText((Join-Path $legacyRoot 'NovoraServiceHost.exe')) -eq 'legacy-host' -and $global:RepairSmokeServicePath.StartsWith('"' + $stableHost + '"')) 'legacy pointer keeps the managed host at the stable install root'
  Remove-Item -LiteralPath (Join-Path $install 'active-version.json')
  Copy-Item -LiteralPath (Join-Path $stage 'package.json') -Destination $install
  [IO.File]::WriteAllText($stableHost, 'damaged-flat-host')
  & "$scripts\repair-install.ps1" -InstallRoot $install -DataRoot $data -StagingRoot $stage -TargetVersion '2.8.4' -LockAlreadyHeld
  Assert ([IO.File]::ReadAllText($stableHost) -eq 'repaired-host') 'legacy flat install still repairs the host at the install root'

  [IO.File]::WriteAllText((Join-Path $install 'active-version.json'), '{"version":"2.8.4","directory":"versions/2.8.4-abcdef123456","buildId":"abcdef123456"}')
  [IO.File]::WriteAllText($activeHost, 'damaged-version-host')
  [IO.File]::WriteAllText((Join-Path $activeRoot 'server-build\server\serve.js'), 'old-again')
  [IO.File]::WriteAllText((Join-Path $stage 'server-build\server\serve.js'), 'repair-failure')
  Remove-Item -LiteralPath (Join-Path $data 'config\windows-install-state.json') -Force -ErrorAction SilentlyContinue
  $originalServicePath = '"' + (Join-Path $install 'NovoraServiceHost.exe') + '" --old-options --custom-flag'
  $global:RepairSmokeServicePath = $originalServicePath
  $global:RepairSmokeFailNextServiceChange = $true
  $failed = $false
  try { & "$scripts\repair-install.ps1" -InstallRoot $install -DataRoot $data -StagingRoot $stage -TargetVersion '2.8.4' -LockAlreadyHeld } catch { $failed = $true }
  Assert $failed 'service registration failure returns a failed repair result'
  Assert ([IO.File]::ReadAllText($activeHost) -eq 'damaged-version-host') 'failed repair restores the original versioned host bytes'
  Assert ([IO.File]::ReadAllText((Join-Path $activeRoot 'server-build\server\serve.js')) -eq 'old-again') 'failed repair restores the previous file in the original active version directory'
  Assert ($global:RepairSmokeServicePath -ceq $originalServicePath) 'failed service path change restores the exact saved SCM PathName, including custom arguments'
  Assert (Test-Path (Join-Path $data 'config\windows-install-repair.json')) 'failed repair retains a recovery marker'
  $repairJournal = [IO.File]::ReadAllText((Join-Path $data 'config\windows-install-state.json')) | ConvertFrom-Json
  Assert ($repairJournal.phase -eq 'repair-failed') 'failed repair leaves an identifiable nonterminal journal phase'
  foreach($entry in $sentinels.GetEnumerator()){ Assert ([IO.File]::ReadAllText($entry.Key) -eq $entry.Value) "failed repair preserves sentinel $($entry.Key)" }
  $global:RepairSmokeServicePath = '"' + (Join-Path $install 'different.exe') + '"'
  $foreignRollbackRejected = $false
  try { & "$scripts\repair-install.ps1" -InstallRoot $install -DataRoot $data -LockAlreadyHeld -Rollback } catch { $foreignRollbackRejected = $true }
  Assert ($foreignRollbackRejected -and (Test-Path $markerPath) -and $global:RepairSmokeServicePath -like '*different.exe*') 'rollback does not change an unrelated registration substituted after failure'
  $global:RepairSmokeServicePath = $originalServicePath
  & "$scripts\repair-install.ps1" -InstallRoot $install -DataRoot $data -LockAlreadyHeld -Rollback
  Assert (-not (Test-Path (Join-Path $data 'config\windows-install-repair.json'))) 'explicit repair rollback clears its marker after restoring files and registration'
  Assert ([IO.File]::ReadAllText((Join-Path $activeRoot 'server-build\server\serve.js')) -eq 'old-again') 'explicit repair rollback keeps the original active-version file'
  foreach($entry in $sentinels.GetEnumerator()){ Assert ([IO.File]::ReadAllText($entry.Key) -eq $entry.Value) "repair rollback preserves sentinel $($entry.Key)" }

  Remove-Item -LiteralPath $activeHost
  $global:RepairSmokeFailNextServiceChange = $true
  $failed = $false
  try { & "$scripts\repair-install.ps1" -InstallRoot $install -DataRoot $data -StagingRoot $stage -TargetVersion '2.8.4' -LockAlreadyHeld } catch { $failed = $true }
  Assert ($failed -and -not (Test-Path -LiteralPath $activeHost) -and [IO.File]::ReadAllText($stableHost) -eq 'repaired-host') 'rollback removes the versioned host if it was absent before repair'
  & "$scripts\repair-install.ps1" -InstallRoot $install -DataRoot $data -LockAlreadyHeld -Rollback
  [IO.File]::WriteAllText($activeHost, 'damaged-version-host')
  Remove-Item -LiteralPath (Join-Path $data 'config\.env')
  $missingConfigRejected = $false
  try { & "$scripts\repair-install.ps1" -InstallRoot $install -DataRoot $data -StagingRoot $stage -TargetVersion '2.8.4' -LockAlreadyHeld } catch { $missingConfigRejected = $true }
  Assert ($missingConfigRejected -and -not (Test-Path $markerPath) -and [IO.File]::ReadAllText($activeHost) -eq 'damaged-version-host') 'registered installation missing configuration is not treated as uninitialized'
  $global:RepairSmokeServicePath = $null
  $damagedInitializationRejected = $false
  try { & "$scripts\repair-install.ps1" -InstallRoot $install -DataRoot $data -StagingRoot $stage -TargetVersion '2.8.4' -LockAlreadyHeld } catch { $damagedInitializationRejected = $true }
  Assert ($damagedInitializationRejected -and -not (Test-Path $markerPath) -and [IO.File]::ReadAllText($activeHost) -eq 'damaged-version-host') 'missing service and configuration with an initialized cluster is not treated as fresh'
  Remove-Item -LiteralPath (Join-Path $data 'postgres-data\PG_VERSION')
  # Same noninteractive -File argument contract as the Updater, including in silent mode.
  $child = Join-Path $PSHOME 'powershell.exe'
  & $child -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "$scripts\repair-install.ps1" -InstallRoot $install -DataRoot $data -StagingRoot $stage -TargetVersion '2.8.4' -LockAlreadyHeld
  Assert ($LASTEXITCODE -eq 0 -and [IO.File]::ReadAllText($activeHost) -eq 'repaired-host') 'noninteractive repair succeeds and restores files before Novora initialization'
  Assert (-not (Test-Path -LiteralPath (Join-Path $data 'config\.env')) -and -not (Test-Path -LiteralPath (Join-Path $data 'config\runtime.json')) -and -not (Test-Path -LiteralPath (Join-Path $data 'config\windows-initialized.json'))) 'fresh repair does not provision configuration or register a service'
  Write-Output 'REPAIR INSTALL SMOKE PASS (isolated files and mocked service APIs only)'
} finally { Write-Output "Retained isolated fixtures: $root" }
