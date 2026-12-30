# Shared by the full-install manifest builder, protection backup and migration worker.
$script:NovoraProtectionKeyTables = @('exam_data','exam_records','exam_announcements','app_users','app_roles','device_instances')
function ConvertFrom-NovoraMigrationSql {
  param([Parameter(Mandatory=$true)][byte[]]$Bytes)
  if ($Bytes.Length -gt 8192) { throw '数据库迁移文件超过 8 KiB。' }
  $text = (New-Object Text.UTF8Encoding($false, $true)).GetString($Bytes)
  # Keep this grammar aligned with PayloadManifest.ValidateMigrationSql. Only the
  # installer owns transaction control, and SQL must not change existing data.
  $grammar = '\A[ \t\r\n]*ALTER[ \t\r\n]+TABLE[ \t\r\n]+public\.(?<table>[a-z_][a-z0-9_]{0,62})[ \t\r\n]+ADD[ \t\r\n]+COLUMN[ \t\r\n]+(?:(?<ifMissing>IF[ \t\r\n]+NOT[ \t\r\n]+EXISTS)[ \t\r\n]+)?(?<column>[a-z_][a-z0-9_]{0,62})[ \t\r\n]+(?<type>smallint|integer|bigint|boolean|text|jsonb|uuid|bytea|date|timestamptz)[ \t\r\n]*\z'
  $text = [regex]::Replace($text, '(?m)^[ \t]*--[^\r\n]*', '')
  if ($text -cmatch '[^\x00-\x7f]') { throw '迁移语句中的关键字、标识符和类型必须使用 ASCII。' }
  $statements = $text.Split(';')
  if ($statements.Count -lt 2 -or $statements.Count -gt 17 -or $statements[-1] -cmatch '[^ \t\r\n]') {
    throw '迁移文件必须包含 1 到 16 条以分号结束的兼容 SQL。'
  }
  for ($i = 0; $i -lt $statements.Count - 1; $i++) {
    $match = [regex]::Match($statements[$i], $grammar, [Text.RegularExpressions.RegexOptions]'IgnoreCase,CultureInvariant')
    $table = $match.Groups['table'].Value.ToLowerInvariant()
    if (-not $match.Success -or $table -eq 'schema_migrations') {
      throw '完整包数据库 SQL 仅允许为 public 业务表添加无默认值、可空的列；不兼容语句须由独立恢复流程支持。'
    }
    [pscustomobject]@{
      Table = $table
      Column = $match.Groups['column'].Value.ToLowerInvariant()
      Type = $match.Groups['type'].Value.ToLowerInvariant()
      IfMissing = $match.Groups['ifMissing'].Success
    }
  }
}

function Get-NovoraMigrationSha256([byte[]]$Bytes) {
  $sha = [Security.Cryptography.SHA256]::Create()
  try { return [BitConverter]::ToString($sha.ComputeHash($Bytes)).Replace('-', '').ToLowerInvariant() }
  finally { $sha.Dispose() }
}

function Get-NovoraProtectionRowCountSql {
  # These are durable business records. Do not count sessions, throttles or logs.
  $tables = "'" + ($script:NovoraProtectionKeyTables -join "','") + "'"
  return @"
DECLARE
  key_table text;
  row_total bigint;
  rows jsonb := '{}'::jsonb;
BEGIN
  FOREACH key_table IN ARRAY ARRAY[$tables] LOOP
    row_total := NULL;
    IF to_regclass('public.' || key_table) IS NOT NULL THEN
      EXECUTE format('SELECT count(*) FROM public.%I', key_table) INTO row_total;
    END IF;
    rows := rows || jsonb_build_object(key_table, row_total);
  END LOOP;
  PERFORM set_config('novora_install.key_rows', rows::text, true);
END;
"@
}

function Read-NovoraProtectionRowCounts($Database, [int]$TimeoutSeconds = 300) {
  $sql = 'DO $counts$ ' + (Get-NovoraProtectionRowCountSql) + ' $counts$; ' +
    "SELECT json_build_object('postgresVersion', current_setting('server_version'), 'keyRows', current_setting('novora_install.key_rows')::jsonb);"
  $result = Invoke-NovoraNative $Database.Psql @('-X', '-w', '-qAt', '-v', 'ON_ERROR_STOP=1',
    '-h', '127.0.0.1', '-p', "$($Database.Port)", '-U', 'novora', '-d', 'novora', '-c', $sql) -TimeoutSeconds $TimeoutSeconds
  if ($result.ExitCode -ne 0) { throw '无法读取保护备份所需的 PostgreSQL 版本或关键表行数。' }
  return ($result.Output | ConvertFrom-Json)
}

function Get-NovoraProtectionDump([string]$BackupFile, [string]$DataRoot) {
  $root = [IO.Path]::GetFullPath((Join-Path $DataRoot 'backups'))
  $path = [IO.Path]::GetFullPath($BackupFile)
  if ([IO.Path]::GetDirectoryName($path) -ine $root -or [IO.Path]::GetFileName($path) -notmatch '\Anovora-[\w-]+\.dump\z') {
    throw '只能校验 Novora 备份目录内的备份文件。'
  }
  $file = Get-Item -LiteralPath $path -Force
  if ($file.PSIsContainer -or (($file.Attributes -bor (Get-Item -LiteralPath $root -Force).Attributes) -band [IO.FileAttributes]::ReparsePoint)) {
    throw '备份路径不是普通文件，或经过重解析点。'
  }
  return $file
}

function Read-NovoraProtectionEvidence([string]$BackupFile, [string]$DataRoot) {
  $file = Get-NovoraProtectionDump $BackupFile $DataRoot
  $meta = Get-Item -LiteralPath ($file.FullName + '.db-meta.json') -Force
  if ($meta.PSIsContainer -or ($meta.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $meta.Length -gt 16384) {
    throw '安装前数据库保护证据路径无效。'
  }
  $evidence = [IO.File]::ReadAllText($meta.FullName) | ConvertFrom-Json
  $rows = $evidence.keyRows
  if ($evidence.format -ne 1 -or $evidence.file -cne $file.Name -or $evidence.bytes -ne $file.Length -or
      $evidence.validation -cne 'archive-read-complete' -or [string]$evidence.sha256 -cnotmatch '\A[a-f0-9]{64}\z' -or
      [string]::IsNullOrWhiteSpace($evidence.postgresVersion) -or $null -eq $rows -or
      @($rows.PSObject.Properties).Count -ne $script:NovoraProtectionKeyTables.Count -or
      $evidence.sha256 -ine (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash) {
    throw '安装前数据库保护证据与归档不匹配。'
  }
  foreach ($table in $script:NovoraProtectionKeyTables) {
    $property = $rows.PSObject.Properties[$table]
    if ($null -eq $property -or ($null -ne $property.Value -and
        (($property.Value -isnot [int] -and $property.Value -isnot [long]) -or $property.Value -lt 0))) {
      throw '安装前数据库保护证据的关键表行数无效。'
    }
  }
  return $evidence
}
