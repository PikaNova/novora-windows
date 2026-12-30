[CmdletBinding()]
param(
  [string]$BackupRoot,
  [string]$InstallRoot = "$env:ProgramFiles\Novora",
  [string]$DataRoot = "$env:ProgramData\Novora",
  [ValidateRange(1,365)][int]$Keep = 14,
  [switch]$LockAlreadyHeld,
  [switch]$Protection
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot "operation-progress.ps1")
if ($Protection) { . (Join-Path $PSScriptRoot 'install-database-common.ps1') }
# Half-finished updates leave a migrated-but-not-switched database; refuse before touching it.
Assert-NovoraUpdateReady $InstallRoot
if (-not $Protection) { Assert-NovoraInstallRecoveryReady $DataRoot }
Write-NovoraProgress -Stage preflight -Item "检查备份文件、配置与权限"
if ([string]::IsNullOrWhiteSpace($BackupRoot)) { $BackupRoot = Join-Path $DataRoot 'backups' }
if (-not $PSBoundParameters.ContainsKey('Keep')) {
  $policyPath = Join-Path $DataRoot 'config\windows-initialized.json'
  if (Test-Path -LiteralPath $policyPath) {
    $policy = Get-Content -LiteralPath $policyPath -Raw | ConvertFrom-Json
    if ($null -ne $policy.settings.backupKeep) {
      $Keep = [int]$policy.settings.backupKeep
      if ($Keep -lt 1 -or $Keep -gt 365) { throw '备份保留策略无效。' }
    }
  }
}
$postgresRoot = Get-NovoraPostgresRoot $InstallRoot
$pgDump = Join-Path $postgresRoot 'bin\pg_dump.exe'
if (-not (Test-Path -LiteralPath $pgDump)) { throw '找不到内置 pg_dump.exe。' }
New-Item -ItemType Directory -Force -Path $BackupRoot | Out-Null
$protectionAttemptId = $null
if ($Protection -and $env:NOVORA_ATTEMPT_ID) {
  $parsedAttempt = [guid]::Empty
  if (-not [guid]::TryParseExact($env:NOVORA_ATTEMPT_ID, 'D', [ref]$parsedAttempt) -or $parsedAttempt -eq [guid]::Empty) {
    throw '安装前保护备份缺少有效的 attemptId。'
  }
  $protectionAttemptId = $parsedAttempt.ToString('D')
}
$prefix = if ($protectionAttemptId) { "novora-before-install-$protectionAttemptId" } elseif ($Protection) { 'novora-before-install' } else { 'novora' }
$target = Join-Path $BackupRoot ("{0}-{1:yyyyMMdd-HHmmss}-{2}.dump" -f $prefix, (Get-Date), ([Guid]::NewGuid().ToString('N').Substring(0,6)))
$partial = "$target.partial"
$partialMetadata = "$target.db-meta.json.partial"
$previousPassword = $env:PGPASSWORD
$mutex = if ($LockAlreadyHeld) { $null } else { New-Object Threading.Mutex($false, 'Global\Novora.DatabaseMaintenance') }
$locked = $false
$backupWatch = [Diagnostics.Stopwatch]::StartNew()
function Get-BackupStepTimeout([int]$Limit) {
  if (-not $Protection) { return $Limit }
  # The full-install caller's overall child-process deadline is 2200 seconds.
  $remaining = 2050 - [int][Math]::Ceiling($backupWatch.Elapsed.TotalSeconds)
  if ($remaining -le 0) { throw '安装前保护备份达到校验时限，未继续覆盖安装。' }
  return [Math]::Min($Limit, $remaining)
}
try {
  if (-not $LockAlreadyHeld) {
    try { $locked = $mutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $locked = $true }
    if (-not $locked) { throw '另一个备份或恢复操作正在执行，请稍后重试。' }
  }
  $database = Assert-NovoraBackupDatabase $InstallRoot $DataRoot $BackupRoot
  $env:PGPASSWORD = $database.Password
  if ($Protection) { $sourceEvidence = Read-NovoraProtectionRowCounts $database (Get-BackupStepTimeout 300) }
  Write-NovoraProgress -Stage backup -Item '导出数据库备份（数据越多，耗时越长）'
  $dump = Invoke-NovoraNative $pgDump @('--no-password', '--host', '127.0.0.1', '--port', "$($database.Port)", '--username', 'novora', '--dbname', 'novora', '--format', 'custom', '--no-owner', '--no-privileges', '--file', $partial) -TimeoutSeconds (Get-BackupStepTimeout 1800)
  if ($dump.ExitCode -ne 0) { throw "pg_dump 失败，退出码 $($dump.ExitCode)：$($dump.Output)" }
  $pgRestore = Join-Path $postgresRoot 'bin\pg_restore.exe'
  if (-not (Test-Path -LiteralPath $pgRestore)) { throw '找不到内置 pg_restore.exe，备份尚未保存为正式文件。' }
  Write-NovoraProgress -Stage backup -Item '校验备份归档结构'
  $validation = Invoke-NovoraNative $pgRestore @('--list', $partial) -TimeoutSeconds (Get-BackupStepTimeout 300)
  if ($validation.ExitCode -ne 0) { throw "备份归档校验失败，退出码 $($validation.ExitCode)：$($validation.Output)" }
  if ($Protection) {
    $after = Read-NovoraProtectionRowCounts $database (Get-BackupStepTimeout 300)
    if (($sourceEvidence | ConvertTo-Json -Depth 4 -Compress) -cne ($after | ConvertTo-Json -Depth 4 -Compress)) {
      throw '保护备份期间关键表行数或 PostgreSQL 版本发生变化，无法继续覆盖安装。'
    }
    Write-NovoraProgress -Stage backup -Item '完整读取保护备份归档内容（不连接数据库）'
    # --list reads only the TOC. Rendering to NUL also decompresses the data
    # blocks without running DDL, making a truncated dump fail before activation.
    $readback = Invoke-NovoraNative $pgRestore @('--exit-on-error', '-f', 'NUL', $partial) -TimeoutSeconds (Get-BackupStepTimeout 900)
    if ($readback.ExitCode -ne 0) { throw '保护备份无法完整读取，未继续覆盖安装。' }
    $evidence = [ordered]@{
      format = 1
      attemptId = $protectionAttemptId
      file = [IO.Path]::GetFileName($target)
      bytes = (Get-Item -LiteralPath $partial).Length
      sha256 = (Get-FileHash -LiteralPath $partial -Algorithm SHA256).Hash.ToLowerInvariant()
      postgresVersion = $sourceEvidence.postgresVersion
      keyRows = $sourceEvidence.keyRows
      validation = 'archive-read-complete'
      capturedAt = [DateTimeOffset]::UtcNow.ToString('o')
    }
    Write-NovoraUtf8File -Path $partialMetadata -Content ($evidence | ConvertTo-Json -Depth 4)
  }
  Write-NovoraProgress -Stage backup -Item '保存备份并应用保留策略'
  Move-Item -LiteralPath $partial -Destination $target
  if ($Protection) { Move-Item -LiteralPath $partialMetadata -Destination "$target.db-meta.json" }
  # Protection backups are never removed by automatic retention.
  $resolvedBackupRoot = [IO.Path]::GetFullPath($BackupRoot).TrimEnd('\')
  Get-ChildItem -LiteralPath $BackupRoot -Filter 'novora-*.dump' -File | Where-Object { $_.Name -notlike 'novora-before-install-*' -and $_.Name -notlike 'novora-before-restore-*' -and $_.Name -notlike 'novora-before-update-*' } | Sort-Object LastWriteTime -Descending | Select-Object -Skip $Keep | ForEach-Object {
    if ([IO.Path]::GetDirectoryName($_.FullName) -ne $resolvedBackupRoot) { throw '自动清理路径超出备份目录。' }
    Remove-Item -LiteralPath $_.FullName -Force
  }
  Write-NovoraProgress -Stage complete -Item '备份已保存' -Status succeeded -Current 1 -Total 1
  Write-Output "备份完成：$target"
} finally {
  $env:PGPASSWORD = $previousPassword
  if (Test-Path -LiteralPath $partial) { Remove-Item -LiteralPath $partial -Force }
  if (Test-Path -LiteralPath $partialMetadata) { Remove-Item -LiteralPath $partialMetadata -Force }
  if ($locked) { $mutex.ReleaseMutex() }
  if ($mutex) { $mutex.Dispose() }
}
