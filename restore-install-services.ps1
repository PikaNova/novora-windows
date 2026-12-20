[CmdletBinding()]
param(
  [string]$InstallRoot = "$env:ProgramFiles\Novora",
  [string]$DataRoot = "$env:ProgramData\Novora",
  [switch]$LockAlreadyHeld,
  [switch]$CurrentAttemptOnly,
  [switch]$Rollback,
  [switch]$PreservePostgres
)
$ErrorActionPreference = 'Stop'
$persistentOperation = Join-Path $DataRoot 'install-recovery\engine\operation-progress.ps1'
$persistentRecovery = Join-Path $DataRoot 'install-recovery\engine\install-recovery.ps1'
if ((Test-Path -LiteralPath (Join-Path $DataRoot 'config\windows-install-recovery.json') -PathType Leaf) -and (Test-Path -LiteralPath $persistentOperation) -and (Test-Path -LiteralPath $persistentRecovery)) {
  . $persistentOperation
  . $persistentRecovery
} else {
  . (Join-Path $PSScriptRoot 'operation-progress.ps1')
  . (Join-Path $PSScriptRoot 'install-recovery.ps1')
}
$script:NovoraMaintenanceLogPath = Join-Path $DataRoot 'logs\maintenance.log'
$maintenance = $null
$transcribing = $false
$terminalWritten = $false

function Wait-NovoraRecoveryService {
  param([string]$Name, [string]$State, [string]$Stage, [string]$Item)
  $initial = if ($Name -eq 'NovoraPostgreSQL') { 120 } else { 60 }
  Wait-NovoraService $Name $State $Stage $Item $initial 180
}

function Restore-NovoraOwnedServiceState {
  param([Parameter(Mandatory=$true)][string]$Name, [Parameter(Mandatory=$true)][bool]$ShouldRun, [Parameter(Mandatory=$true)][string]$Item)
  $service = Get-Service -Name $Name -ErrorAction SilentlyContinue
  if (-not $service) {
    if ($ShouldRun) { throw "$Name 服务已注册状态丢失，无法恢复原运行状态。" }
    return
  }
  $status = $service.Status.ToString()
  if ($status -notin @('Running', 'Stopped', 'StartPending', 'StopPending')) { throw "$Name 处于无法恢复的状态：$status。" }
  if ($ShouldRun) {
    if ($status -eq 'StopPending') { Wait-NovoraRecoveryService $Name Stopped recovery ("等待 " + $Item + " 停止"); $status = 'Stopped' }
    if ($status -eq 'StartPending') { Wait-NovoraRecoveryService $Name Running recovery ("等待 " + $Item + " 启动"); return }
    if ($status -ne 'Running') {
      Write-NovoraProgress -Stage recovery -Item ("恢复 " + $Item + " 原运行状态")
      Request-NovoraService $Name start
    }
    Wait-NovoraRecoveryService $Name Running recovery ("等待 " + $Item + " 恢复运行")
  } else {
    if ($status -eq 'StopPending') { Wait-NovoraRecoveryService $Name Stopped recovery ("等待 " + $Item + " 停止"); return }
    if ($status -eq 'StartPending') { Wait-NovoraRecoveryService $Name Running recovery ("等待 " + $Item + " 启动"); $status = 'Running' }
    if ($status -ne 'Stopped') {
      Write-NovoraProgress -Stage recovery -Item ("恢复 " + $Item + " 原停止状态")
      Request-NovoraService $Name stop
      Wait-NovoraRecoveryService $Name Stopped recovery ("等待 " + $Item + " 恢复停止")
    }
  }
}

function Ensure-NovoraServicesRegistered {
  $provisionScript = Join-Path $InstallRoot 'provision-services.ps1'
  if (-not (Test-Path -LiteralPath $provisionScript -PathType Leaf)) { $provisionScript = Join-Path ([string]$state.recoverySource) 'provision-services.ps1' }
  if (-not (Test-Path -LiteralPath $provisionScript -PathType Leaf)) { throw '缺少服务注册脚本，无法恢复 Novora 服务。' }
  $serviceStartupType = if ([string]$state.serviceStartupType -in @('Automatic', 'Manual')) { [string]$state.serviceStartupType } else { 'Manual' }
  $databaseStartupType = if ([string]$state.databaseStartupType -in @('Automatic', 'Manual')) { [string]$state.databaseStartupType } else { 'Manual' }
  Invoke-NovoraPowerShellScript -FilePath $provisionScript -ScriptArguments @('-InstallRoot', $InstallRoot, '-DataRoot', $DataRoot, '-ServiceStartupType', $serviceStartupType, '-DatabaseStartupType', $databaseStartupType, '-LockAlreadyHeld') -TimeoutSeconds 600
}

function Restore-NovoraProtectedDatabase([string]$BackupFile) {
  if ([string]::IsNullOrWhiteSpace($BackupFile) -or -not (Test-Path -LiteralPath $BackupFile -PathType Leaf)) { throw '缺少安装前 PostgreSQL 保护备份，不能提交完整覆盖安装。' }
  $restoreScript = Join-Path $InstallRoot 'restore-backup.ps1'
  if (-not (Test-Path -LiteralPath $restoreScript -PathType Leaf)) { $restoreScript = Join-Path $PSScriptRoot 'restore-backup.ps1' }
  if (-not (Test-Path -LiteralPath $restoreScript -PathType Leaf)) { throw '新安装目录缺少 PostgreSQL 恢复脚本。' }
  Invoke-NovoraPowerShellScript -FilePath $restoreScript -ScriptArguments @('-BackupFile', $BackupFile, '-InstallRoot', $InstallRoot, '-DataRoot', $DataRoot, '-LockAlreadyHeld') -TimeoutSeconds 2200
}

function Remove-NovoraRecoveryArtifacts {
  param([Parameter(Mandatory=$true)][string]$StatePath, [Parameter(Mandatory=$true)][string]$Snapshot)
  # Remove the snapshot first and the marker second. If the process is interrupted
  # between these operations, a terminal journal lets the next invocation retry.
  if (Test-Path -LiteralPath $Snapshot) { Remove-Item -LiteralPath $Snapshot -Recurse -Force }
  if (Test-Path -LiteralPath $StatePath) { Remove-Item -LiteralPath $StatePath -Force }
  $engine = Join-Path $DataRoot 'install-recovery\engine'
  if (Test-Path -LiteralPath $engine) { Remove-Item -LiteralPath $engine -Recurse -Force }
}

function Assert-NovoraRecoveryVersion {
  param([Parameter(Mandatory=$true)][string]$ExpectedVersion)
  if ($ExpectedVersion -notmatch '^\d+\.\d+\.\d+$') { throw '恢复记录缺少有效的目标/原版本号，不能提交恢复。' }
  $actualVersion = Get-NovoraProductVersion $InstallRoot
  $componentPath = Join-Path $InstallRoot 'updater\components.json'
  if ($actualVersion -ne $ExpectedVersion -and (Test-Path -LiteralPath $componentPath -PathType Leaf)) {
    try {
      $components = [IO.File]::ReadAllText($componentPath) | ConvertFrom-Json
      $componentVersions = @('web', 'api') | ForEach-Object { [string]$components.$_.version }
      if ($componentVersions -contains $ExpectedVersion) { $actualVersion = $ExpectedVersion }
    } catch { throw '业务组件版本状态无效，不能提交恢复。' }
  }
  if ($actualVersion -ne $ExpectedVersion) { throw "恢复后的应用版本不匹配：期望 $ExpectedVersion，实际 $actualVersion。" }
  Write-NovoraProgress -Stage recovery -Item '应用版本与恢复目标一致' -Status succeeded -Current 1 -Total 1 -Message $actualVersion
}

try {
  if (-not $LockAlreadyHeld) { $maintenance = Enter-NovoraMaintenance $InstallRoot $DataRoot -AllowInstallRecovery }
  $statePath = Join-Path $DataRoot 'config\windows-install-recovery.json'
  if (-not (Test-Path -LiteralPath $statePath -PathType Leaf)) { return }
  New-Item -ItemType Directory -Force -Path (Join-Path $DataRoot 'logs') | Out-Null
  Start-Transcript -Path (Join-Path $DataRoot 'logs\install-recovery.log') -Append | Out-Null
  $transcribing = $true
  $state = [IO.File]::ReadAllText($statePath) | ConvertFrom-Json
  $preservePostgres = $state.preservePostgres -eq $true
  if ($PreservePostgres -and -not $preservePostgres) { throw '恢复调用要求保留 PostgreSQL，但安装恢复记录未标记该模式。' }
  $databaseManaged = if ($preservePostgres) { $false } elseif ($null -ne $state.databaseManaged) { $state.databaseManaged -eq $true } else { $true }
  $journalPath = Join-Path $DataRoot 'config\windows-install-state.json'
  $journal = if (Test-Path -LiteralPath $journalPath -PathType Leaf) { [IO.File]::ReadAllText($journalPath) | ConvertFrom-Json } else { $null }
  $stateAttemptId = [string]$state.attemptId
  $journalAttemptId = if ($journal) { [string]$journal.attemptId } else { '' }
  if ($journal -and $journal.phase -in @('completed', 'rolled-back')) { $terminalWritten = $true }
  if ($journal -and $journalAttemptId -and $stateAttemptId -and $journalAttemptId -ne $stateAttemptId) { throw '安装恢复记录与 journal 尝试编号不一致。' }
  # A failed preflight must never roll back a recovery record from an earlier setup.
  $allowedRecoverySources = @([IO.Path]::GetFullPath($PSScriptRoot), [IO.Path]::GetFullPath((Join-Path $DataRoot 'install-recovery\engine')))
  if ($CurrentAttemptOnly -and [string]$state.recoverySource -notin $allowedRecoverySources) { return }
  if ([string]$state.recoverySource -notin $allowedRecoverySources) { throw '安装恢复记录的恢复引擎路径无效。' }
  if (-not ([string]$state.installRoot).Equals([IO.Path]::GetFullPath($InstallRoot), [StringComparison]::OrdinalIgnoreCase)) { throw '安装恢复记录与安装目录不匹配。' }
  $snapshot = Join-Path $DataRoot 'install-recovery\files'
  if ($journal -and $journal.phase -in @('completed', 'rolled-back')) {
    if (-not $stateAttemptId -or -not $journalAttemptId -or $journalAttemptId -ne $stateAttemptId) {
      throw '终态安装恢复记录缺少匹配的 attemptId，拒绝清理不属于当前事务的恢复文件。'
    }
    # The terminal journal is authoritative for this retry. Keep it terminal if
    # cleanup fails so the same attempt can safely retry cleanup without rerunning
    # service or file recovery.
    $terminalWritten = $true
    try { Remove-NovoraRecoveryArtifacts -StatePath $statePath -Snapshot $snapshot }
    catch {
      $cleanupError = $_.Exception.Message
      try { Update-NovoraInstallJournal -DataRoot $DataRoot -Phase ([string]$journal.phase) -AttemptId $stateAttemptId -LastError $cleanupError | Out-Null } catch { }
      throw "安装已完成，但恢复标记或旧程序快照未清理，请重新运行 restore-install-services.ps1 -Rollback 完成清理。原始错误：$cleanupError"
    }
    Write-NovoraProgress -Stage recovery -Item '已清理终态恢复残留' -Status succeeded -Current 1 -Total 1
    return
  }
  if (-not $Rollback) {
    Ensure-NovoraServicesRegistered
    Assert-NovoraServicePath Novora (Join-Path $InstallRoot 'NovoraServiceHost.exe')
    if (-not $preservePostgres) { Assert-NovoraServicePath NovoraPostgreSQL (Join-Path $InstallRoot 'postgres\bin\pg_ctl.exe') (Join-Path $DataRoot 'postgres-data') }
  }
  if ($Rollback -and $state.snapshotReady) {
    Update-NovoraInstallJournal -DataRoot $DataRoot -Phase 'rolling-back' -AttemptId $state.attemptId -LastError '开始恢复旧程序和服务' | Out-Null
    $servicesToStop = @('Novora')
    if ($databaseManaged) { $servicesToStop += 'NovoraPostgreSQL' }
    foreach ($name in $servicesToStop) {
      $service = Get-Service -Name $name -ErrorAction SilentlyContinue
      if ($service) {
        $status = $service.Status.ToString()
        if ($status -eq 'StartPending') { Wait-NovoraRecoveryService $name Running recovery ("等待 " + $name + " 启动"); $status = 'Running' }
        if ($status -eq 'StopPending') { Wait-NovoraRecoveryService $name Stopped recovery ("等待 " + $name + " 停止"); $status = 'Stopped' }
      }
      if ($service -and $status -ne 'Stopped') {
        Request-NovoraService $name stop
        Wait-NovoraRecoveryService $name Stopped recovery ("停止 " + $name)
      }
      if ($name -eq 'Novora') { Stop-NovoraOwnedProcessTrees -InstallRoot $InstallRoot | Out-Null }
    }
    if ($state.programRootSnapshotReady -eq $true) {
      Write-NovoraProgress -Stage recovery -Item '清理新程序目录并恢复完整旧程序快照'
      Restore-NovoraProgramRootSnapshot $snapshot $InstallRoot
    } else {
      # Compatibility with recovery records created before clean-root upgrades.
      $manifest = Join-Path ([string]$state.recoverySource) 'payload-files.json'
      if (-not (Test-Path -LiteralPath $manifest -PathType Leaf)) { $manifest = Join-Path $PSScriptRoot 'payload-files.json' }
      if (Test-Path -LiteralPath $manifest) {
        foreach ($name in ([IO.File]::ReadAllText($manifest) | ConvertFrom-Json)) {
          if ($preservePostgres -and [string]$name -match '^(?i:postgres)[\/]') { continue }
          $path = Resolve-NovoraPayloadFile $InstallRoot $name
          if (Test-Path -LiteralPath $path -PathType Leaf) { Remove-Item -LiteralPath $path -Force }
        }
      }
      $oldFiles = @($state.oldFiles)
      if ($preservePostgres) { $oldFiles = @($oldFiles | Where-Object { [string]$_ -notmatch '^(?i:postgres)[\/]' }) }
      Copy-NovoraPayloadFiles $snapshot $InstallRoot $oldFiles -Stage recovery
      $partialFiles = @()
      foreach ($entry in Get-ChildItem -LiteralPath $InstallRoot -Force) {
        if ($preservePostgres -and $entry.Name -ieq 'postgres') { continue }
        if ($entry.PSIsContainer) { $partialFiles += Get-ChildItem -LiteralPath $entry.FullName -File -Recurse -Force }
        else { $partialFiles += $entry }
      }
      $partialFiles | Where-Object { $_.Name -match '\.novora-[0-9a-f]{32}\.(partial|previous)$' } | Remove-Item -Force
    }
    Ensure-NovoraServicesRegistered
    Assert-NovoraServicePath Novora (Join-Path $InstallRoot 'NovoraServiceHost.exe')
    if (-not $preservePostgres) { Assert-NovoraServicePath NovoraPostgreSQL (Join-Path $InstallRoot 'postgres\bin\pg_ctl.exe') (Join-Path $DataRoot 'postgres-data') }
    Update-NovoraInstallJournal -DataRoot $DataRoot -Phase 'rollback-files-restored' -AttemptId $state.attemptId -LastError '' | Out-Null
  } elseif ($Rollback) {
    Ensure-NovoraServicesRegistered
    # A backup can be interrupted before the program snapshot exists. Mark the
    # recovery operation before correcting service state, but never touch files.
    Update-NovoraInstallJournal -DataRoot $DataRoot -Phase 'rollback-files-restored' -AttemptId $state.attemptId -LastError '恢复备份中断前的服务状态' | Out-Null
  } elseif (-not $Rollback) {
    Update-NovoraInstallJournal -DataRoot $DataRoot -Phase 'committing' -AttemptId $state.attemptId | Out-Null
    if (-not $state.snapshotReady) { throw '安装快照尚未完成，不能提交覆盖安装。' }
    # Root payload is now the active application. Old version directories remain recoverable.
    $pointer = Join-Path $InstallRoot 'active-version.json'
    if (Test-Path -LiteralPath $pointer) { Remove-Item -LiteralPath $pointer -Force }
    $componentPointer = Join-Path $InstallRoot 'updater\components.json'
    if (Test-Path -LiteralPath $componentPointer -PathType Leaf) { Remove-Item -LiteralPath $componentPointer -Force }
    $manifestPath = Join-Path $InstallRoot 'payload-files.json'
    $oldManifest = Join-Path $snapshot 'payload-files.json'
    if ((Test-Path -LiteralPath $manifestPath) -and (Test-Path -LiteralPath $oldManifest)) {
      $current = [string[]]([IO.File]::ReadAllText($manifestPath) | ConvertFrom-Json)
      $oldNames = [string[]]([IO.File]::ReadAllText($oldManifest) | ConvertFrom-Json)
      if ($preservePostgres) {
        $current = @($current | Where-Object { [string]$_ -notmatch '^(?i:postgres)[\\/]' })
        $oldNames = @($oldNames | Where-Object { [string]$_ -notmatch '^(?i:postgres)[\\/]' })
      }
      foreach ($name in $oldNames) {
        if ($name -notin $current) {
          $path = Resolve-NovoraPayloadFile $InstallRoot $name
          if (Test-Path -LiteralPath $path -PathType Leaf) { Remove-Item -LiteralPath $path -Force }
        }
      }
    }
    Update-NovoraInstallJournal -DataRoot $DataRoot -Phase 'commit-files-ready' -AttemptId $state.attemptId -LastError '' | Out-Null
  }
  $databaseWasRunning = $state.databaseWasRunning -eq $true

  if ($databaseManaged -and $state.databaseProtected -eq $true -and $state.databaseBackupPath) {
    Write-NovoraProgress -Stage restore -Item '启动新 PostgreSQL 并导入安装前保护备份'
    Restore-NovoraOwnedServiceState -Name 'NovoraPostgreSQL' -ShouldRun $true -Item 'PostgreSQL'
    Restore-NovoraProtectedDatabase ([string]$state.databaseBackupPath)
    Update-NovoraInstallJournal -DataRoot $DataRoot -Phase 'database-restored' -AttemptId $state.attemptId -LastError '' | Out-Null
  }

  $serviceWasRunning = $state.serviceWasRunning -eq $true
  # A rollback must start the old executable, while a normal commit starts the
  # newly deployed one. In both cases the database state is restored explicitly,
  # including the stopped state that was previously lost after backup interruption.
  if ($Rollback -and -not $preservePostgres) { $script:NovoraPostgresVersion = '' }
  if ($Rollback -or $state.snapshotReady -or $state.recoveryPhase -eq 'database-backup') {
    if ($databaseManaged) { Assert-NovoraPostgresMajor -InstallRoot $InstallRoot -DataRoot $DataRoot }
    Assert-NovoraServicePath Novora (Join-Path $InstallRoot 'NovoraServiceHost.exe')
    if ($databaseManaged) { Assert-NovoraServicePath NovoraPostgreSQL (Join-Path $InstallRoot 'postgres\bin\pg_ctl.exe') (Join-Path $DataRoot 'postgres-data') }
    if ($databaseManaged -and $databaseWasRunning) {
      Restore-NovoraOwnedServiceState -Name 'NovoraPostgreSQL' -ShouldRun $true -Item 'PostgreSQL'
      Restore-NovoraOwnedServiceState -Name 'Novora' -ShouldRun $serviceWasRunning -Item 'Novora'
    } elseif ($databaseManaged) {
      Restore-NovoraOwnedServiceState -Name 'Novora' -ShouldRun $serviceWasRunning -Item 'Novora'
      Restore-NovoraOwnedServiceState -Name 'NovoraPostgreSQL' -ShouldRun $false -Item 'PostgreSQL'
    } else {
      Restore-NovoraOwnedServiceState -Name 'Novora' -ShouldRun $serviceWasRunning -Item 'Novora'
    }
    if ($state.snapshotReady -or -not $Rollback) {
      $expectedVersion = if ($Rollback) {
        if ($state.productVersion) { [string]$state.productVersion } else { '' }
      } else {
        if ($state.targetVersion) { [string]$state.targetVersion } else { '' }
      }
      if ($expectedVersion) { Assert-NovoraRecoveryVersion $expectedVersion }
    }
    if ($serviceWasRunning) { Wait-NovoraHealth -Port ([int]$state.port) -TimeoutSeconds 90 }
  }
  $terminalPhase = if ($Rollback) { 'rolled-back' } else { 'completed' }
  Update-NovoraInstallJournal -DataRoot $DataRoot -Phase $terminalPhase -AttemptId $state.attemptId -LastError '' | Out-Null
  $terminalWritten = $true
  try { Remove-NovoraRecoveryArtifacts -StatePath $statePath -Snapshot $snapshot }
  catch {
    $cleanupError = $_.Exception.Message
    try { Update-NovoraInstallJournal -DataRoot $DataRoot -Phase $terminalPhase -AttemptId $state.attemptId -LastError $cleanupError | Out-Null } catch { }
    throw "安装已完成，但恢复标记或旧程序快照未清理，请重新运行 restore-install-services.ps1 -Rollback 完成清理。原始错误：$cleanupError"
  }
  Write-NovoraProgress -Stage recovery -Item '原有服务运行状态已恢复' -Status succeeded -Current 1 -Total 1
} catch {
  if (-not $terminalWritten) {
    try { Update-NovoraInstallJournal -DataRoot $DataRoot -Phase 'recovery-failed' -AttemptId $state.attemptId -LastError $_.Exception.Message | Out-Null } catch { }
  }
  throw
} finally {
  if ($transcribing) { Stop-Transcript | Out-Null }
  if ($maintenance) { $maintenance.ReleaseMutex(); $maintenance.Dispose() }
}
