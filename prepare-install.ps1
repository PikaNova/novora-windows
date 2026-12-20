[CmdletBinding()]
param(
  [string]$InstallRoot = "$env:ProgramFiles\Novora",
  [string]$DataRoot = "$env:ProgramData\Novora",
  [string]$StagingRoot,
  [string]$TargetVersion,
  [switch]$LockAlreadyHeld,
  [switch]$PreservePostgres
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'operation-progress.ps1')
. (Join-Path $PSScriptRoot 'install-recovery.ps1')
$script:NovoraMaintenanceLogPath = Join-Path $DataRoot 'logs\maintenance.log'
$maintenance = $null
try {
  if (-not $LockAlreadyHeld) { $maintenance = Enter-NovoraMaintenance $InstallRoot $DataRoot }
  $programPrefix = [IO.Path]::GetFullPath($InstallRoot).TrimEnd('\') + '\'
  $dataPrefix = [IO.Path]::GetFullPath($DataRoot).TrimEnd('\') + '\'
  if ($programPrefix.StartsWith($dataPrefix, [StringComparison]::OrdinalIgnoreCase) -or $dataPrefix.StartsWith($programPrefix, [StringComparison]::OrdinalIgnoreCase)) { throw '程序目录与数据目录必须相互独立，未覆盖文件。' }
  Assert-NovoraUpdateReady $InstallRoot
  $resolvedTargetVersion = if ($TargetVersion) { $TargetVersion } else { Get-NovoraProductVersion }
  Assert-NovoraFullInstall $InstallRoot -TargetVersion $resolvedTargetVersion
  $statePath = Join-Path $DataRoot 'config\windows-install-recovery.json'
  if (Test-Path -LiteralPath $statePath) { throw '上次完整安装尚未完成，请先运行 restore-install-services.ps1 -Rollback 恢复，再重试。' }
  $journal = Update-NovoraInstallJournal -DataRoot $DataRoot -Phase 'preflight' -AttemptId $env:NOVORA_ATTEMPT_ID -ProductVersion (Get-NovoraProductVersion $InstallRoot)
  Assert-NovoraServicePath Novora (Join-Path $InstallRoot 'NovoraServiceHost.exe')
  Assert-NovoraServicePath NovoraPostgreSQL (Join-Path $InstallRoot 'postgres\bin\pg_ctl.exe') (Join-Path $DataRoot 'postgres-data')
  $service = Get-Service -Name Novora -ErrorAction SilentlyContinue
  $database = Get-Service -Name NovoraPostgreSQL -ErrorAction SilentlyContinue
  $serviceRegistration = Get-CimInstance Win32_Service -Filter "Name='Novora'" -ErrorAction SilentlyContinue
  $databaseRegistration = Get-CimInstance Win32_Service -Filter "Name='NovoraPostgreSQL'" -ErrorAction SilentlyContinue
  $serviceStartupType = if ($serviceRegistration -and $serviceRegistration.StartMode -eq 'Auto') { 'Automatic' } else { 'Manual' }
  $databaseStartupType = if ($databaseRegistration -and $databaseRegistration.StartMode -eq 'Auto') { 'Automatic' } else { 'Manual' }
  foreach ($entry in @(@{ Name = 'Novora'; Service = $service }, @{ Name = 'NovoraPostgreSQL'; Service = $database })) {
    if ($PreservePostgres -and $entry.Name -eq 'NovoraPostgreSQL') { continue }
    if ($entry.Service -and $entry.Service.Status.ToString() -notin @('Running', 'Stopped')) {
      throw "$($entry.Name) 正在切换状态（$($entry.Service.Status)），请等待服务进入运行或停止状态后重试。"
    }
  }
  if (-not $PreservePostgres -and $service -and $service.Status -eq 'Running' -and $database -and $database.Status -ne 'Running') {
    throw 'Novora 正在运行但 PostgreSQL 未运行，当前服务状态不一致；请先检查服务再重试升级。'
  }
  $hasExistingCluster = Test-Path -LiteralPath (Join-Path $DataRoot 'postgres-data\PG_VERSION') -PathType Leaf
  $payloadIncludesPostgres = $true
  if ($StagingRoot -and (Test-Path -LiteralPath (Join-Path $StagingRoot 'payload-files.json') -PathType Leaf)) {
    $payloadNames = [string[]]([IO.File]::ReadAllText((Join-Path $StagingRoot 'payload-files.json')) | ConvertFrom-Json)
    $payloadIncludesPostgres = @($payloadNames | Where-Object { $_ -match '^(?i:postgres)[\\/]' }).Count -gt 0
  }
  if ($PreservePostgres -and $hasExistingCluster -and (-not $database -or $database.Status -ne 'Running')) {
    throw '检测到现有 PostgreSQL 数据，但 NovoraPostgreSQL 未运行；请先启动 PostgreSQL 再完整覆盖安装，以创建最新保护备份。'
  }
  $port = 3000
  $envPath = Join-Path $DataRoot 'config\.env'
  if (Test-Path -LiteralPath $envPath) {
    $match = [regex]::Match([IO.File]::ReadAllText($envPath), '(?m)^\s*PORT\s*=\s*["'']?(\d+)')
    if ($match.Success) { $port = [int]$match.Groups[1].Value }
  }
  $oldFiles = @(Get-NovoraPayloadFiles $InstallRoot -PreservePostgres:$PreservePostgres)
  $componentPointer = Join-Path $InstallRoot 'updater\components.json'
  if ((Test-Path -LiteralPath $componentPointer -PathType Leaf) -and ($oldFiles -notcontains 'updater\components.json')) { $oldFiles += 'updater\components.json' }
  $snapshot = Join-Path $DataRoot 'install-recovery\files'
  if (Test-Path -LiteralPath $snapshot) { throw '存在未处理的安装快照，请检查 install-recovery 后再重试。' }
  $recoveryEngine = Join-Path $DataRoot 'install-recovery\engine'
  if (Test-Path -LiteralPath $recoveryEngine) { Remove-Item -LiteralPath $recoveryEngine -Recurse -Force }
  New-Item -ItemType Directory -Force -Path $recoveryEngine | Out-Null
  foreach ($engineFile in @('operation-progress.ps1', 'install-recovery.ps1', 'restore-install-services.ps1', 'provision-services.ps1', 'restore-backup.ps1', 'payload-files.json')) {
    $source = Join-Path $PSScriptRoot $engineFile
    if (Test-Path -LiteralPath $source -PathType Leaf) { Copy-Item -LiteralPath $source -Destination (Join-Path $recoveryEngine $engineFile) -Force }
  }
  $bytes = 0L
  $stagingPrefix = [IO.Path]::GetFullPath((Join-Path $InstallRoot '.novora-staging')).TrimEnd('\') + '\'
  foreach ($entry in Get-ChildItem -LiteralPath $InstallRoot -File -Recurse -Force) {
    if (-not ([IO.Path]::GetFullPath($entry.FullName)).StartsWith($stagingPrefix, [StringComparison]::OrdinalIgnoreCase)) { $bytes += [Int64]$entry.Length }
  }
  $drive = New-Object IO.DriveInfo([IO.Path]::GetPathRoot([IO.Path]::GetFullPath($DataRoot)))
  if ($drive.AvailableFreeSpace -lt ($bytes + 256MB)) { throw '数据盘空间不足以保存程序回退快照，未覆盖文件。' }

  # Persist recovery mode before any backup begins. PreservePostgres only backs up
  # an already-running database, so that path never changes PostgreSQL service state.
  $shouldBackupDatabase = if ($PreservePostgres) { $hasExistingCluster } else { $payloadIncludesPostgres -and $hasExistingCluster }
  $state = [ordered]@{
    attemptId = $journal.attemptId
    productVersion = [string]$journal.productVersion
    targetVersion = $resolvedTargetVersion
    installRoot = [IO.Path]::GetFullPath($InstallRoot)
    recoverySource = [IO.Path]::GetFullPath((Join-Path $DataRoot 'install-recovery\engine'))
    recoveryPhase = if ($shouldBackupDatabase) { 'database-backup' } else { 'program-snapshot' }
    preservePostgres = [bool]$PreservePostgres
    databaseProtected = $false
    backupInProgress = $shouldBackupDatabase
    databaseManaged = [bool]($payloadIncludesPostgres -and -not $PreservePostgres)
    snapshotReady = $false
    programRootSnapshotReady = $false
    programRootCleaned = $false
    databaseBackupPath = ''
    oldFiles = $oldFiles
    serviceWasRunning = [bool]($service -and $service.Status -eq 'Running')
    databaseWasRunning = [bool]($database -and $database.Status -eq 'Running')
    serviceStartupType = $serviceStartupType
    databaseStartupType = $databaseStartupType
    port = $port
    createdAt = (Get-Date).ToString('o')
  }
  New-Item -ItemType Directory -Force -Path (Split-Path -Parent $statePath) | Out-Null
  Write-NovoraUtf8File -Path "$statePath.tmp" -Content ($state | ConvertTo-Json -Depth 4)
  Move-Item -LiteralPath "$statePath.tmp" -Destination $statePath -Force
  if ($shouldBackupDatabase) {
    Invoke-NovoraPreInstallBackup -InstallRoot $InstallRoot -DataRoot $DataRoot
    $protectionBackup = Get-ChildItem -LiteralPath (Join-Path $DataRoot 'backups') -Filter 'novora-before-install-*.dump' -File | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if (-not $protectionBackup) { throw '安装前数据库保护备份未生成，未清理旧程序。' }
    $state.databaseBackupPath = [IO.Path]::GetFullPath($protectionBackup.FullName)
  }
  $databaseProtected = $shouldBackupDatabase -and $hasExistingCluster
  Update-NovoraInstallJournal -DataRoot $DataRoot -Phase 'database-protected' -AttemptId $journal.attemptId -DatabaseProtected $databaseProtected | Out-Null
  $state.recoveryPhase = 'database-protected'
  $state.databaseProtected = $databaseProtected
  $state.backupInProgress = $false
  Write-NovoraUtf8File -Path "$statePath.tmp" -Content ($state | ConvertTo-Json -Depth 4)
  Move-Item -LiteralPath "$statePath.tmp" -Destination $statePath -Force
  if ($payloadIncludesPostgres -and -not $PreservePostgres) { Assert-NovoraPostgresMajor -InstallRoot $InstallRoot -DataRoot $DataRoot }

  $state.recoveryPhase = 'program-snapshot'
  Write-NovoraUtf8File -Path "$statePath.tmp" -Content ($state | ConvertTo-Json -Depth 4)
  Move-Item -LiteralPath "$statePath.tmp" -Destination $statePath -Force

  # SCM can report Novora stopped while its child Node process is still closing.
  # PostgreSQL's normal service stop waits for those connections, so clear only
  # processes owned by this installation before stopping the database service.
  $existing = Get-Service -Name 'Novora' -ErrorAction SilentlyContinue
  if ($existing -and $existing.Status -ne 'Stopped') {
    Write-NovoraProgress -Stage upgrade -Item '停止 Novora'
    Request-NovoraService 'Novora' stop
    Wait-NovoraService 'Novora' 'Stopped' upgrade '等待 Novora 停止' 60 180
  }
  Write-NovoraProgress -Stage upgrade -Item '确认 Novora 受管进程已退出'
  Stop-NovoraOwnedProcessTrees -InstallRoot $InstallRoot | Out-Null
  if ($payloadIncludesPostgres -and -not $PreservePostgres) {
    $existing = Get-Service -Name 'NovoraPostgreSQL' -ErrorAction SilentlyContinue
    if ($existing -and $existing.Status -ne 'Stopped') {
      Write-NovoraProgress -Stage upgrade -Item '停止 NovoraPostgreSQL'
      Request-NovoraService 'NovoraPostgreSQL' stop
      Wait-NovoraService 'NovoraPostgreSQL' 'Stopped' upgrade '等待 NovoraPostgreSQL 停止' 120 180
    }
  }
  Update-NovoraInstallJournal -DataRoot $DataRoot -Phase 'services-stopped' -AttemptId $journal.attemptId -ServiceWasRunning $state.serviceWasRunning -DatabaseWasRunning $state.databaseWasRunning | Out-Null
  $prefix = [IO.Path]::GetFullPath($InstallRoot).TrimEnd('\') + '\'
  Get-Process -Name NovoraLauncher,NovoraTray -ErrorAction SilentlyContinue | Where-Object {
    $_.Path -and $_.Path.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)
  } | Stop-Process -Force -ErrorAction Stop
  Write-NovoraProgress -Stage uninstall -Item '移除旧版本服务注册'
  foreach ($name in @('Novora', 'NovoraPostgreSQL')) {
    $deleted = Invoke-NovoraNative "$env:SystemRoot\System32\sc.exe" @('delete', $name)
    if ($deleted.ExitCode -notin @(0, 1060)) { throw "服务 $name 移除失败（代码 $($deleted.ExitCode)）。" }
  }
  New-Item -ItemType Directory -Force -Path $snapshot | Out-Null
  Copy-NovoraProgramRootSnapshot $InstallRoot $snapshot
  $state.snapshotReady = $true
  $state.programRootSnapshotReady = $true
  Write-NovoraUtf8File -Path "$statePath.tmp" -Content ($state | ConvertTo-Json -Depth 4)
  Move-Item -LiteralPath "$statePath.tmp" -Destination $statePath -Force
  Update-NovoraInstallJournal -DataRoot $DataRoot -Phase 'snapshot-ready' -AttemptId $journal.attemptId -ServiceWasRunning $state.serviceWasRunning -DatabaseWasRunning $state.databaseWasRunning -DatabaseProtected $hasExistingCluster -SnapshotReady $true | Out-Null
  Write-NovoraProgress -Stage snapshot -Item '旧版本完整程序目录已保存' -Status succeeded -Current 1 -Total 1
  Clear-NovoraProgramRoot $InstallRoot
  $state.programRootCleaned = $true
  Write-NovoraUtf8File -Path "$statePath.tmp" -Content ($state | ConvertTo-Json -Depth 4)
  Move-Item -LiteralPath "$statePath.tmp" -Destination $statePath -Force
  Update-NovoraInstallJournal -DataRoot $DataRoot -Phase 'program-root-cleaned' -AttemptId $journal.attemptId -LastError '' | Out-Null
  Write-NovoraProgress -Stage upgrade -Item '旧程序目录已清空，准备部署新版本' -Status succeeded -Current 1 -Total 1
} catch {
  try { Update-NovoraInstallJournal -DataRoot $DataRoot -Phase 'prepare-failed' -LastError $_.Exception.Message | Out-Null } catch { }
  throw
} finally {
  if ($maintenance) { $maintenance.ReleaseMutex(); $maintenance.Dispose() }
}
