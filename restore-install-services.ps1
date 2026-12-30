[CmdletBinding()]
param(
  [string]$InstallRoot = "$env:ProgramFiles\Novora",
  [string]$DataRoot = "$env:ProgramData\Novora",
  [switch]$LockAlreadyHeld,
  [switch]$CurrentAttemptOnly,
  [switch]$Rollback,
  [switch]$PreservePostgres,
  [ValidateSet('AwaitInitialization','UpdateServicePath','StartServices','HealthCheck','CommitApplication')][string]$FullInstallStage,
  [string]$ExpectedAttemptId
)
$ErrorActionPreference = 'Stop'
$persistentOperation = Join-Path $DataRoot 'install-recovery\engine\operation-progress.ps1'
$persistentRecovery = Join-Path $DataRoot 'install-recovery\engine\install-recovery.ps1'
if (-not $FullInstallStage -and (Test-Path -LiteralPath (Join-Path $DataRoot 'config\windows-install-recovery.json') -PathType Leaf) -and (Test-Path -LiteralPath $persistentOperation) -and (Test-Path -LiteralPath $persistentRecovery)) {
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
$recoveryAuthorized = $false
$preserveInitializationEvidence = $false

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

function Set-NovoraServicePathName {
  param([Parameter(Mandatory=$true)][string]$PathName)
  $registration = Get-CimInstance Win32_Service -Filter "Name='Novora'" -ErrorAction Stop
  if (-not $registration) { throw 'Novora service registration is missing; its original ImagePath cannot be restored.' }
  if (-not ([string]$registration.PathName).Equals($PathName, [StringComparison]::Ordinal)) {
    $changed = Invoke-CimMethod -InputObject $registration -MethodName Change -Arguments @{ PathName = $PathName }
    if ($changed.ReturnValue -ne 0) { throw "Could not restore the original Novora service ImagePath (code $($changed.ReturnValue))." }
  }
  $restored = Get-CimInstance Win32_Service -Filter "Name='Novora'" -ErrorAction Stop
  if (-not $restored -or -not ([string]$restored.PathName).Equals($PathName, [StringComparison]::Ordinal)) {
    throw 'Novora service ImagePath does not match the exact saved value.'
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
  # Keep the marker until every other artifact has been removed so retries can
  # recognize a committed transaction with unfinished cleanup.
  if (Test-Path -LiteralPath $Snapshot) { Remove-Item -LiteralPath $Snapshot -Recurse -Force }
  $targetState = Join-Path $DataRoot 'config\windows-install-target.json'
  if (Test-Path -LiteralPath $targetState -PathType Leaf) { Remove-Item -LiteralPath $targetState -Force }
  $engine = Join-Path $DataRoot 'install-recovery\engine'
  if (Test-Path -LiteralPath $engine) { Remove-Item -LiteralPath $engine -Recurse -Force }
  if (Test-Path -LiteralPath $StatePath) { Remove-Item -LiteralPath $StatePath -Force }
}

function Restore-NovoraActivePointer {
  if ($null -ne $state.activeVersionPointerExisted) {
    $activePointerPath = Join-Path $InstallRoot 'active-version.json'
    if ($state.activeVersionPointerExisted -eq $true) {
      if ([string]::IsNullOrWhiteSpace([string]$state.activeVersionPointerJson)) { throw '恢复记录缺少原活动版本指针，无法安全回滚。' }
      Write-NovoraAtomicUtf8File -Path $activePointerPath -Content ([string]$state.activeVersionPointerJson) -Exact
    } elseif (Test-Path -LiteralPath $activePointerPath -PathType Leaf) {
      Remove-Item -LiteralPath $activePointerPath -Force
    }
  }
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
  if (-not (Test-Path -LiteralPath $statePath -PathType Leaf)) {
    if ($FullInstallStage) { throw '完整安装阶段缺少恢复记录。' }
    return
  }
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
  if ($ExpectedAttemptId -and $stateAttemptId -ne $ExpectedAttemptId) { return }
  if ($FullInstallStage -and (-not $env:NOVORA_ATTEMPT_ID -or $stateAttemptId -ne $env:NOVORA_ATTEMPT_ID -or $journalAttemptId -ne $env:NOVORA_ATTEMPT_ID)) {
    throw '完整安装阶段与当前恢复记录不匹配。'
  }
  # A failed preflight must never roll back a recovery record from an earlier setup.
  $allowedRecoverySources = @([IO.Path]::GetFullPath($PSScriptRoot), [IO.Path]::GetFullPath((Join-Path $DataRoot 'install-recovery\engine')))
  if ($CurrentAttemptOnly -and [string]$state.recoverySource -notin $allowedRecoverySources) { return }
  if ([string]$state.recoverySource -notin $allowedRecoverySources) { throw '安装恢复记录的恢复引擎路径无效。' }
  if (-not ([string]$state.installRoot).Equals([IO.Path]::GetFullPath($InstallRoot), [StringComparison]::OrdinalIgnoreCase)) { throw '安装恢复记录与安装目录不匹配。' }
  $snapshot = Join-Path $DataRoot 'install-recovery\files'
  $recoveryAuthorized = $true
  $freshPending = $journal.phase -in @('awaiting-initialization', 'initialization-health-starting', 'initialization-verified')
  $preserveInitializationEvidence = $freshPending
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
  if ($FullInstallStage) {
    if (-not $state.keepNovoraRegistration -or -not $state.snapshotReady) { throw '完整安装阶段缺少当前安装快照。' }
    $allowedPhases = switch ($FullInstallStage) {
      AwaitInitialization { @('files-switched', 'awaiting-initialization') }
      UpdateServicePath { @('files-switched', 'service-path-updated') }
      StartServices { @('service-path-updated', 'health-starting', 'services-started') }
      HealthCheck { @('services-started', 'health-checked') }
      CommitApplication { @('health-checked', 'initialization-verified') }
    }
    if ($journal.phase -notin $allowedPhases) { throw "安装状态不允许执行阶段：$FullInstallStage。" }
    $version = [string]$state.targetVersion
    switch ($FullInstallStage) {
      AwaitInitialization {
        if ($env:NOVORA_FULL_INSTALL_SILENT -cnotin @('true','false')) { throw '首次安装缺少原始静默模式。' }
        $pending = [pscustomobject]@{
          attemptId = $stateAttemptId
          pendingInstallRoot = [IO.Path]::GetFullPath($InstallRoot).TrimEnd('\')
          pendingDataRoot = [IO.Path]::GetFullPath($DataRoot).TrimEnd('\')
          pendingAttemptDirectory = $env:NOVORA_ATTEMPT_DIR
          pendingVersion = $version
          pendingBuildId = $env:NOVORA_FULL_INSTALL_BUILD_ID
          pendingManifestSha256 = $env:NOVORA_FULL_INSTALL_MANIFEST_SHA256
          pendingSilent = $env:NOVORA_FULL_INSTALL_SILENT -ceq 'true'
        }
        Assert-NovoraFreshInstallHandoff $InstallRoot $DataRoot $state $pending
        if ($journal.phase -eq 'awaiting-initialization') {
          foreach ($name in @('pendingInstallRoot','pendingDataRoot','pendingAttemptDirectory','pendingVersion','pendingBuildId','pendingManifestSha256','pendingSilent')) {
            if ($journal.$name -cne $pending.$name) { throw '不得改写本次首次安装的待初始化身份。' }
          }
          return
        }
        if ((Get-Service -Name Novora -ErrorAction SilentlyContinue) -or
            (Get-Service -Name NovoraPostgreSQL -ErrorAction SilentlyContinue) -or
            (Test-Path -LiteralPath (Join-Path $DataRoot 'config\.env')) -or
            (Test-Path -LiteralPath (Join-Path $DataRoot 'postgres-data\PG_VERSION'))) {
          throw '首次安装前发现既有服务或数据库；没有写入待初始化状态。'
        }
        Update-NovoraInstallJournal -DataRoot $DataRoot -Phase 'awaiting-initialization' -AttemptId $stateAttemptId -HealthStatus 'pending' -PendingInstall $pending -LastError '' | Out-Null
        Write-NovoraProgress -Stage health -Item '程序已部署，等待初始化向导完成服务验证'
      }
      UpdateServicePath {
        $newPath = Get-NovoraFullInstallServiceImagePath $InstallRoot $DataRoot
        if ($state.servicePathName) {
          $service = Get-CimInstance Win32_Service -Filter "Name='Novora'" -ErrorAction Stop
          if (-not $service -or $service.PathName -notin @($state.servicePathName, $newPath)) { throw 'Novora 服务注册在安装期间发生变化，未切换服务路径。' }
          Set-NovoraServicePathName $newPath
        }
        # A full release replaces independently deployed web/API components.
        $componentPointer = Join-Path $InstallRoot 'updater\components.json'
        if (Test-Path -LiteralPath $componentPointer -PathType Leaf) { Remove-Item -LiteralPath $componentPointer -Force }
        Assert-NovoraRecoveryVersion $version
        Update-NovoraInstallJournal -DataRoot $DataRoot -Phase 'service-path-updated' -AttemptId $stateAttemptId -LastError '' | Out-Null
      }
      StartServices {
        if (-not $state.servicePathName) { throw '覆盖安装缺少原 Novora 服务注册，无法验证并提交。' }
        Assert-NovoraFullInstallServiceRegistration $InstallRoot $DataRoot
        Assert-NovoraRunningFullInstallDatabase $InstallRoot $DataRoot -AllowLegacyPostgres:$preservePostgres
        $leaseId = [Guid]::Empty
        if (-not [Guid]::TryParseExact($env:NOVORA_HEALTH_LEASE_ID, 'D', [ref]$leaseId) -or $leaseId -eq [Guid]::Empty) { throw '缺少完整安装启动授权。' }
        Update-NovoraInstallJournal -DataRoot $DataRoot -Phase 'health-starting' -AttemptId $stateAttemptId -HealthStatus 'pending' -HealthLeaseId $leaseId.ToString('D') | Out-Null
        Restore-NovoraOwnedServiceState -Name 'Novora' -ShouldRun $true -Item 'Novora'
        Update-NovoraInstallJournal -DataRoot $DataRoot -Phase 'services-started' -AttemptId $stateAttemptId -HealthStatus 'pending' | Out-Null
      }
      HealthCheck {
        if ($journal.phase -eq 'health-checked' -and $journal.healthStatus -eq 'verified') { return }
        if ($journal.healthStatus -ne 'pending') { throw '未记录可验证的服务启动结果。' }
        Assert-NovoraFullInstallServiceRegistration $InstallRoot $DataRoot
        Assert-NovoraRunningFullInstallDatabase $InstallRoot $DataRoot -AllowLegacyPostgres:$preservePostgres
        Wait-NovoraHealth -Port ([int]$state.port) -TimeoutSeconds 90 -ExpectedVersion $version -RequireOwnedListener
        Update-NovoraInstallJournal -DataRoot $DataRoot -Phase 'health-checked' -AttemptId $stateAttemptId -HealthStatus 'verified' | Out-Null
      }
      CommitApplication {
        $freshCommit = $journal.phase -eq 'initialization-verified'
        # A finalizer retry may encounter a service that stopped since initialization.
        # Keep the verified record so the wizard can run again, not a rollback phase.
        if ($freshCommit) { $preserveInitializationEvidence = $true }
        if ($journal.healthStatus -cne 'verified') { throw '业务健康未验证，未提交完整安装。' }
        $buildId = $env:NOVORA_FULL_INSTALL_BUILD_ID
        $manifestSha256 = $env:NOVORA_FULL_INSTALL_MANIFEST_SHA256
        if ($freshCommit) {
          Assert-NovoraFreshInstallHandoff $InstallRoot $DataRoot $state $journal
          if ($journal.pendingAttemptDirectory -ine $env:NOVORA_ATTEMPT_DIR -or
              $journal.pendingBuildId -cne $buildId -or $journal.pendingManifestSha256 -cne $manifestSha256 -or
              $env:NOVORA_FULL_INSTALL_SILENT -cnotin @('true','false') -or
              $journal.pendingSilent -ne ($env:NOVORA_FULL_INSTALL_SILENT -ceq 'true') -or
              [int]$journal.initializationVerifiedPort -lt 1 -or [int]$journal.initializationVerifiedPort -gt 65535) {
            throw '首次安装验证记录与当前提交身份不一致。'
          }
        } elseif (-not $state.servicePathName) {
          throw '首次安装只能在初始化验证后提交。'
        }
        Assert-NovoraPreparedInstallTarget $InstallRoot $DataRoot $stateAttemptId $version $buildId $manifestSha256
        Assert-NovoraFullInstallServiceRegistration $InstallRoot $DataRoot
        if ($freshCommit) {
          Assert-NovoraRunningFullInstallDatabase $InstallRoot $DataRoot
          Assert-NovoraHealthListener -Port ([int]$journal.initializationVerifiedPort)
          Wait-NovoraHealth -Port ([int]$journal.initializationVerifiedPort) -TimeoutSeconds 15 -ExpectedVersion $version -RequireOwnedListener
        } else { Assert-NovoraHealthListener -Port ([int]$state.port) }
        if (-not $freshCommit -and -not $state.serviceWasRunning) {
          Restore-NovoraOwnedServiceState -Name 'Novora' -ShouldRun $false -Item 'Novora'
          Stop-NovoraOwnedProcessTrees -InstallRoot $InstallRoot | Out-Null
        }
        Update-NovoraInstallJournal -DataRoot $DataRoot -Phase 'completed' -AttemptId $stateAttemptId -CommittedVersion $version -CommittedInstallRoot ([IO.Path]::GetFullPath($InstallRoot)) `
          -CommittedBuildId $buildId -CommittedManifestSha256 $manifestSha256 -HealthLeaseId '' -LastError '' | Out-Null
        $terminalWritten = $true
        Remove-NovoraRecoveryArtifacts -StatePath $statePath -Snapshot $snapshot
      }
    }
    return
  }
  if ($freshPending) {
    throw '首次安装仍在等待初始化或登记；请从初始化向导继续，不能用旧版恢复入口提交或回滚。'
  }
  if (-not $Rollback -and $state.keepNovoraRegistration) {
    throw '完整安装必须经显式阶段健康验证并提交。'
  }
  if (-not $Rollback) {
    Ensure-NovoraServicesRegistered
    Assert-NovoraServicePath Novora (Get-NovoraServiceHostPath $InstallRoot)
    if (-not $preservePostgres) { Assert-NovoraServicePath NovoraPostgreSQL (Join-Path (Get-NovoraPostgresRoot $InstallRoot) 'bin\pg_ctl.exe') (Join-Path $DataRoot 'postgres-data') }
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
      Restore-NovoraProgramRootSnapshot $snapshot $InstallRoot -PreservePostgres:$preservePostgres
    } else {
      # Compatibility with recovery records created before clean-root upgrades.
      $manifest = Join-Path ([string]$state.recoverySource) 'payload-files.json'
      if (-not (Test-Path -LiteralPath $manifest -PathType Leaf)) { $manifest = Join-Path $PSScriptRoot 'payload-files.json' }
      if (Test-Path -LiteralPath $manifest) {
        foreach ($name in ([IO.File]::ReadAllText($manifest) | ConvertFrom-Json)) {
          if ($preservePostgres -and [string]$name -match '^(?i:postgres|runtime[\\/]postgres)[\\/]') { continue }
          $path = Resolve-NovoraPayloadFile $InstallRoot $name
          if (Test-Path -LiteralPath $path -PathType Leaf) { Remove-Item -LiteralPath $path -Force }
        }
      }
      $oldFiles = @($state.oldFiles)
      if ($preservePostgres) { $oldFiles = @($oldFiles | Where-Object { [string]$_ -notmatch '^(?i:postgres|runtime[\\/]postgres)[\\/]' }) }
      Copy-NovoraPayloadFiles $snapshot $InstallRoot $oldFiles -Stage recovery
      $partialFiles = @(Get-ChildItem -LiteralPath $InstallRoot -File -Recurse -Force)
      if ($preservePostgres) {
        $legacyPostgresPrefix = [IO.Path]::GetFullPath((Join-Path $InstallRoot 'postgres')).TrimEnd('\') + '\'
        $runtimePostgresPrefix = [IO.Path]::GetFullPath((Join-Path $InstallRoot 'runtime\postgres')).TrimEnd('\') + '\'
        $partialFiles = @($partialFiles | Where-Object {
          $path = [IO.Path]::GetFullPath($_.FullName)
          -not $path.StartsWith($legacyPostgresPrefix, [StringComparison]::OrdinalIgnoreCase) -and
            -not $path.StartsWith($runtimePostgresPrefix, [StringComparison]::OrdinalIgnoreCase)
        })
      }
      $partialFiles | Where-Object { $_.Name -match '\.novora-[0-9a-f]{32}\.(partial|previous)$' } | Remove-Item -Force
    }
    Restore-NovoraActivePointer
    if (-not $state.keepNovoraRegistration) { Ensure-NovoraServicesRegistered }
    if (-not [string]::IsNullOrWhiteSpace([string]$state.servicePathName)) {
      Set-NovoraServicePathName ([string]$state.servicePathName)
    }
    if (-not $state.keepNovoraRegistration) { Assert-NovoraServicePath Novora (Get-NovoraServiceHostPath $InstallRoot) }
    elseif ($state.servicePathName) { Get-NovoraServiceHostPath $InstallRoot -Registered | Out-Null }
    if (-not $preservePostgres -and (-not $state.keepNovoraRegistration -or $state.databaseWasRunning)) { Assert-NovoraServicePath NovoraPostgreSQL (Join-Path (Get-NovoraPostgresRoot $InstallRoot) 'bin\pg_ctl.exe') (Join-Path $DataRoot 'postgres-data') }
    Update-NovoraInstallJournal -DataRoot $DataRoot -Phase 'rollback-files-restored' -AttemptId $state.attemptId -LastError '' | Out-Null
  } elseif ($Rollback) {
    Restore-NovoraActivePointer
    if (-not $state.keepNovoraRegistration) { Ensure-NovoraServicesRegistered }
    if (-not [string]::IsNullOrWhiteSpace([string]$state.servicePathName)) {
      Set-NovoraServicePathName ([string]$state.servicePathName)
    }
    # A backup can be interrupted before the program snapshot exists. Mark the
    # recovery operation before correcting service state, but never touch files.
    Update-NovoraInstallJournal -DataRoot $DataRoot -Phase 'rollback-files-restored' -AttemptId $state.attemptId -LastError '恢复备份中断前的服务状态' | Out-Null
  } elseif (-not $Rollback) {
    Update-NovoraInstallJournal -DataRoot $DataRoot -Phase 'committing' -AttemptId $state.attemptId | Out-Null
    if (-not $state.snapshotReady) { throw '安装快照尚未完成，不能提交覆盖安装。' }
    # deploy-staged-payload.ps1 has atomically committed the new version pointer.
    $componentPointer = Join-Path $InstallRoot 'updater\components.json'
    if (Test-Path -LiteralPath $componentPointer -PathType Leaf) { Remove-Item -LiteralPath $componentPointer -Force }
    $manifestPath = Join-Path $InstallRoot 'payload-files.json'
    $oldManifest = Join-Path $snapshot 'payload-files.json'
    if ((Test-Path -LiteralPath $manifestPath) -and (Test-Path -LiteralPath $oldManifest)) {
      $current = [string[]]([IO.File]::ReadAllText($manifestPath) | ConvertFrom-Json)
      $oldNames = [string[]]([IO.File]::ReadAllText($oldManifest) | ConvertFrom-Json)
      if ($preservePostgres) {
        $current = @($current | Where-Object { [string]$_ -notmatch '^(?i:postgres|runtime[\\/]postgres)[\\/]' })
        $oldNames = @($oldNames | Where-Object { [string]$_ -notmatch '^(?i:postgres|runtime[\\/]postgres)[\\/]' })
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
    if (-not $state.keepNovoraRegistration) { Assert-NovoraServicePath Novora (Get-NovoraServiceHostPath $InstallRoot) }
    elseif ($state.servicePathName) { Get-NovoraServiceHostPath $InstallRoot -Registered | Out-Null }
    if ($databaseManaged -and (-not $state.keepNovoraRegistration -or $databaseWasRunning)) { Assert-NovoraServicePath NovoraPostgreSQL (Join-Path (Get-NovoraPostgresRoot $InstallRoot) 'bin\pg_ctl.exe') (Join-Path $DataRoot 'postgres-data') }
    if ($databaseManaged -and $databaseWasRunning) {
      Restore-NovoraOwnedServiceState -Name 'NovoraPostgreSQL' -ShouldRun $true -Item 'PostgreSQL'
      Restore-NovoraOwnedServiceState -Name 'Novora' -ShouldRun $serviceWasRunning -Item 'Novora'
    } elseif ($databaseManaged) {
      Restore-NovoraOwnedServiceState -Name 'Novora' -ShouldRun $serviceWasRunning -Item 'Novora'
      Restore-NovoraOwnedServiceState -Name 'NovoraPostgreSQL' -ShouldRun $false -Item 'PostgreSQL'
    } else {
      Restore-NovoraOwnedServiceState -Name 'Novora' -ShouldRun $serviceWasRunning -Item 'Novora'
    }
    $expectedVersion = if ($Rollback) {
      if ($state.productVersion) { [string]$state.productVersion } else { '' }
    } else {
      if ($state.targetVersion) { [string]$state.targetVersion } else { '' }
    }
    if ($state.snapshotReady -or -not $Rollback) {
      if ($expectedVersion) { Assert-NovoraRecoveryVersion $expectedVersion }
    }
    if ($serviceWasRunning) {
      $apiVersion = if ($Rollback -and $state.apiVersion) { [string]$state.apiVersion } else { $expectedVersion }
      if (-not $apiVersion) { throw '恢复记录缺少健康检查目标版本。' }
      Wait-NovoraHealth -Port ([int]$state.port) -TimeoutSeconds 90 -ExpectedVersion $apiVersion
    }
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
  if ($recoveryAuthorized -and -not $terminalWritten -and -not $preserveInitializationEvidence) {
    try { Update-NovoraInstallJournal -DataRoot $DataRoot -Phase 'recovery-failed' -AttemptId $state.attemptId -LastError $_.Exception.Message | Out-Null } catch { }
  }
  throw
} finally {
  if ($transcribing) { Stop-Transcript | Out-Null }
  if ($maintenance) { $maintenance.ReleaseMutex(); $maintenance.Dispose() }
}
