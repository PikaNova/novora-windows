#requires -Version 5.1
# Uses only temp roots, fake SCM/PG/HTTP, and a fake child updater. The real
# initialization and restore scripts run against those fixtures.
$ErrorActionPreference = 'Stop'
$root = Join-Path (Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Temp') ('novora-fresh-initialization-' + [Guid]::NewGuid().ToString('N'))
$scripts = Join-Path $root 'scripts'
$install = Join-Path $root 'program files'
$data = Join-Path $root 'data'
$config = Join-Path $data 'config'
$attempt = Join-Path $data 'Updates\attempt-2.8.5-1-2'
$updater = Join-Path $attempt 'updater\NovoraUpdater.exe'
$version = '2.8.5'
$build = '0123456789ab'
$manifest = 'a' * 64
$directory = "versions/$version-$build"
$hostPath = Join-Path $install ($directory + '/NovoraServiceHost.exe')
$readyPath = Join-Path $config 'windows-install-state.json'
$marker = Join-Path $config 'windows-install-recovery.json'
$socket = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
$socket.Start(); $port = $socket.LocalEndpoint.Port; $socket.Stop()
$env:NOVORA_ATTEMPT_ID = [Guid]::NewGuid().ToString('D')
$env:NOVORA_ATTEMPT_DIR = $attempt
$env:NOVORA_FULL_INSTALL_BUILD_ID = $build
$env:NOVORA_FULL_INSTALL_MANIFEST_SHA256 = $manifest
$env:NOVORA_FULL_INSTALL_SILENT = 'true'
$global:NovoraFreshFixture = @{
  root=$root; scripts=$scripts; data=$data; install=$install; port=$port; updater=$updater; attempt=$attempt
  node=(Join-Path $install 'runtime\node.exe'); hostPath=$hostPath; version=$version; command=''; locked=$false
  scm=@{}; mode='Manual'; listener=51; finalizerCalls=0; provisionCalls=0; starts=0
}
function Assert([bool]$Condition, [string]$Description) {
  if (-not $Condition) { throw "FAIL: $Description" }
  Write-Output "PASS: $Description"
}
function Read-Journal { [IO.File]::ReadAllText($readyPath) | ConvertFrom-Json }
function Write-Recovery($Source) {
  [IO.File]::WriteAllText($marker, ($Source | ConvertTo-Json))
}
try {
  New-Item -ItemType Directory -Force -Path $scripts,$config,(Split-Path $hostPath),("$attempt-bundle"),(Split-Path $updater),(Join-Path $install 'runtime\postgres\bin') | Out-Null
  foreach ($file in @($hostPath,$updater,(Join-Path $install 'runtime\postgres\bin\pg_ctl.exe'),(Join-Path $install 'runtime\postgres\bin\psql.exe'),(Join-Path $scripts 'provision-services.ps1'))) {
    [IO.File]::WriteAllText($file, 'fixture; never executed')
  }
  foreach ($name in @('operation-progress.ps1','install-recovery.ps1','restore-install-services.ps1')) {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $name) -Destination $scripts
  }
  $wizardSource = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'initialize.ps1'))
  $wizardSource = [regex]::Replace($wizardSource, '(?m)^Assert-Administrator\r?$', '# elevated token supplied by the fixture')
  [IO.File]::WriteAllText((Join-Path $scripts 'initialize.ps1'), $wizardSource, [Text.UTF8Encoding]::new($true))
  $overrides = @'
function Assert-NovoraProtectedInitializationPath([string]$Path, [switch]$Ancestor, [switch]$AdminOnly) {
  if (-not (Test-Path -LiteralPath $Path) -or ([IO.File]::GetAttributes($Path) -band [IO.FileAttributes]::ReparsePoint)) { throw "Unexpected path: $Path" }
}
function Enter-NovoraMaintenance([string]$InstallRoot, [string]$DataRoot, [switch]$AllowInstallRecovery) {
  if ($global:NovoraFreshFixture.locked) { throw 'fixture mutex already held' }
  if (-not $AllowInstallRecovery) { Assert-NovoraInstallRecoveryReady $DataRoot }
  $global:NovoraFreshFixture.locked = $true
  $mutex = [pscustomobject]@{}
  $mutex | Add-Member ScriptMethod ReleaseMutex { $global:NovoraFreshFixture.locked = $false }
  $mutex | Add-Member ScriptMethod Dispose {}
  return $mutex
}
function New-NovoraInitializationHealthLease([Guid]$LeaseId) {
  if (-not $global:NovoraFreshFixture.locked) { throw 'lease requested without maintenance' }
  $global:NovoraFreshFixture.lease = $LeaseId.ToString('D')
  $lease = [pscustomobject]@{}
  $lease | Add-Member ScriptMethod Dispose { $global:NovoraFreshFixture.lease = $null }
  return $lease
}
function Get-Service($Name, $ErrorAction) {
  if ($global:NovoraFreshFixture.scm.ContainsKey($Name)) { return [pscustomobject]@{ Status = $global:NovoraFreshFixture.scm[$Name] } }
}
function Get-CimInstance($ClassName, $Filter, $ErrorAction) {
  $f = $global:NovoraFreshFixture
  if ($ClassName -eq 'Win32_Process') { return [pscustomobject]@{ ProcessId=51; ParentProcessId=50 } }
  if ($Filter -eq "Name='Novora'" -and $f.scm.ContainsKey('Novora')) {
    return [pscustomobject]@{ StartMode=$f.mode; State=$f.scm.Novora; ProcessId=50; PathName=$f.command }
  }
  if ($Filter -eq "Name='NovoraPostgreSQL'" -and $f.scm.ContainsKey('NovoraPostgreSQL')) {
    return [pscustomobject]@{
      StartMode='Manual'; State=$f.scm.NovoraPostgreSQL
      PathName=('"{0}" runservice -D "{1}"' -f (Join-Path $f.install 'runtime\postgres\bin\pg_ctl.exe'), (Join-Path $f.data 'postgres-data'))
    }
  }
}
function Get-NetTCPConnection($LocalPort, $State, $ErrorAction) {
  [pscustomobject]@{ LocalAddress='127.0.0.1'; OwningProcess=$global:NovoraFreshFixture.listener }
}
function Invoke-RestMethod($Uri, $TimeoutSec, $MaximumRedirection) {
  if (-not $global:NovoraFreshFixture.locked) { throw 'health outside maintenance' }
  @{ ok=$true; version=$global:NovoraFreshFixture.version }
}
function Request-NovoraService($Name, $Action) {
  $f = $global:NovoraFreshFixture
  if (-not $f.locked) { throw 'SCM call outside maintenance' }
  if ($Action -eq 'start') {
    if ($Name -eq 'Novora') {
      $journal = [IO.File]::ReadAllText((Join-Path $f.data 'config\windows-install-state.json')) | ConvertFrom-Json
      if ($journal.phase -cne 'initialization-health-starting' -or $journal.healthLeaseId -cne $f.lease) { throw 'start outside leased initialization window' }
      $f.starts++
    }
    $f.scm[$Name] = 'Running'
  } else { $f.scm[$Name] = 'Stopped' }
}
function Wait-NovoraService($Name, $State, $Stage, $Item, $TimeoutSeconds, $MaxTimeoutSeconds) {
  if ($global:NovoraFreshFixture.scm[$Name] -ne $State) { throw 'unexpected fixture SCM state' }
}
function Invoke-NovoraNative($FilePath, $Arguments, $TimeoutSeconds) {
  $f = $global:NovoraFreshFixture
  if ([IO.Path]::GetFileName($FilePath) -ne 'psql.exe') { throw "Unexpected real command: $FilePath" }
  $sql = $Arguments[-1]
  $pg = Join-Path $f.data 'postgres-data'
  $actual = if ($f.wrongDb) { Join-Path $f.root 'wrong-db' } else { $pg }
  $output = switch -Regex ($sql) {
    'current_database\(' { "novora|novora|55432|$actual"; break }
    'current_setting' { "novora|55432|$actual"; break }
    'to_regclass' { '0|0'; break }
    default { '1' }
  }
  @{ ExitCode=0; Output=$output }
}
function Invoke-NovoraPowerShellScript($FilePath, $ScriptArguments, $TimeoutSeconds) {
  $f = $global:NovoraFreshFixture
  if ([IO.Path]::GetFileName($FilePath) -ne 'provision-services.ps1' -or -not $f.locked -or '-LockAlreadyHeld' -notin $ScriptArguments) {
    throw 'unexpected operation outside fixture provisioning'
  }
  $f.provisionCalls++
  $f.scm = @{Novora='Stopped'; NovoraPostgreSQL='Stopped'}
  $envPath = Join-Path $f.data 'config\.env'
  if (-not (Test-Path -LiteralPath $envPath)) {
    [IO.File]::WriteAllText($envPath, "PORT=$($f.port)" + [Environment]::NewLine + 'DATABASE_URL=postgres://novora:fixture@127.0.0.1:55432/novora')
    [IO.File]::WriteAllText((Join-Path $f.data 'config\.db-password'), 'fixture')
  }
  $f.command = '"{0}" --app-root "{1}" --node-path "{2}" --env-file "{3}"' -f $f.hostPath,$f.install,$f.node,$envPath
}
function sc.exe { $global:LASTEXITCODE = 0 }
function Get-NetFirewallRule { }
function Get-NetIPConfiguration { }
function Start-Process($FilePath,$ArgumentList,$WorkingDirectory,$WindowStyle,[switch]$PassThru) {
  $f = $global:NovoraFreshFixture
  if ($FilePath -ine $f.updater -or $WorkingDirectory -ine $f.attempt -or $env:DOTNET_BUNDLE_EXTRACT_BASE_DIR -ine "$($f.attempt)-bundle" -or
      $f.locked -or $f.lease -or $ArgumentList -notmatch '--finalize-initialized-install' -or
      $ArgumentList -notmatch '--silent"? "?true') { throw 'wrong finalizer launch contract or maintenance still held' }
  $state = [IO.File]::ReadAllText((Join-Path $f.data 'config\windows-install-state.json')) | ConvertFrom-Json
  if ($state.phase -cne 'initialization-verified' -or $state.healthStatus -cne 'verified' -or $state.initializationVerifiedPort -ne $f.port) {
    throw 'finalizer started before verification was persisted'
  }
  $f.finalizerCalls++
  $code = if ($f.finalizerFails) { 1 } else { 0 }
  if ($code -eq 0) {
    $f.locked = $true
    try {
      & (Join-Path $f.scripts 'restore-install-services.ps1') -InstallRoot $f.install -DataRoot $f.data -LockAlreadyHeld -FullInstallStage CommitApplication
    } finally { $f.locked = $false }
  }
  $process = [pscustomobject]@{ExitCode=$code}
  $process | Add-Member ScriptMethod WaitForExit {}
  $process | Add-Member ScriptMethod Dispose {}
  return $process
}
'@
  Add-Content -LiteralPath (Join-Path $scripts 'operation-progress.ps1') -Value $overrides -Encoding UTF8
  . (Join-Path $scripts 'operation-progress.ps1')
  [IO.File]::WriteAllText((Join-Path $install 'active-version.json'), (@{version=$version; directory=$directory; buildId=$build} | ConvertTo-Json))
  [IO.File]::WriteAllText((Join-Path $config 'windows-install-target.json'), (@{
    schemaVersion=1; attemptId=$env:NOVORA_ATTEMPT_ID; targetVersion=$version; targetDirectory=$directory
    targetBuildId=$build; selfTestPassed=$true
  } | ConvertTo-Json))
  $recovery = @{attemptId=$env:NOVORA_ATTEMPT_ID; keepNovoraRegistration=$true; snapshotReady=$true
    installRoot=$install; recoverySource=$scripts; targetVersion=$version; serviceWasRunning=$false; databaseWasRunning=$false; port=$port}
  Write-Recovery $recovery
  Update-NovoraInstallJournal -DataRoot $data -Phase 'files-switched' -AttemptId $env:NOVORA_ATTEMPT_ID | Out-Null
  $restore = Join-Path $scripts 'restore-install-services.ps1'
  $stageArgs = @{InstallRoot=$install; DataRoot=$data; LockAlreadyHeld=$true}
  & $restore @stageArgs -FullInstallStage AwaitInitialization
  & $restore @stageArgs -FullInstallStage AwaitInitialization
  $pending = Read-Journal
  Assert ($pending.phase -ceq 'awaiting-initialization' -and -not $pending.committedVersion -and -not $pending.metadataPending -and
    $pending.pendingSilent -eq $true -and $pending.pendingAttemptDirectory -ceq $attempt -and $pending.pendingBuildId -ceq $build -and
    $pending.pendingManifestSha256 -ceq $manifest) 'fresh deploy persists bound pending state without COMMIT/ARP'
  $rejected = $false
  try { & $restore @stageArgs -FullInstallStage CommitApplication } catch { $rejected = $true }
  Assert ($rejected -and (Read-Journal).phase -ceq 'awaiting-initialization') 'early commit cannot supersede awaiting initialization'
  $rejected = $false
  try { Enter-NovoraMaintenance $install $data | Out-Null } catch { $rejected = $true }
  Assert $rejected 'normal maintenance operation cannot bypass pending initialization'
  $rejected = $false
  try { Get-NovoraPendingInitialization ($install + '-other') $data | Out-Null } catch { $rejected = $true }
  Assert $rejected 'a different install root cannot take the attempt'

  $wizard = Join-Path $scripts 'initialize.ps1'
  $options = Join-Path $root 'options.json'
  $result = Join-Path $root 'result.json'
  [IO.File]::WriteAllText($options, (@{port=$port} | ConvertTo-Json))
  $wizardArgs = @{InstallRoot=$install; DataRoot=$data; OptionsFile=$options; ResultFile=$result}
  $fixture = $global:NovoraFreshFixture
  $fixture.wrongDb = $true
  & $wizard @wizardArgs
  Assert ($LASTEXITCODE -eq 1 -and (Read-Journal).phase -ceq 'awaiting-initialization' -and $fixture.starts -eq 0 -and $fixture.finalizerCalls -eq 0) 'wrong DB identity cannot start the app or finalize'
  $fixture.wrongDb = $false
  $fixture.listener = 99
  & $wizard @wizardArgs
  Assert ($LASTEXITCODE -eq 1 -and (Read-Journal).phase -ceq 'awaiting-initialization' -and $fixture.scm.Novora -ceq 'Stopped' -and $fixture.finalizerCalls -eq 0 -and -not $fixture.lease -and -not $fixture.locked) 'wrong listener rolls fresh health back to pending and stops the test service'
  $fixture.listener = 51
  $fixture.finalizerFails = $true
  & $wizard @wizardArgs
  Assert ($LASTEXITCODE -eq 1 -and (Read-Journal).phase -ceq 'initialization-verified' -and (Test-Path -LiteralPath $marker) -and $fixture.finalizerCalls -eq 1) 'failed finalizer keeps the verified attempt for retry'
  $fixture.finalizerFails = $false
  $fixture.scm.Novora = 'Stopped'
  & $wizard @wizardArgs
  $journal = Read-Journal
  Assert ($journal.phase -ceq 'completed' -and $journal.committedBuildId -ceq $build -and $journal.metadataPending -eq $true -and
    $fixture.finalizerCalls -eq 2 -and $fixture.scm.Novora -ceq 'Running' -and -not $fixture.locked -and -not (Test-Path -LiteralPath $marker)) 'wizard retry re-verifies and commits exactly this build without stopping fresh services'

  $env:NOVORA_ATTEMPT_ID = [Guid]::NewGuid().ToString('D')
  $recovery.attemptId = $env:NOVORA_ATTEMPT_ID
  $recovery.servicePathName = $fixture.command
  $recovery.preservePostgres = $true
  $fixture.mode = 'Disabled'
  $fixture.locked = $true
  $starts = $fixture.starts
  Write-Recovery $recovery
  Update-NovoraInstallJournal -DataRoot $data -Phase 'service-path-updated' -AttemptId $env:NOVORA_ATTEMPT_ID | Out-Null
  $rejected = $false
  try { & $restore @stageArgs -PreservePostgres -FullInstallStage StartServices } catch { $rejected = $_.Exception.Message -like '*已禁用*' }
  Assert ($rejected -and $fixture.mode -ceq 'Disabled' -and $fixture.starts -eq $starts -and -not (Read-Journal).committedVersion) 'disabled upgrade service cannot start or commit'
  Write-Output 'FRESH INITIALIZATION SMOKE PASS (fake SCM, SQL and HTTP; temp roots only)'
} finally {
  Remove-Variable NovoraFreshFixture -Scope Global -ErrorAction SilentlyContinue
  Remove-Item Env:NOVORA_ATTEMPT_ID,Env:NOVORA_ATTEMPT_DIR,Env:NOVORA_FULL_INSTALL_BUILD_ID,Env:NOVORA_FULL_INSTALL_MANIFEST_SHA256,Env:NOVORA_FULL_INSTALL_SILENT -ErrorAction SilentlyContinue
  Write-Output "Fixture files: $root"
}
