[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$PostgresBin)
$ErrorActionPreference = 'Stop'
$PostgresBin = (Resolve-Path -LiteralPath $PostgresBin).Path
$root = Join-Path ([IO.Path]::GetTempPath()) ('novora-migration-' + [guid]::NewGuid().ToString('N'))
$install = Join-Path $root 'program'
$data = Join-Path $root 'data'
$config = Join-Path $data 'config'
$stage = Join-Path $data 'Updates\attempt-fixture'
$sqlRoot = Join-Path $stage 'database-migrations'
$cluster = Join-Path $data 'postgres-data'
$started = $false
$version = '2.8.6'
$build = ''
$fixtureServiceStatus = 'Stopped'
$previousEnvironment = @{}
foreach ($name in 'PGPASSWORD','NOVORA_ATTEMPT_ID','NOVORA_FULL_INSTALL_BUILD_ID','NOVORA_FULL_INSTALL_MANIFEST_SHA256','NOVORA_FIXTURE_PG_BIN','NOVORA_PROGRESS_FILE') {
  $previousEnvironment[$name] = [Environment]::GetEnvironmentVariable($name)
}
function Assert($condition, $message) { if (-not $condition) { throw $message }; Write-Output "PASS: $message" }
function Reject([scriptblock]$Action, [string]$Expected, [string]$Message) {
  $errorText = ''
  try { & $Action | Out-Null } catch { $errorText = $_.Exception.Message }
  Assert ($errorText -match $Expected) "$Message (observed: $errorText)"
}
function Write-Json($Path, $Object) {
  [IO.File]::WriteAllText($Path, ($Object | ConvertTo-Json -Depth 8 -Compress))
}
function Sql($query, $db = 'novora') {
  $output = & "$PostgresBin\psql.exe" -X -w -qAt -v ON_ERROR_STOP=1 -h 127.0.0.1 -p $port -U novora -d $db -c $query
  if ($LASTEXITCODE -ne 0) { throw 'Fixture SQL failed' }
  return $output
}
function Set-MigrationManifest([string]$Mode, [System.Collections.IDictionary]$Migrations = @{}) {
  $declarations = @(foreach ($entry in $Migrations.GetEnumerator()) {
    [IO.File]::WriteAllText((Join-Path $sqlRoot ($entry.Key + '.sql')), $entry.Value)
    @{id=$entry.Key; path="database-migrations/$($entry.Key).sql"}
  })
  $files = @(foreach ($entry in $declarations) {
    @{path=$entry.path; sha256=(Get-FileHash -LiteralPath (Join-Path $stage $entry.path) -Algorithm SHA256).Hash.ToLowerInvariant()}
  })
  $path = Join-Path $stage 'payload-hashes.json'
  Write-Json $path @{format=1; targetProduct='PikaNova/Novora'; version=$version; buildId=$build; databaseMigration=@{mode=$Mode; scripts=$declarations}; files=$files}
  $env:NOVORA_FULL_INSTALL_MANIFEST_SHA256 = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
}
function Invoke-Migrate([string]$Mode = 'Apply') {
  & "$stage\migrate-install-database.ps1" -InstallRoot $install -DataRoot $data -StagingRoot $stage -TargetVersion $version -LockAlreadyHeld -Mode $Mode | ConvertFrom-Json
}
function Get-Service {
  param($Name, $ErrorAction)
  if ($Name -eq 'Novora' -and $fixtureServiceStatus) { [pscustomobject]@{Status=$fixtureServiceStatus} }
}
function Get-CimInstance { param($ClassName, $Filter, $ErrorAction) return $null }

try {
  $env:NOVORA_FIXTURE_PG_BIN = $PostgresBin
  $env:NOVORA_PROGRESS_FILE = Join-Path $root 'runner-progress.json'
  New-Item -ItemType Directory -Path $sqlRoot,$config,$install -Force | Out-Null
  Copy-Item -LiteralPath @('operation-progress.ps1','install-database-common.ps1','migrate-install-database.ps1','backup.ps1','validate-backup.ps1','install-runner.ps1','install-recovery.ps1','deploy-staged-payload.ps1' | ForEach-Object { Join-Path $PSScriptRoot $_ }) -Destination $stage
  # Only the disposable fixture overrides SCM and runtime discovery.
  [IO.File]::AppendAllText((Join-Path $stage 'operation-progress.ps1'), @'

function Get-NovoraPostgresRoot($InstallRoot) { return (Split-Path -Parent $env:NOVORA_FIXTURE_PG_BIN) }
function Get-NovoraServiceHostPath { param([string]$InstallRoot,[switch]$Registered); return (Join-Path $InstallRoot 'NovoraServiceHost.exe') }
function Get-Service { param($Name,$ErrorAction) if ($Name -eq 'Novora') { return [pscustomobject]@{Status=$(if ($fixtureServiceStatus) {$fixtureServiceStatus} else {'Stopped'})} } }
function Get-CimInstance { param($ClassName,$Filter,$ErrorAction) return $null }
'@)
  $env:NOVORA_ATTEMPT_ID = [guid]::NewGuid().ToString('D')
  New-Item -ItemType Directory -Force -Path (Join-Path $stage 'server-build\server') | Out-Null
  Write-Json (Join-Path $stage 'package.json') @{version=$version}
  [IO.File]::WriteAllText((Join-Path $stage 'server-build\server\serve.js'), 'fixture; never executed')
  Write-Json (Join-Path $stage 'payload-files.json') @('package.json','server-build/server/serve.js','payload-files.json')
  $build = (Get-FileHash -Algorithm SHA256 -InputStream ([IO.MemoryStream]::new([Text.Encoding]::UTF8.GetBytes(
    (@('package.json','server-build/server/serve.js') | ForEach-Object {
      $_ + ':' + (Get-FileHash -LiteralPath (Join-Path $stage $_) -Algorithm SHA256).Hash
    }) -join [char]10)))).Hash.Substring(0,12).ToLowerInvariant()
  $env:NOVORA_FULL_INSTALL_BUILD_ID = $build
  Write-Json "$config\windows-install-state.json" @{attemptId=$env:NOVORA_ATTEMPT_ID; phase='version-self-tested'}
  Write-Json "$config\windows-install-target.json" @{attemptId=$env:NOVORA_ATTEMPT_ID; targetVersion=$version; targetBuildId=$build; selfTestPassed=$true; targetVersionRoot=(Join-Path $install "versions\$version-$build")}
  $valid = [ordered]@{'0015_add_auto_close'='ALTER TABLE public.exam_announcements ADD COLUMN IF NOT EXISTS auto_close_seconds integer;'}
  Set-MigrationManifest none
  Assert ((Invoke-Migrate).status -eq 'no-op') 'explicit no-op succeeds without a database'
  Set-MigrationManifest incompatible $valid
  Reject { Invoke-Migrate } '兼容数据库迁移' 'incompatible mode rejected before connecting'
  Set-MigrationManifest compatible $valid
  Reject { Invoke-Migrate } '新装或未建立数据库' 'fresh install with declared SQL is refused, not silently treated as applied'

  $password = [guid]::NewGuid().ToString('N')
  [IO.File]::WriteAllText("$root\password", $password)
  & "$PostgresBin\initdb.exe" -D $cluster -U novora --pwfile "$root\password" --auth=scram-sha-256 --encoding=UTF8 --locale=C *> "$root\init.log"
  if ($LASTEXITCODE -ne 0) { throw "Isolated initdb failed: $root\init.log" }
  $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
  $listener.Start(); $port = $listener.LocalEndpoint.Port; $listener.Stop()
  if ($port -eq 5432) { throw 'Unexpected fixture port' }
  & "$PostgresBin\pg_ctl.exe" -D $cluster -o "-p $port -h 127.0.0.1" -l "$root\postgres.log" -w start
  if ($LASTEXITCODE -ne 0) { throw 'Isolated PostgreSQL did not start' }
  $started = $true
  $env:PGPASSWORD = $password
  Sql 'CREATE DATABASE novora' postgres | Out-Null
  [IO.File]::WriteAllText("$config\.env", "DATABASE_URL=postgresql://novora:$password@127.0.0.1:$port/novora")
  [IO.File]::WriteAllText("$config\.db-password", $password)
  Sql 'CREATE TABLE public.exam_announcements(id integer); INSERT INTO public.exam_announcements VALUES (1), (2); CREATE TABLE public.exam_data(id integer); INSERT INTO public.exam_data VALUES (1);' | Out-Null
  & "$stage\backup.ps1" -InstallRoot $install -DataRoot $data -LockAlreadyHeld -Protection | Out-Null
  $backup = Get-ChildItem -LiteralPath (Join-Path $data 'backups') -Filter "novora-before-install-$($env:NOVORA_ATTEMPT_ID)-*.dump" | Select-Object -First 1
  $evidence = & "$stage\validate-backup.ps1" -BackupFile $backup.FullName -InstallRoot $install -DataRoot $data -ProtectionEvidence | ConvertFrom-Json
  Assert ($evidence.keyRows.exam_announcements -eq 2 -and $evidence.keyRows.exam_data -eq 1 -and $null -eq $evidence.keyRows.app_roles -and $evidence.postgresVersion -like '16.*' -and $evidence.validation -eq 'archive-read-complete') 'protection receipt records PostgreSQL version, digest, archive-read and exact source rows'
  Write-Json "$config\windows-install-recovery.json" @{attemptId=$env:NOVORA_ATTEMPT_ID; targetVersion=$version; installRoot=$install; keepNovoraRegistration=$true; preservePostgres=$true; databaseProtected=$true; backupInProgress=$false; databaseBackupPath=$backup.FullName}
  Set-MigrationManifest none
  Assert ((Invoke-Migrate).protection.sha256 -eq $evidence.sha256) 'existing database no-op binds this attempt protection evidence'
  $deployArgs = @{ InstallRoot=$install; DataRoot=$data; StagingRoot=$stage; PreservePostgres=$true }
  Write-Json "$config\windows-install-state.json" @{attemptId=$env:NOVORA_ATTEMPT_ID; phase='deploying'}
  & "$stage\deploy-staged-payload.ps1" @deployArgs -Mode Deploy
  & "$stage\deploy-staged-payload.ps1" @deployArgs -Mode SelfTest
  Reject { & "$stage\deploy-staged-payload.ps1" @deployArgs -Mode Activate } '不允许执行版本操作' 'phased activation rejects a target without completed MIGRATE'
  $runnerArgs = @('-NoProfile','-NonInteractive','-ExecutionPolicy','Bypass','-File',"$stage\install-runner.ps1",
    '-InstallRoot',$install,'-DataRoot',$data,'-StagingRoot',$stage,'-TargetVersion',$version,'-PreservePostgres','-LockAlreadyHeld','-Headless','-Silent')
  & "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe" @runnerArgs -MigrateOnly
  Assert ($LASTEXITCODE -eq 0 -and -not (Test-Path -LiteralPath (Join-Path $install 'active-version.json'))) 'runner persists the no-op migration without switching the pointer'
  & "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe" @runnerArgs -ActivateVersionOnly
  $installState = [IO.File]::ReadAllText("$config\windows-install-state.json") | ConvertFrom-Json
  Assert ($LASTEXITCODE -eq 0 -and $installState.phase -eq 'files-switched' -and
    ([IO.File]::ReadAllText((Join-Path $install 'active-version.json')) | ConvertFrom-Json).buildId -ceq $build) 'real runner activates the same build after SelfTest and MIGRATE'
  Remove-Item -LiteralPath (Join-Path $install 'active-version.json')
  $installState.phase = 'version-self-tested'
  Write-Json "$config\windows-install-state.json" $installState

  Set-MigrationManifest compatible ([ordered]@{'0015_add_auto_close'='ALTER TABLE public.exam_announcements ADD COLUMN extra integer; COMMIT;'})
  Reject { Invoke-Migrate } '可空' 'transaction control rejected'
  Set-MigrationManifest compatible $valid
  [IO.File]::AppendAllText((Join-Path $sqlRoot '0015_add_auto_close.sql'), ' ')
  Reject { Invoke-Migrate } 'SHA256' 'migration bytes must match the validated manifest'
  Set-MigrationManifest compatible $valid
  $fixtureServiceStatus = 'Running'
  Reject { Invoke-Migrate } '仍在运行' 'refuses migration while Novora service writes remain possible'
  $fixtureServiceStatus = 'Stopped'
  Set-MigrationManifest compatible ([ordered]@{
    '0015_add_auto_close' = $valid['0015_add_auto_close']
    '0016_missing_table' = 'ALTER TABLE public.missing_table ADD COLUMN sample integer;'
  })
  Reject { Invoke-Migrate } 'psql' 'a failing second script aborts the migration'
  Assert ((Sql "SELECT count(*) FROM information_schema.columns WHERE table_name='exam_announcements' AND column_name='auto_close_seconds'") -eq '0' -and
    (Sql "SELECT to_regclass('novora_installer.schema_migrations') IS NULL") -eq 't') 'PostgreSQL rolls back DDL and ledger together'

  Set-MigrationManifest compatible $valid
  $first = Invoke-Migrate
  Assert ($first.status -eq 'applied' -and $first.keyRowsAfter.exam_announcements -eq 2 -and
    (Sql 'SELECT count(*) FROM novora_installer.schema_migrations') -eq '1') 'compatible DDL and single ledger entry commit without changing business data'
  Assert ((Invoke-Migrate).status -eq 'already-applied' -and (Sql 'SELECT count(*) FROM novora_installer.schema_migrations') -eq '1') 'same attempt replays from durable ledger, not by repeating DDL'
  & "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe" @runnerArgs -MigrateOnly
  if ($LASTEXITCODE -ne 0) { throw "Runner migration failed: $([IO.File]::ReadAllText($env:NOVORA_PROGRESS_FILE))" }
  Write-Output 'PASS: runner accepts a committed compatible migration ledger on replay'
  & "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe" @runnerArgs -ActivateVersionOnly
  Assert ($LASTEXITCODE -eq 0 -and (Test-Path -LiteralPath (Join-Path $install 'active-version.json'))) 'runner activates a build after compatible migration commits'
  Remove-Item -LiteralPath (Join-Path $install 'active-version.json')
  Write-Json "$config\windows-install-state.json" $installState
  Set-MigrationManifest compatible ([ordered]@{'0015_add_auto_close'='ALTER TABLE public.exam_announcements ADD COLUMN IF NOT EXISTS other_seconds integer;'})
  Reject { Invoke-Migrate } 'different SQL' 'migration ID reuse with different bytes is refused'
  Set-MigrationManifest compatible $valid
  Assert ((Invoke-Migrate Rollback).restoreRequired -eq $false -and (Sql 'SELECT count(*) FROM novora_installer.schema_migrations') -eq '1') 'program rollback does not restore or undo compatible database migrations'
  Sql 'INSERT INTO public.exam_announcements VALUES (3)' | Out-Null
  Reject { Invoke-Migrate } 'rows changed' 'changed data since the protection backup blocks migration'

  Sql 'CREATE DATABASE restore_fixture' postgres | Out-Null
  & "$PostgresBin\pg_restore.exe" --no-password --single-transaction --exit-on-error -h 127.0.0.1 -p $port -U novora -d restore_fixture $backup.FullName
  Assert ($LASTEXITCODE -eq 0 -and (Sql 'SELECT count(*) FROM public.exam_announcements' restore_fixture) -eq '2' -and
    (Sql 'SELECT count(*) FROM public.exam_data' restore_fixture) -eq '1') 'the archived pre-migration dump restores to an isolated database with matching business rows'
  $archiveBytes = [IO.File]::ReadAllBytes($backup.FullName)
  $archiveBytes[-1] = $archiveBytes[-1] -bxor 1
  [IO.File]::WriteAllBytes($backup.FullName, $archiveBytes)
  Reject { & "$stage\validate-backup.ps1" -BackupFile $backup.FullName -InstallRoot $install -DataRoot $data -ProtectionEvidence } '归档不匹配' 'same-length archive corruption invalidates protection evidence'
  Write-Output 'FULL INSTALL MIGRATION SMOKE PASS (real disposable PostgreSQL; SCM mocked)'
} finally {
  if ($started) { & "$PostgresBin\pg_ctl.exe" -D $cluster -w stop -m fast }
  foreach ($entry in $previousEnvironment.GetEnumerator()) { [Environment]::SetEnvironmentVariable($entry.Key, $entry.Value) }
  Write-Output "Fixture retained for review: $root"
}
