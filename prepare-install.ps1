[CmdletBinding()]
param(
  [string]$InstallRoot = "$env:ProgramFiles\Novora",
  [string]$DataRoot = "$env:ProgramData\Novora",
  [string]$StagingRoot,
  [string]$TargetVersion,
  [switch]$LockAlreadyHeld,
  [switch]$PreservePostgres,
  [switch]$KeepNovoraRegistration,
  [ValidateSet('All','FreezeWrites','ProtectDatabase','SnapshotProgram')][string]$Mode = 'All'
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'operation-progress.ps1')
. (Join-Path $PSScriptRoot 'install-recovery.ps1')
$script:NovoraMaintenanceLogPath = Join-Path $DataRoot 'logs\maintenance.log'
$maintenance = $null
$journal = $null
function Stop-NovoraApplicationWrites {
  $existing = Get-Service -Name 'Novora' -ErrorAction SilentlyContinue
  if ($existing -and $existing.Status -ne 'Stopped') {
    Write-NovoraProgress -Stage upgrade -Item '停止 Novora'
    Request-NovoraService 'Novora' stop
    Wait-NovoraService 'Novora' 'Stopped' upgrade '等待 Novora 停止' 60 180
  }
  Write-NovoraProgress -Stage upgrade -Item '确认 Novora 受管进程已退出'
  Stop-NovoraOwnedProcessTrees -InstallRoot $InstallRoot | Out-Null
  $prefix = [IO.Path]::GetFullPath($InstallRoot).TrimEnd('\') + '\'
  Get-Process -Name NovoraLauncher,NovoraTray -ErrorAction SilentlyContinue | Where-Object {
    $_.Path -and $_.Path.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)
  } | Stop-Process -Force -ErrorAction Stop
}
try {
  if (-not $LockAlreadyHeld) { $maintenance = Enter-NovoraMaintenance $InstallRoot $DataRoot }
  $programPrefix = [IO.Path]::GetFullPath($InstallRoot).TrimEnd('\') + '\'
  $dataPrefix = [IO.Path]::GetFullPath($DataRoot).TrimEnd('\') + '\'
  if ($programPrefix.StartsWith($dataPrefix, [StringComparison]::OrdinalIgnoreCase) -or $dataPrefix.StartsWith($programPrefix, [StringComparison]::OrdinalIgnoreCase)) { throw '程序目录与数据目录必须相互独立，未覆盖文件。' }
  Assert-NovoraUpdateReady $InstallRoot
  $resolvedTargetVersion = if ($TargetVersion) { $TargetVersion } else { Get-NovoraProductVersion }
  Assert-NovoraFullInstall $InstallRoot -TargetVersion $resolvedTargetVersion
  $statePath = Join-Path $DataRoot 'config\windows-install-recovery.json'
  $stateJournalPath = Join-Path $DataRoot 'config\windows-install-state.json'
  $snapshot = Join-Path $DataRoot 'install-recovery\files'
  $activePointerPath = Join-Path $InstallRoot 'active-version.json'
  if ($Mode -ne 'All' -and (-not $KeepNovoraRegistration -or -not $LockAlreadyHeld -or -not $env:NOVORA_ATTEMPT_ID)) {
    throw '分段安装准备缺少维护锁或 attemptId。'
  }
  if ($Mode -in @('ProtectDatabase','SnapshotProgram') -or ($Mode -eq 'FreezeWrites' -and (Test-Path -LiteralPath $statePath))) {
    $state = [IO.File]::ReadAllText($statePath) | ConvertFrom-Json
    $priorJournal = [IO.File]::ReadAllText($stateJournalPath) | ConvertFrom-Json
    if ($state.attemptId -ne $env:NOVORA_ATTEMPT_ID -or $priorJournal.attemptId -ne $env:NOVORA_ATTEMPT_ID -or
        -not $state.keepNovoraRegistration -or [bool]$state.preservePostgres -ne [bool]$PreservePostgres -or
        [string]$state.installRoot -ine [IO.Path]::GetFullPath($InstallRoot) -or $state.targetVersion -ne $resolvedTargetVersion) {
      throw '分段安装准备与当前恢复记录不匹配。'
    }
    if ($Mode -eq 'FreezeWrites' -and $priorJournal.phase -eq 'write-frozen') { return }
    if ($Mode -eq 'ProtectDatabase' -and $priorJournal.phase -eq 'database-protected' -and -not $state.backupInProgress) { return }
    if ($Mode -eq 'SnapshotProgram' -and $priorJournal.phase -eq 'program-root-cleaned' -and $state.programRootCleaned) { return }
    $expectedPhase = switch ($Mode) { FreezeWrites { 'preflight' } ProtectDatabase { 'write-frozen' } SnapshotProgram { 'database-protected' } }
    if ($priorJournal.phase -ne $expectedPhase) { throw "安装状态不允许执行准备阶段 $Mode。" }
    $journal = $priorJournal
    $oldFiles = @($state.oldFiles)
    $shouldBackupDatabase = [bool]$state.backupInProgress
    $hasExistingCluster = Test-Path -LiteralPath (Join-Path $DataRoot 'postgres-data\PG_VERSION') -PathType Leaf
    $payloadIncludesPostgres = $state.databaseManaged -eq $true
  } else {
    if (Test-Path -LiteralPath $statePath) { throw '上次完整安装尚未完成，请先运行 restore-install-services.ps1 -Rollback 恢复，再重试。' }
    $serviceRegistration = Get-CimInstance Win32_Service -Filter "Name='Novora'" -ErrorAction Stop
    if ($serviceRegistration) { Get-NovoraServiceHostPath $InstallRoot -Registered | Out-Null }
    $postgresExecutable = Join-Path (Get-NovoraPostgresRoot $InstallRoot) 'bin\pg_ctl.exe'
    $legacyPostgresExecutable = Join-Path $InstallRoot 'postgres\bin\pg_ctl.exe'
    $postgresAlternates = if ($PreservePostgres -and (Test-Path -LiteralPath $legacyPostgresExecutable -PathType Leaf)) { @($legacyPostgresExecutable) } else { @() }
    Assert-NovoraServicePath NovoraPostgreSQL $postgresExecutable (Join-Path $DataRoot 'postgres-data') -AlternateExecutables $postgresAlternates
    $service = Get-Service -Name Novora -ErrorAction SilentlyContinue
    $database = Get-Service -Name NovoraPostgreSQL -ErrorAction SilentlyContinue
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
      $payloadIncludesPostgres = @($payloadNames | Where-Object { $_ -match '^(?i:postgres|runtime[\\/]postgres)[\\/]' }).Count -gt 0
    }
    if ($PreservePostgres -and $hasExistingCluster -and (-not $database -or $database.Status -ne 'Running')) {
      throw '检测到现有 PostgreSQL 数据，但 NovoraPostgreSQL 未运行；请先启动 PostgreSQL 再完整覆盖安装，以创建最新保护备份。'
    }
    $installedRuntimePostgres = Join-Path $InstallRoot 'runtime\postgres\bin\pg_ctl.exe'
    $stagedRuntimePostgres = if ($StagingRoot) { Join-Path $StagingRoot 'runtime\postgres\bin\postgres.exe' } else { '' }
    if ($PreservePostgres -and $hasExistingCluster -and -not (Test-Path -LiteralPath $installedRuntimePostgres -PathType Leaf) -and
        $stagedRuntimePostgres -and (Test-Path -LiteralPath $stagedRuntimePostgres -PathType Leaf)) {
      $dataMajor = ([IO.File]::ReadAllText((Join-Path $DataRoot 'postgres-data\PG_VERSION'))).Trim()
      $stagedVersion = Invoke-NovoraNative $stagedRuntimePostgres @('--version')
      $stagedMajor = if ($stagedVersion.ExitCode -eq 0) { Get-NovoraPostgresMajorFromVersionOutput $stagedVersion.Output } else { '' }
      if (-not $stagedMajor -or $stagedMajor -ne $dataMajor) {
        throw "PostgreSQL 稳定运行时迁移版本不兼容：数据目录为 $dataMajor，安装包为 $stagedMajor；旧运行时和数据均已保留。"
      }
    }
    $port = 3000
    $envPath = Join-Path $DataRoot 'config\.env'
    if ((Test-Path -LiteralPath (Join-Path $DataRoot 'config\windows-initialized.json') -PathType Leaf) -and
        -not (Test-Path -LiteralPath $envPath -PathType Leaf)) { throw '已初始化的 Novora 缺少数据库配置，未覆盖文件。请恢复原配置后重试。' }
    if (Test-Path -LiteralPath $envPath) {
      $match = [regex]::Match([IO.File]::ReadAllText($envPath), '(?m)^\s*PORT\s*=\s*["'']?(\d+)')
      if ($match.Success) { $port = [int]$match.Groups[1].Value }
    }
    $oldFiles = @(Get-NovoraPayloadFiles $InstallRoot -PreservePostgres:$PreservePostgres)
    $componentPointer = Join-Path $InstallRoot 'updater\components.json'
    if ((Test-Path -LiteralPath $componentPointer -PathType Leaf) -and ($oldFiles -notcontains 'updater\components.json')) { $oldFiles += 'updater\components.json' }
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
    $journal = Update-NovoraInstallJournal -DataRoot $DataRoot -Phase 'preflight' -AttemptId $env:NOVORA_ATTEMPT_ID -ProductVersion (Get-NovoraProductVersion $InstallRoot)
    $previousApiVersion = [string]$journal.productVersion
    if (Test-Path -LiteralPath $componentPointer -PathType Leaf) {
      $previousApiVersion = [string](([IO.File]::ReadAllText($componentPointer) | ConvertFrom-Json).api.version)
    }

    # Persist recovery mode before any backup begins. PreservePostgres only backs up
    # an already-running database, so that path never changes PostgreSQL service state.
    $shouldBackupDatabase = if ($PreservePostgres) { $hasExistingCluster } else { $payloadIncludesPostgres -and $hasExistingCluster }
    $activeVersionPointerExisted = Test-Path -LiteralPath $activePointerPath -PathType Leaf
    $activeVersionPointerJson = if ($activeVersionPointerExisted) { [IO.File]::ReadAllText($activePointerPath) } else { $null }
    $state = [ordered]@{
      attemptId = $journal.attemptId
      productVersion = [string]$journal.productVersion
      apiVersion = $previousApiVersion
      targetVersion = $resolvedTargetVersion
      installRoot = [IO.Path]::GetFullPath($InstallRoot)
      recoverySource = [IO.Path]::GetFullPath((Join-Path $DataRoot 'install-recovery\engine'))
      recoveryPhase = if ($shouldBackupDatabase) { 'database-backup' } else { 'program-snapshot' }
      preservePostgres = [bool]$PreservePostgres
      keepNovoraRegistration = [bool]$KeepNovoraRegistration
      databaseProtected = $false
      backupInProgress = $shouldBackupDatabase
      databaseManaged = [bool]($payloadIncludesPostgres -and -not $PreservePostgres)
      snapshotReady = $false
      programRootSnapshotReady = $false
      programRootCleaned = $false
      databaseBackupPath = ''
      databaseBackupEvidencePath = ''
      oldFiles = $oldFiles
      activeVersionPointerExisted = $activeVersionPointerExisted
      activeVersionPointerJson = $activeVersionPointerJson
      servicePathName = if ($serviceRegistration) { [string]$serviceRegistration.PathName } else { '' }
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
  }
  if ($KeepNovoraRegistration -and $Mode -in @('All','FreezeWrites')) {
    Stop-NovoraApplicationWrites
    Update-NovoraInstallJournal -DataRoot $DataRoot -Phase 'write-frozen' -AttemptId $journal.attemptId | Out-Null
  }
  if ($Mode -eq 'FreezeWrites') { return }
  if ($Mode -in @('All','ProtectDatabase')) {
    if ($shouldBackupDatabase) {
      Invoke-NovoraPreInstallBackup -InstallRoot $InstallRoot -DataRoot $DataRoot
      $backupFilter = if ($KeepNovoraRegistration) { "novora-before-install-$($env:NOVORA_ATTEMPT_ID)-*.dump" } else { 'novora-before-install-*.dump' }
      $protectionBackup = Get-ChildItem -LiteralPath (Join-Path $DataRoot 'backups') -Filter $backupFilter -File |
        Where-Object { Test-Path -LiteralPath ($_.FullName + '.db-meta.json') -PathType Leaf } |
        Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
      if (-not $protectionBackup) { throw '安装前数据库保护备份未生成，未清理旧程序。' }
      $state.databaseBackupPath = [IO.Path]::GetFullPath($protectionBackup.FullName)
      $state.databaseBackupEvidencePath = $state.databaseBackupPath + '.db-meta.json'
    }
    if (-not $shouldBackupDatabase) { Write-NovoraProgress -Stage backup -Item '没有需保护的数据库，跳过备份' -Status skipped }
    $databaseProtected = $shouldBackupDatabase -and $hasExistingCluster
    $state.recoveryPhase = 'database-protected'
    $state.databaseProtected = $databaseProtected
    $state.backupInProgress = $false
    Write-NovoraUtf8File -Path "$statePath.tmp" -Content ($state | ConvertTo-Json -Depth 4)
    Move-Item -LiteralPath "$statePath.tmp" -Destination $statePath -Force
    if ($payloadIncludesPostgres -and -not $PreservePostgres) { Assert-NovoraPostgresMajor -InstallRoot $InstallRoot -DataRoot $DataRoot }
    Update-NovoraInstallJournal -DataRoot $DataRoot -Phase 'database-protected' -AttemptId $journal.attemptId -DatabaseProtected $databaseProtected | Out-Null
  }
  if ($Mode -eq 'ProtectDatabase') { return }

  $state.recoveryPhase = 'program-snapshot'
  Write-NovoraUtf8File -Path "$statePath.tmp" -Content ($state | ConvertTo-Json -Depth 4)
  Move-Item -LiteralPath "$statePath.tmp" -Destination $statePath -Force

  # SCM can report Novora stopped while its child Node process is still closing.
  # PostgreSQL's normal service stop waits for those connections, so clear only
  # processes owned by this installation before stopping the database service.
  if (-not $KeepNovoraRegistration) { Stop-NovoraApplicationWrites }
  if ($payloadIncludesPostgres -and -not $PreservePostgres) {
    $existing = Get-Service -Name 'NovoraPostgreSQL' -ErrorAction SilentlyContinue
    if ($existing -and $existing.Status -ne 'Stopped') {
      Write-NovoraProgress -Stage upgrade -Item '停止 NovoraPostgreSQL'
      Request-NovoraService 'NovoraPostgreSQL' stop
      Wait-NovoraService 'NovoraPostgreSQL' 'Stopped' upgrade '等待 NovoraPostgreSQL 停止' 120 180
    }
  }
  Update-NovoraInstallJournal -DataRoot $DataRoot -Phase 'services-stopped' -AttemptId $journal.attemptId -ServiceWasRunning $state.serviceWasRunning -DatabaseWasRunning $state.databaseWasRunning | Out-Null

  $serviceNames = @()
  if (-not $KeepNovoraRegistration) { $serviceNames += 'Novora' }
  if (-not $PreservePostgres -and -not $KeepNovoraRegistration) { $serviceNames += 'NovoraPostgreSQL' }
  foreach ($name in $serviceNames) {
    $deleted = Invoke-NovoraNative "$env:SystemRoot\System32\sc.exe" @('delete', $name)
    if ($deleted.ExitCode -notin @(0, 1060)) { throw "服务 $name 移除失败（代码 $($deleted.ExitCode)）。" }
  }
  New-Item -ItemType Directory -Force -Path $snapshot | Out-Null
  $legacyPackagePath = Join-Path $InstallRoot 'package.json'
  if (-not (Test-Path -LiteralPath $activePointerPath -PathType Leaf) -and (Test-Path -LiteralPath $legacyPackagePath -PathType Leaf)) {
    $legacyVersion = Get-NovoraProductVersion $InstallRoot
    $legacyNames = @($oldFiles | Where-Object { [string]$_ -match '^(?i:dist|server-build|node_modules)[\\/]' -or [string]$_ -match '^(?i:package\.json|package-lock\.json|NovoraServiceHost\.exe)$' })
    if ($legacyNames.Count -gt 0) {
      $legacyHashInput = foreach ($name in ($legacyNames | Sort-Object -CaseSensitive)) {
        $legacyPath = Resolve-NovoraPayloadFile $InstallRoot ([string]$name)
        ([string]$name).Replace('\', '/') + ':' + (Get-FileHash -LiteralPath $legacyPath -Algorithm SHA256).Hash
      }
      $legacySha = [Security.Cryptography.SHA256]::Create()
      try { $legacyBuildId = ([BitConverter]::ToString($legacySha.ComputeHash([Text.Encoding]::UTF8.GetBytes(($legacyHashInput -join "`n"))))).Replace('-', '').Substring(0, 12).ToLowerInvariant() }
      finally { $legacySha.Dispose() }
      $legacyDirectory = "versions\$legacyVersion-$legacyBuildId"
      $legacyRoot = Join-Path $InstallRoot $legacyDirectory
      $legacyStaging = "$legacyRoot.staging-$($journal.attemptId)"
      $legacyParent = Split-Path -Parent $legacyRoot
      $legacyLeaf = Split-Path -Leaf $legacyRoot
      New-Item -ItemType Directory -Force -Path $legacyParent | Out-Null
      Get-ChildItem -LiteralPath $legacyParent -Directory -Filter "$legacyLeaf.staging-*" -ErrorAction SilentlyContinue | Remove-Item -Recurse -Force
      if (Test-Path -LiteralPath $legacyRoot -PathType Container) {
        $expectedLegacyFiles = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
        foreach ($name in $legacyNames) {
          if (-not $expectedLegacyFiles.Add(([string]$name).Replace('\', '/'))) { throw '旧版本程序清单包含重复路径，拒绝接管旧版本目录。' }
        }
        $actualLegacyFiles = @(Get-NovoraVersionFileNames -Root $legacyRoot)
        if ($actualLegacyFiles.Count -ne $expectedLegacyFiles.Count -or @($actualLegacyFiles | Where-Object { -not $expectedLegacyFiles.Contains([string]$_) }).Count -gt 0) {
          throw '旧版本目录文件集合与当前程序不一致，拒绝接管或覆盖旧程序。'
        }
        foreach ($name in $legacyNames) {
          $sourceFile = Resolve-NovoraPayloadFile $InstallRoot ([string]$name)
          $targetFile = Join-Path $legacyRoot (([string]$name).Replace('/', '\'))
          if (-not (Test-Path -LiteralPath $targetFile -PathType Leaf) -or
              (Get-FileHash -LiteralPath $targetFile -Algorithm SHA256).Hash -ne (Get-FileHash -LiteralPath $sourceFile -Algorithm SHA256).Hash) {
            throw '旧版本目录已存在但内容不完整，拒绝接管或覆盖旧程序。'
          }
        }
      } else {
        New-Item -ItemType Directory -Force -Path $legacyStaging | Out-Null
        foreach ($name in $legacyNames) {
          $sourceFile = Resolve-NovoraPayloadFile $InstallRoot ([string]$name)
          $relativeFile = ([string]$name).Replace('/', '\')
          $targetFile = Join-Path $legacyStaging $relativeFile
          New-Item -ItemType Directory -Force -Path (Split-Path -Parent $targetFile) | Out-Null
          Copy-Item -LiteralPath $sourceFile -Destination $targetFile -Force
        }
        [IO.Directory]::Move($legacyStaging, $legacyRoot)
      }
      $pointer = [ordered]@{ version = $legacyVersion; directory = $legacyDirectory.Replace('\', '/'); buildId = $legacyBuildId } | ConvertTo-Json -Compress
      $pointerTemp = "$activePointerPath.$([Guid]::NewGuid().ToString('N')).tmp"
      [IO.File]::WriteAllText($pointerTemp, $pointer, (New-Object Text.UTF8Encoding($false)))
      [IO.File]::Move($pointerTemp, $activePointerPath)
    }
  }
  Copy-NovoraProgramRootSnapshot $InstallRoot $snapshot -PreservePostgres:$PreservePostgres
  $state.snapshotReady = $true
  $state.programRootSnapshotReady = $true
  Write-NovoraUtf8File -Path "$statePath.tmp" -Content ($state | ConvertTo-Json -Depth 4)
  Move-Item -LiteralPath "$statePath.tmp" -Destination $statePath -Force
  Update-NovoraInstallJournal -DataRoot $DataRoot -Phase 'snapshot-ready' -AttemptId $journal.attemptId -ServiceWasRunning $state.serviceWasRunning -DatabaseWasRunning $state.databaseWasRunning -DatabaseProtected $hasExistingCluster -SnapshotReady $true | Out-Null
  Write-NovoraProgress -Stage snapshot -Item '旧版本完整程序目录已保存' -Status succeeded -Current 1 -Total 1
  Clear-NovoraProgramRoot $InstallRoot -PreservePostgres:$PreservePostgres
  $state.programRootCleaned = $true
  Write-NovoraUtf8File -Path "$statePath.tmp" -Content ($state | ConvertTo-Json -Depth 4)
  Move-Item -LiteralPath "$statePath.tmp" -Destination $statePath -Force
  Update-NovoraInstallJournal -DataRoot $DataRoot -Phase 'program-root-cleaned' -AttemptId $journal.attemptId -LastError '' | Out-Null
  Write-NovoraProgress -Stage upgrade -Item '旧程序目录已清空，准备部署新版本' -Status succeeded -Current 1 -Total 1
} catch {
  if ($journal) {
    $failurePhase = if (Test-Path -LiteralPath $statePath -PathType Leaf) { 'prepare-failed' } else { 'rolled-back' }
    try { Update-NovoraInstallJournal -DataRoot $DataRoot -Phase $failurePhase -AttemptId $journal.attemptId -LastError $_.Exception.Message | Out-Null } catch { }
  }
  throw
} finally {
  if ($maintenance) { $maintenance.ReleaseMutex(); $maintenance.Dispose() }
}
