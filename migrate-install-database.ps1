[CmdletBinding()]
param(
  [Parameter(Mandatory=$true)][string]$InstallRoot,
  [Parameter(Mandatory=$true)][string]$DataRoot,
  [Parameter(Mandatory=$true)][string]$StagingRoot,
  [Parameter(Mandatory=$true)][string]$TargetVersion,
  [switch]$LockAlreadyHeld,
  [ValidateSet('Apply','Rollback')][string]$Mode = 'Apply'
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'operation-progress.ps1')
. (Join-Path $PSScriptRoot 'install-database-common.ps1')

function Invoke-NovoraMigrationTransaction($Database, [string]$Sql) {
  $start = New-Object Diagnostics.ProcessStartInfo
  $start.FileName = $Database.Psql
  $start.Arguments = "-X -w -qAt -h 127.0.0.1 -p $($Database.Port) -U novora -d novora -v ON_ERROR_STOP=1 --single-transaction -f -"
  $start.UseShellExecute = $false
  $start.CreateNoWindow = $true
  $start.RedirectStandardInput = $true
  $start.RedirectStandardOutput = $true
  $start.RedirectStandardError = $true
  $start.StandardOutputEncoding = [Text.Encoding]::UTF8
  $start.StandardErrorEncoding = [Text.Encoding]::UTF8
  foreach ($name in @($start.EnvironmentVariables.Keys)) {
    if ($name.StartsWith('PG', [StringComparison]::OrdinalIgnoreCase)) { $start.EnvironmentVariables.Remove($name) }
  }
  $start.EnvironmentVariables['PGPASSWORD'] = $Database.Password
  $start.EnvironmentVariables['PGCONNECT_TIMEOUT'] = '5'
  $start.EnvironmentVariables['PGCLIENTENCODING'] = 'UTF8'
  $child = [Diagnostics.Process]::Start($start)
  try {
    $stdout = $child.StandardOutput.ReadToEndAsync()
    $stderr = $child.StandardError.ReadToEndAsync()
    # No writable SQL temp file between validation and execution.
    $bytes = [Text.Encoding]::UTF8.GetBytes($Sql)
    $inputStream = $child.StandardInput.BaseStream
    if (-not $inputStream.WriteAsync($bytes, 0, $bytes.Length).Wait(30000)) { throw '向 PostgreSQL 写入迁移 SQL 超时。' }
    $inputStream.Close()
    if (-not $child.WaitForExit(360000)) { throw '数据库迁移等待超时；重试时以已提交 ledger 为准。' }
    if ($child.ExitCode -ne 0) {
      $errorLine = ($stderr.GetAwaiter().GetResult() -split "\r?\n" | Where-Object { $_ -match '\bERROR:' } | Select-Object -First 1)
      throw "数据库迁移未成功。psql 退出码 $($child.ExitCode)。$(Protect-NovoraMessage $errorLine)"
    }
    return ($stdout.GetAwaiter().GetResult().Trim() | ConvertFrom-Json)
  } finally {
    if (-not $child.HasExited) { $child.Kill(); $child.WaitForExit() }
    $child.Dispose()
  }
}

# Values are interpolated inside dollar-quoted DO blocks. Base64 prevents a
# path or evidence value from becoming a delimiter in the enclosing block.
function ConvertTo-NovoraSqlText([string]$Value) {
  $base64 = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($Value))
  return "convert_from(decode('$base64','base64'),'UTF8')"
}

function New-NovoraDatabaseMigrationSql($Database, $Protection, $Scripts) {
  $cluster = ConvertTo-NovoraSqlText ([IO.Path]::GetFullPath($Database.DataDirectory).Replace('\','/'))
  $expectedVersion = ConvertTo-NovoraSqlText $Protection.postgresVersion
  $expectedRows = ConvertTo-NovoraSqlText ($Protection.keyRows | ConvertTo-Json -Depth 3 -Compress)
  $recordedVersion = ConvertTo-NovoraSqlText $TargetVersion
  $rowsSql = Get-NovoraProtectionRowCountSql
  $sql = New-Object Text.StringBuilder
  [void]$sql.AppendLine(@"
SET LOCAL search_path TO pg_catalog, public;
SET LOCAL standard_conforming_strings = on;
SET LOCAL lock_timeout TO '10s';
SET LOCAL statement_timeout TO '5min';
SET LOCAL synchronous_commit TO on;
SET LOCAL client_min_messages TO warning;
DO `$guard`$
BEGIN
  IF current_user <> 'novora' OR current_database() <> 'novora' OR inet_server_port() <> $($Database.Port)
     OR lower(replace(current_setting('data_directory'), chr(92), '/')) <> lower($cluster)
     OR current_setting('server_version') <> $expectedVersion THEN
    RAISE EXCEPTION 'Novora database identity changed after protection backup';
  END IF;
  PERFORM pg_advisory_xact_lock(275197123, 2);
  IF EXISTS (SELECT 1 FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid()) THEN
    RAISE EXCEPTION 'Novora database still has other sessions; freeze application writes first';
  END IF;
END;
`$guard`$;
DO `$counts`$ $rowsSql `$counts`$;
DO `$guard`$
BEGIN
  IF current_setting('novora_install.key_rows')::jsonb <> $expectedRows::jsonb THEN
    RAISE EXCEPTION 'Novora key table rows changed after protection backup';
  END IF;
END;
`$guard`$;
CREATE SCHEMA IF NOT EXISTS novora_installer;
CREATE TABLE IF NOT EXISTS novora_installer.schema_migrations (
  id text PRIMARY KEY, sql_sha256 text NOT NULL, target_version text NOT NULL,
  attempt_id uuid NOT NULL, applied_at timestamptz NOT NULL DEFAULT clock_timestamp()
);
DO `$migrate`$
DECLARE
  stored_hash text;
  recorded jsonb := '[]';
  modified boolean;
  present boolean;
BEGIN
"@)
  foreach ($script in $Scripts) {
    $id = $script.Id
    $hash = $script.Sha256
    [void]$sql.AppendLine(@"
  SELECT sql_sha256 INTO stored_hash FROM novora_installer.schema_migrations WHERE id = '$id';
  IF stored_hash IS NOT NULL AND stored_hash <> '$hash' THEN
    RAISE EXCEPTION 'Novora migration ID has different SQL: $id';
  END IF;
  modified := false;
"@)
    foreach ($statement in $script.Statements) {
      $table = $statement.Table
      $column = $statement.Column
      $type = $statement.Type
      $displayType = if ($type -eq 'timestamptz') { 'timestamp with time zone' } else { $type }
      $allowPresent = if ($statement.IfMissing) { 'true' } else { 'false' }
      [void]$sql.AppendLine(@"
  SELECT EXISTS (
    SELECT 1 FROM pg_attribute WHERE attrelid = to_regclass('public."$table"')
      AND attname = '$column' AND attnum > 0 AND NOT attisdropped
  ) INTO present;
  IF stored_hash IS NULL AND NOT (present AND $allowPresent) THEN
    ALTER TABLE public."$table" ADD COLUMN "$column" $type;
    modified := true;
  END IF;
  IF NOT EXISTS (
    SELECT 1 FROM pg_attribute WHERE attrelid = to_regclass('public."$table"')
      AND attname = '$column' AND attnum > 0 AND NOT attisdropped AND NOT attnotnull AND NOT atthasdef
      AND attgenerated = '' AND attidentity = '' AND format_type(atttypid, atttypmod) = '$displayType'
  ) THEN
    RAISE EXCEPTION 'Novora migration column definition does not match: $table.$column';
  END IF;
"@)
    }
    [void]$sql.AppendLine(@"
  IF stored_hash IS NULL THEN
    INSERT INTO novora_installer.schema_migrations(id, sql_sha256, target_version, attempt_id)
      VALUES ('$id', '$hash', $recordedVersion, '$attemptId');
  END IF;
  recorded := recorded || jsonb_build_array(jsonb_build_object('id', '$id', 'sha256', '$hash',
    'status', CASE WHEN modified THEN 'applied' WHEN stored_hash IS NULL THEN 'already-present' ELSE 'already-applied' END));
"@)
  }
  [void]$sql.AppendLine(@"
  PERFORM set_config('novora_install.applied', recorded::text, true);
END;
`$migrate`$;
DO `$counts`$ $rowsSql `$counts`$;
DO `$guard`$
BEGIN
  IF current_setting('novora_install.key_rows')::jsonb <> $expectedRows::jsonb THEN
    RAISE EXCEPTION 'Novora migration unexpectedly changed key table rows';
  END IF;
END;
`$guard`$;
SELECT json_build_object('scripts', current_setting('novora_install.applied')::jsonb,
                         'keyRows', current_setting('novora_install.key_rows')::jsonb);
"@)
  return $sql.ToString()
}

$attemptId = [string]$env:NOVORA_ATTEMPT_ID
$buildId = [string]$env:NOVORA_FULL_INSTALL_BUILD_ID
$manifestSha256 = [string]$env:NOVORA_FULL_INSTALL_MANIFEST_SHA256
$parsedAttempt = [guid]::Empty
if (-not $LockAlreadyHeld -or -not [guid]::TryParseExact($attemptId, 'D', [ref]$parsedAttempt) -or $parsedAttempt -eq [guid]::Empty -or
    $buildId -cnotmatch '\A[a-f0-9]{12}\z' -or $manifestSha256 -cnotmatch '\A[a-f0-9]{64}\z') {
  throw '数据库迁移缺少维护锁、attemptId 或已校验的清单身份。'
}
$StagingRoot = [IO.Path]::GetFullPath($StagingRoot).TrimEnd('\')
$dataPath = [IO.Path]::GetFullPath($DataRoot).TrimEnd('\')
$installPath = [IO.Path]::GetFullPath($InstallRoot).TrimEnd('\')
if ([IO.Path]::GetDirectoryName($StagingRoot) -ine (Join-Path $dataPath 'Updates') -or
    [IO.Path]::GetFileName($StagingRoot) -notlike 'attempt-*' -or
    [IO.Path]::GetFullPath($PSScriptRoot).TrimEnd('\') -ine $StagingRoot) {
  throw '数据库迁移只能从当前安装的 Updates attempt 执行。'
}
$manifestFile = Get-Item -LiteralPath (Join-Path $StagingRoot 'payload-hashes.json') -Force
if ($manifestFile.Length -gt 16MB -or ($manifestFile.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
  throw '数据库迁移的暂存清单路径无效。'
}
$manifestBytes = [IO.File]::ReadAllBytes($manifestFile.FullName)
if ((Get-NovoraMigrationSha256 $manifestBytes) -cne $manifestSha256) { throw '数据库迁移清单与 Updater 已校验的清单摘要不一致。' }
$manifest = [Text.Encoding]::UTF8.GetString($manifestBytes) | ConvertFrom-Json
if ($manifest.format -ne 1 -or $manifest.targetProduct -cne 'PikaNova/Novora' -or $manifest.version -cne $TargetVersion -or $manifest.buildId -cne $buildId) {
  throw '数据库迁移清单的产品、版本或 build ID 不匹配。'
}
$declaration = $manifest.databaseMigration
if ($null -eq $declaration -or $declaration.mode -cnotin @('none','compatible') -or $declaration.scripts -isnot [Array]) {
  throw '完整包必须声明无迁移或兼容数据库迁移；不支持不兼容迁移。'
}
$count = $declaration.scripts.Count
if (($declaration.mode -ceq 'none' -and $count -ne 0) -or
    ($declaration.mode -ceq 'compatible' -and ($count -lt 1 -or $count -gt 16))) {
  throw '数据库迁移 SQL 数量与声明不匹配。'
}
if ($Mode -eq 'Rollback') {
  # Incompatible plans cannot reach database work.
  [ordered]@{ format = 1; attemptId = $attemptId; status = 'restore-not-required'; restoreRequired = $false } | ConvertTo-Json -Compress
  return
}
$config = Join-Path $DataRoot 'config'
$state = [IO.File]::ReadAllText((Join-Path $config 'windows-install-state.json')) | ConvertFrom-Json
$target = [IO.File]::ReadAllText((Join-Path $config 'windows-install-target.json')) | ConvertFrom-Json
if ($state.attemptId -ne $attemptId -or $state.phase -notin @('version-self-tested','database-migrated') -or
    $target.attemptId -ne $attemptId -or $target.targetVersion -cne $TargetVersion -or $target.targetBuildId -cne $buildId -or $target.selfTestPassed -ne $true -or
    [string]$target.targetVersionRoot -ine (Join-Path $installPath "versions\$TargetVersion-$buildId")) {
  throw '数据库迁移只能在当前目标静态自检通过后、激活前执行。'
}
$report = [ordered]@{
  format = 1; attemptId = $attemptId; targetVersion = $TargetVersion; buildId = $buildId
  manifestSha256 = $manifestSha256; mode = $declaration.mode; status = 'no-op'
  restoreRequired = $false; protection = $null; scripts = @(); keyRowsAfter = $null
  recordedAt = [DateTimeOffset]::UtcNow.ToString('o')
}
$reportPath = Join-Path $config 'windows-install-database-migration.json'
try {
  $hasCluster = Test-Path -LiteralPath (Join-Path $DataRoot 'postgres-data\PG_VERSION') -PathType Leaf
  if ($hasCluster) {
    $recovery = [IO.File]::ReadAllText((Join-Path $config 'windows-install-recovery.json')) | ConvertFrom-Json
    if ($recovery.attemptId -ne $attemptId -or $recovery.targetVersion -cne $TargetVersion -or -not $recovery.keepNovoraRegistration -or
        -not $recovery.preservePostgres -or -not $recovery.databaseProtected -or $recovery.backupInProgress -or
        [IO.Path]::GetFullPath([string]$recovery.installRoot).TrimEnd('\') -ine $installPath) {
      throw '未找到本次安装已完成的数据库保护记录，拒绝迁移。'
    }
    $protection = Read-NovoraProtectionEvidence $recovery.databaseBackupPath $DataRoot
    if ($protection.attemptId -ne $attemptId) { throw '保护备份不属于当前安装 attempt。' }
    $report.protection = $protection
  } elseif ((Test-Path -LiteralPath (Join-Path $config '.env')) -or $state.databaseProtected) {
    throw '已有数据库配置但未找到集群，不能将其当作未初始化的新装。'
  }
  if ($count -gt 0) {
    if (-not $hasCluster) { throw '此安装包声明了已有数据库迁移；新装或未建立数据库的安装不支持该包。' }
    $scriptDirectory = Get-Item -LiteralPath (Join-Path $StagingRoot 'database-migrations') -Force
    if (-not $scriptDirectory.PSIsContainer -or ($scriptDirectory.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
      throw '数据库迁移文件目录路径无效。'
    }
    $lastId = $null
    $scripts = @(foreach ($entry in $declaration.scripts) {
      $id = [string]$entry.id
      if ($id -cnotmatch '\A[0-9]{4}_[a-z][a-z0-9_]{0,47}\z' -or $entry.path -cne "database-migrations/$id.sql" -or
          [string]::CompareOrdinal($lastId, $id) -ge 0) { throw '数据库迁移 SQL 路径或顺序无效。' }
      $lastId = $id
      $signedFile = @($manifest.files | Where-Object { ([string]$_.path).Replace('\','/') -ceq $entry.path })
      $file = Get-Item -LiteralPath (Join-Path $StagingRoot $entry.path) -Force
      if ($signedFile.Count -ne 1 -or $file.Length -gt 8192 -or $file.PSIsContainer -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "数据库迁移 SQL 缺失或不在已验证清单中：$id"
      }
      $bytes = [IO.File]::ReadAllBytes($file.FullName)
      $hash = Get-NovoraMigrationSha256 $bytes
      if ($hash -ine $signedFile[0].sha256) { throw "数据库迁移 SQL SHA256 不匹配：$id" }
      [pscustomobject]@{ Id = $id; Sha256 = $hash; Statements = @(ConvertFrom-NovoraMigrationSql -Bytes $bytes) }
    })
    $application = Get-Service -Name Novora -ErrorAction SilentlyContinue
    if ($application -and $application.Status -ne 'Stopped') { throw 'Novora 仍在运行，数据库迁移要求先冻结业务写入。' }
    Write-NovoraProgress -Stage migration -Item '在同一 PostgreSQL 事务中执行兼容迁移并写入 ledger'
    $database = Assert-NovoraBackupDatabase $InstallRoot $DataRoot (Join-Path $DataRoot 'backups')
    $sql = New-NovoraDatabaseMigrationSql $database $protection $scripts
    $result = Invoke-NovoraMigrationTransaction $database $sql
    if ($null -eq $result -or @($result.scripts).Count -ne $count -or $null -eq $result.keyRows) {
      throw '迁移未返回可用的数据库证据；重试时以已提交 ledger 为准。'
    }
    $report.scripts = $result.scripts
    $report.status = if ($result.scripts.status -contains 'applied') { 'applied' } else { 'already-applied' }
    $report.keyRowsAfter = $result.keyRows
  }
  $receipt = $report | ConvertTo-Json -Depth 8 -Compress
  Write-NovoraAtomicUtf8File -Path $reportPath -Content $receipt -Exact
  if ($report.status -in @('no-op', 'already-applied')) { Write-NovoraProgress -Stage migration -Item '无需执行新的数据库迁移' -Status skipped }
  else { Write-NovoraProgress -Stage migration -Item '数据库迁移已完成' -Status succeeded }
  Write-Output $receipt
} catch {
  $report.status = 'failed'
  $report.error = Protect-NovoraMessage $_.Exception.Message
  try { Write-NovoraAtomicUtf8File -Path $reportPath -Content ($report | ConvertTo-Json -Depth 8 -Compress) -Exact } catch { }
  throw
}
