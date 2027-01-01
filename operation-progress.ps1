# Shared by elevated scripts. Progress contains labels only, never command output or credentials.

# build.ps1 replaces the value below with the repository package.json version when it stages
# the payload; an unstamped copy (the repository tree) means "version unknown".
$script:NovoraProductVersion = 'unreleased'
$script:NovoraPostgresVersion = ''
$script:NovoraHealthAttempt = 0
$script:NovoraHealthRemainingSeconds = 0
$script:NovoraLastHealthResponse = '尚未收到健康检查响应'
$script:NovoraHealthWatch = $null

function Get-NovoraProductVersion {
  param([string]$InstallRoot)
  # Mirrors UpdateEngine.ReadActive: an application update switches the active version
  # without touching the root package.json. Returns '' when no source is readable.
  foreach ($name in @('active-version.json', 'package.json')) {
    if (-not $InstallRoot) { break }
    $path = Join-Path $InstallRoot $name
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { continue }
    try {
      $payload = [IO.File]::ReadAllText($path) | ConvertFrom-Json
      $version = [string]$payload.version
      if ($version -match '^\d+\.\d+\.\d+$') { return $version }
    } catch { }
  }
  if ($script:NovoraProductVersion -match '^\d+\.\d+\.\d+$') { return $script:NovoraProductVersion }
  return ''
}

function Get-NovoraPostgresRoot {
  param([Parameter(Mandatory = $true)][string]$InstallRoot)
  $runtimeRoot = Join-Path $InstallRoot 'runtime\postgres'
  if (Test-Path -LiteralPath (Join-Path $runtimeRoot 'bin\pg_ctl.exe') -PathType Leaf) { return $runtimeRoot }
  return (Join-Path $InstallRoot 'postgres')
}

function Test-NovoraActiveVersionPointer {
  param([Parameter(Mandatory = $true)][object]$Active)
  $version = [string]$Active.version
  $directory = ([string]$Active.directory).Replace('\\', '/')
  $buildId = [string]$Active.buildId
  if ($version -notmatch '^\d+\.\d+\.\d+$') { return $false }
  if ([string]::IsNullOrWhiteSpace($buildId)) { return $directory -in @('.', ('versions/' + $version)) }
  return $buildId -cmatch '^[0-9a-f]{12}$' -and $directory -ceq ('versions/' + $version + '-' + $buildId)
}

function Get-NovoraVersionFileNames {
  param([Parameter(Mandatory = $true)][string]$Root, [string]$Relative = '')
  $directory = if ($Relative) { Join-Path $Root $Relative } else { $Root }
  foreach ($entry in Get-ChildItem -LiteralPath $directory -Force) {
    if (($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw '目标版本目录包含链接，拒绝复用。' }
    $name = if ($Relative) { "$Relative\$($entry.Name)" } else { $entry.Name }
    if ($entry.PSIsContainer) { Get-NovoraVersionFileNames -Root $Root -Relative $name }
    else { $name.Replace('\', '/') }
  }
}

function Write-NovoraUtf8File {
  param([Parameter(Mandatory = $true)][string]$Path, [AllowNull()][object]$Content)
  # Windows PowerShell 5.1 writes a BOM for -Encoding UTF8; these files are read by the
  # application, PostgreSQL and the control center, so they must stay plain UTF-8.
  $text = if ($Content -is [array]) { ($Content -join "`r`n") } else { [string]$Content }
  [IO.File]::WriteAllText($Path, $text + "`r`n", (New-Object Text.UTF8Encoding($false)))
}

function Write-NovoraAtomicUtf8File {
  param([Parameter(Mandatory = $true)][string]$Path, [AllowNull()][object]$Content, [switch]$Exact)
  $temporary = "$Path.$([Guid]::NewGuid().ToString('N')).tmp"
  try {
    if ($Exact) {
      [IO.File]::WriteAllText($temporary, [string]$Content, [Text.UTF8Encoding]::new($false))
      if ([IO.File]::Exists($Path)) { [IO.File]::Replace($temporary, $Path, [NullString]::Value) }
      else { [IO.File]::Move($temporary, $Path) }
    } else {
      Write-NovoraUtf8File -Path $temporary -Content $Content
      Move-Item -LiteralPath $temporary -Destination $Path -Force
    }
  } finally {
    Remove-Item -LiteralPath $temporary -Force -ErrorAction SilentlyContinue
  }
}

function Update-NovoraInstallJournal {
  param([Parameter(Mandatory=$true)][string]$DataRoot, [Parameter(Mandatory=$true)][string]$Phase,
    [string]$AttemptId, [string]$ProductVersion, [AllowNull()][Nullable[bool]]$ServiceWasRunning,
    [AllowNull()][Nullable[bool]]$DatabaseWasRunning, [AllowNull()][Nullable[bool]]$DatabaseProtected,
    [AllowNull()][Nullable[bool]]$SnapshotReady, [string]$LastError, [string]$HealthStatus, [string]$CommittedVersion, [string]$CommittedInstallRoot,
    [string]$CommittedBuildId, [string]$CommittedManifestSha256, [string]$HealthLeaseId,
    [object]$PendingInstall, [int]$InitializationVerifiedPort)
  $directory = Join-Path $DataRoot 'config'
  New-Item -ItemType Directory -Force -Path $directory | Out-Null
  $path = Join-Path $directory 'windows-install-state.json'
  $previous = $null
  if (Test-Path -LiteralPath $path -PathType Leaf) {
    try { $previous = [IO.File]::ReadAllText($path) | ConvertFrom-Json }
    catch { throw '安装状态记录损坏，未覆盖现有记录。' }
  }
  if (-not $AttemptId -and $previous -and $previous.phase -notin @('completed','rolled-back')) { $AttemptId = [string]$previous.attemptId }
  if (-not $AttemptId) { $AttemptId = [Guid]::NewGuid().ToString('N') }
  if ($previous -and $previous.attemptId -and $previous.attemptId -ne $AttemptId -and $previous.phase -notin @('completed','rolled-back')) {
    throw '存在另一轮未完成的安装状态，拒绝覆盖其 journal。'
  }
  $value = [ordered]@{
    schemaVersion = 1
    attemptId = $AttemptId
    phase = $Phase
    updatedAt = (Get-Date).ToString('o')
    productVersion = if ($ProductVersion) { $ProductVersion } elseif ($previous) { $previous.productVersion } else { $script:NovoraProductVersion }
    serviceWasRunning = if ($null -ne $ServiceWasRunning) { [bool]$ServiceWasRunning } elseif ($previous) { $previous.serviceWasRunning } else { $null }
    databaseWasRunning = if ($null -ne $DatabaseWasRunning) { [bool]$DatabaseWasRunning } elseif ($previous) { $previous.databaseWasRunning } else { $null }
    databaseProtected = if ($null -ne $DatabaseProtected) { [bool]$DatabaseProtected } elseif ($previous) { $previous.databaseProtected } else { $false }
    snapshotReady = if ($null -ne $SnapshotReady) { [bool]$SnapshotReady } elseif ($previous) { $previous.snapshotReady } else { $false }
    healthStatus = if ($HealthStatus) { $HealthStatus } elseif ($previous -and $previous.attemptId -eq $AttemptId) { $previous.healthStatus } else { $null }
    committedVersion = if ($CommittedVersion) { $CommittedVersion } elseif ($previous -and $previous.attemptId -eq $AttemptId) { $previous.committedVersion } else { $null }
    committedInstallRoot = if ($CommittedInstallRoot) { $CommittedInstallRoot } elseif ($previous -and $previous.attemptId -eq $AttemptId) { $previous.committedInstallRoot } else { $null }
    committedBuildId = if ($CommittedBuildId) { $CommittedBuildId } elseif ($previous -and $previous.attemptId -eq $AttemptId) { $previous.committedBuildId } else { $null }
    committedManifestSha256 = if ($CommittedManifestSha256) { $CommittedManifestSha256 } elseif ($previous -and $previous.attemptId -eq $AttemptId) { $previous.committedManifestSha256 } else { $null }
    healthLeaseId = if ($PSBoundParameters.ContainsKey('HealthLeaseId')) { $HealthLeaseId } elseif ($previous -and $previous.attemptId -eq $AttemptId) { $previous.healthLeaseId } else { $null }
    metadataPending = if ($CommittedVersion) { $true } elseif ($previous -and $previous.attemptId -eq $AttemptId) { $previous.metadataPending } else { $null }
    lastError = if ($PSBoundParameters.ContainsKey('LastError')) { Protect-NovoraMessage $LastError } elseif ($previous) { $previous.lastError } else { '' }
  }
  $pending = if ($PendingInstall) { $PendingInstall } elseif ($previous -and $previous.attemptId -ceq $AttemptId -and $previous.pendingVersion) { $previous }
  if ($pending) {
    foreach ($name in @('pendingInstallRoot', 'pendingDataRoot', 'pendingAttemptDirectory', 'pendingVersion', 'pendingBuildId', 'pendingManifestSha256', 'pendingSilent')) {
      $value[$name] = $pending.$name
    }
    if ($Phase -in @('initialization-verified', 'completed')) {
      $value.initializationVerifiedPort = if ($InitializationVerifiedPort) { $InitializationVerifiedPort } else { $previous.initializationVerifiedPort }
    }
  }
  Write-NovoraAtomicUtf8File -Path $path -Content ($value | ConvertTo-Json -Depth 4) -Exact
  return $value
}

function Mark-NovoraInstallTimeout {
  param([Parameter(Mandatory=$true)][string]$DataRoot, [Parameter(Mandatory=$true)][string]$Reason)
  $attemptId = $null
  $path = Join-Path $DataRoot 'config\windows-install-state.json'
  if (Test-Path -LiteralPath $path -PathType Leaf) {
    try { $attemptId = [string](([IO.File]::ReadAllText($path) | ConvertFrom-Json).attemptId) } catch { }
  }
  try { Update-NovoraInstallJournal -DataRoot $DataRoot -Phase 'step-timeout' -AttemptId $attemptId -LastError $Reason | Out-Null; return $true }
  catch { return $false }
}

function Stop-NovoraProcessTree {
  param([Parameter(Mandatory=$true)][int]$ProcessId)
  if ($ProcessId -le 0) { return $true }
  $ids = @(Get-NovoraProcessTreeIds $ProcessId)
  if ($ids.Count -eq 0) { return $true }
  $taskkill = Join-Path $env:SystemRoot 'System32\taskkill.exe'
  try {
    $killer = Start-Process -FilePath $taskkill -ArgumentList @('/PID', "$ProcessId", '/T', '/F') -WindowStyle Hidden -PassThru -Wait
    if ($killer) { $killer.Dispose() }
  } catch {
    try {
      $process = Get-Process -Id $ProcessId -ErrorAction SilentlyContinue
      if ($process) { $process.Kill() }
    } catch { }
  }
  return (Wait-NovoraProcessTreeExit -ProcessIds $ids -TimeoutSeconds 5)
}

function Stop-NovoraOwnedProcessTrees {
  param([Parameter(Mandatory=$true)][string]$InstallRoot)
  $prefix = [IO.Path]::GetFullPath($InstallRoot).TrimEnd('\') + '\'
  $ownedPaths = @(
    [IO.Path]::GetFullPath((Join-Path $InstallRoot 'NovoraServiceHost.exe')),
    [IO.Path]::GetFullPath((Join-Path $InstallRoot 'runtime\node.exe'))
  )
  $processes = @(Get-CimInstance Win32_Process -ErrorAction Stop | Where-Object {
    $_.ExecutablePath -and
      [IO.Path]::GetFullPath([string]$_.ExecutablePath).StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase) -and
      $ownedPaths -contains [IO.Path]::GetFullPath([string]$_.ExecutablePath)
  })
  foreach ($process in $processes) {
    if (-not (Stop-NovoraProcessTree -ProcessId ([int]$process.ProcessId))) {
      throw "无法结束当前安装目录中的受管进程 $($process.Name)（PID $($process.ProcessId)）。"
    }
  }
  return $processes.Count
}

function Get-NovoraProcessTreeIds {
  param([Parameter(Mandatory=$true)][int]$RootProcessId)
  if ($RootProcessId -le 0) { return @() }
  try {
    $processes = @(Get-CimInstance Win32_Process -ErrorAction Stop)
    $children = @{}
    foreach ($process in $processes) {
      $parent = [int]$process.ParentProcessId
      if (-not $children.ContainsKey($parent)) { $children[$parent] = New-Object 'System.Collections.Generic.List[int]' }
      $children[$parent].Add([int]$process.ProcessId)
    }
    $result = New-Object 'System.Collections.Generic.List[int]'
    $pending = New-Object 'System.Collections.Generic.Queue[int]'
    $result.Add($RootProcessId); $pending.Enqueue($RootProcessId)
    while ($pending.Count -gt 0) {
      $parent = $pending.Dequeue()
      if (-not $children.ContainsKey($parent)) { continue }
      foreach ($child in $children[$parent]) {
        if (-not $result.Contains($child)) { $result.Add($child); $pending.Enqueue($child) }
      }
    }
    return $result.ToArray()
  } catch { return @($RootProcessId) }
}

function Wait-NovoraProcessTreeExit {
  param([Parameter(Mandatory=$true)][int[]]$ProcessIds, [ValidateRange(1,60)][int]$TimeoutSeconds = 5)
  $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
  do {
    $alive = @($ProcessIds | Where-Object { Get-Process -Id $_ -ErrorAction SilentlyContinue })
    if ($alive.Count -eq 0) { return $true }
    Start-Sleep -Milliseconds 100
  } while ((Get-Date) -lt $deadline)
  return $false
}

function Protect-NovoraMessage([string]$Message) {
  $Message = [regex]::Replace($Message, '(?i)postgres(?:ql)?://[^\s]+', '[数据库连接已隐藏]')
  return [regex]::Replace($Message, '(?i)(?:[A-Z_]*PASSWORD)\s*=\s*[^\s]+', '[凭据已隐藏]')
}

function Write-NovoraProgress {
  param([string]$Stage, [string]$Item, [string]$Status = 'running', [int]$Current = 0,
    $Total = $null, [int]$ElapsedSeconds = 0, [int]$TimeoutSeconds = 0, [string]$Message = '',
    [Int64]$BytesCurrent = 0, [Int64]$BytesTotal = 0, [int]$FilesCurrent = 0, [int]$FilesTotal = 0,
    [int]$HealthAttempt = 0, [int]$HealthRemainingSeconds = 0, [string]$LastResponse = '', [string]$Unit = 'items', [string]$CheckId = '', [string]$CheckState = '')
  $checks = @{}
  if ($env:NOVORA_PROGRESS_FILE -and (Test-Path -LiteralPath $env:NOVORA_PROGRESS_FILE -PathType Leaf)) {
    try {
      $previous = [IO.File]::ReadAllText($env:NOVORA_PROGRESS_FILE) | ConvertFrom-Json
      if ($previous.PSObject.Properties['attemptId'] -and $previous.attemptId -eq $env:NOVORA_ATTEMPT_ID -and $previous.PSObject.Properties['checks']) {
        foreach ($entry in $previous.checks.PSObject.Properties) { $checks[$entry.Name] = [string]$entry.Value }
      }
    } catch { }
  }
  if ($CheckId -and $CheckState) { $checks[$CheckId] = $CheckState }
  $script:NovoraStage = $Stage
  $script:NovoraItem = $Item
  if ($HealthAttempt -gt 0) { $script:NovoraHealthAttempt = $HealthAttempt }
  if ($LastResponse) { $script:NovoraLastHealthResponse = Protect-NovoraMessage $LastResponse }
  $Message = Protect-NovoraMessage $Message
  $event = [ordered]@{ updatedAt = (Get-Date).ToUniversalTime().ToString('o');
    phaseId = $env:NOVORA_PHASE_ID; phaseStartedAt = $env:NOVORA_PHASE_STARTED_AT;
    unit = $Unit; checkId = $CheckId; checkState = $CheckState; checks = $checks;
    stage = $Stage; item = $Item; status = $Status; current = $Current; total = $Total;
    bytesCurrent = $BytesCurrent; bytesTotal = $BytesTotal; filesCurrent = $FilesCurrent; filesTotal = $FilesTotal;
    elapsedSeconds = $ElapsedSeconds; healthAttempt = $script:NovoraHealthAttempt;
    healthRemainingSeconds = if ($HealthRemainingSeconds -gt 0) { $HealthRemainingSeconds } elseif ($Stage -eq 'health' -and $script:NovoraHealthWatch) { [Math]::Max(0, $script:NovoraHealthRemainingSeconds - [int]$script:NovoraHealthWatch.Elapsed.TotalSeconds) } else { $script:NovoraHealthRemainingSeconds };
    lastResponse = $script:NovoraLastHealthResponse;
    timeoutSeconds = $TimeoutSeconds; message = $Message }
  if ($env:NOVORA_ATTEMPT_ID) { $event.attemptId = $env:NOVORA_ATTEMPT_ID }
  if ($env:NOVORA_PLAN_STAGES) { $event.planStages = @($env:NOVORA_PLAN_STAGES | ConvertFrom-Json) }
  if ($env:NOVORA_SKIPPED_STAGES) { $event.skippedStages = @($env:NOVORA_SKIPPED_STAGES | ConvertFrom-Json) }
  $json = $event | ConvertTo-Json -Compress
  Write-Host "NOVORA_PROGRESS:$json"
  if ($env:NOVORA_PROGRESS_FILE) {
    try {
      Write-NovoraAtomicUtf8File -Path $env:NOVORA_PROGRESS_FILE -Content $json
    } catch { Write-Verbose '无法更新进度文件；操作仍会记录最终结果。' }
  }
}

function Get-NovoraServiceHostPath {
  param([Parameter(Mandatory=$true)][string]$InstallRoot, [switch]$Registered, [switch]$AllowInstalledHost)
  $installRootPath = [IO.Path]::GetFullPath($InstallRoot)
  if ($Registered) {
    $registration = Get-CimInstance Win32_Service -Filter "Name='Novora'" -ErrorAction Stop
    if ($registration) {
      $match = [regex]::Match([string]$registration.PathName, '^\s*(?:"([^"]+)"|(\S+))')
      $command = if ($match.Groups[1].Success) { $match.Groups[1].Value } else { $match.Groups[2].Value }
      $command = [Environment]::ExpandEnvironmentVariables($command)
      if ($command -notmatch '^(?:[A-Za-z]:[\\/]|\\\\)') { throw 'Novora 服务宿主路径不是绝对路径。' }
      $exe = [IO.Path]::GetFullPath($command)
      if ($exe -ine $command.Replace('/','\')) { throw 'Novora 服务宿主路径不是规范路径。' }
      $stable = Join-Path $installRootPath 'NovoraServiceHost.exe'
      $versions = Join-Path $installRootPath 'versions'
      $parent = Split-Path -Parent $exe
      $isVersioned = [IO.Path]::GetFileName($exe) -ieq 'NovoraServiceHost.exe' -and
        [IO.Path]::GetFileName($parent) -match '^\d+\.\d+\.\d+(?:-[0-9a-f]{12})?$' -and
        (Split-Path -Parent $parent) -ieq $versions
      if ($exe -ine $stable -and -not $isVersioned) { throw 'Novora 指向其它安装目录，未修改该服务。' }
      if ($isVersioned -and -not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw '缺少已登记的版本化服务宿主。' }
      for ($part = $exe; $part; $part = Split-Path -Parent $part) {
        if ((Test-Path -LiteralPath $part) -and ([IO.File]::GetAttributes($part) -band [IO.FileAttributes]::ReparsePoint)) {
          throw 'Novora 服务宿主路径包含链接，拒绝操作。'
        }
      }
      return $exe
    }
  }
  $activePath = Join-Path $installRootPath 'active-version.json'
  $applicationRoot = $installRootPath
  if (Test-Path -LiteralPath $activePath -PathType Leaf) {
    try { $active = [IO.File]::ReadAllText($activePath) | ConvertFrom-Json }
    catch { throw '活动版本指针损坏，无法确定 Novora 服务宿主。' }
    if (-not (Test-NovoraActiveVersionPointer $active)) { throw '活动版本指针无效，无法确定 Novora 服务宿主。' }
    $directory = ([string]$active.directory).Replace('/', '\')
    if ($directory -ne '.') {
      $applicationRoot = [IO.Path]::GetFullPath((Join-Path $installRootPath $directory))
      $versionsRoot = [IO.Path]::GetFullPath((Join-Path $installRootPath 'versions')) + [IO.Path]::DirectorySeparatorChar
      if (-not $applicationRoot.StartsWith($versionsRoot, [StringComparison]::OrdinalIgnoreCase)) {
        throw '活动版本目录超出安装目录，无法确定 Novora 服务宿主。'
      }
    }
  }
  $hostPath = Join-Path $applicationRoot 'NovoraServiceHost.exe'
  if ($AllowInstalledHost -and -not (Test-Path -LiteralPath $hostPath -PathType Leaf)) {
    $registeredHost = Get-NovoraServiceHostPath $installRootPath -Registered
    if (Test-Path -LiteralPath $registeredHost -PathType Leaf) { return $registeredHost }
  }
  if (-not (Test-Path -LiteralPath $hostPath -PathType Leaf)) { throw "缺少活动版本服务宿主：$hostPath" }
  return $hostPath
}
function Assert-NovoraServicePath {
  param([string]$Name, [string]$Executable, [string]$DataDirectory, [string[]]$AlternateExecutables = @())
  $registration = Get-CimInstance Win32_Service -Filter "Name='$Name'" -ErrorAction Stop
  if (-not $registration) { return }
  $path = [regex]::Match($registration.PathName, '^\s*(?:"([^"]+)"|(\S+))')
  $registered = if ($path.Groups[1].Success) { $path.Groups[1].Value } else { $path.Groups[2].Value }
  $registeredPath = [IO.Path]::GetFullPath($registered)
  $allowedExecutables = @(@($Executable) + @($AlternateExecutables) | Where-Object { -not [string]::IsNullOrWhiteSpace([string]$_) })
  if (-not @($allowedExecutables | Where-Object { $registeredPath.Equals([IO.Path]::GetFullPath($_), [StringComparison]::OrdinalIgnoreCase) }).Count) {
    throw "$Name 指向其它安装目录，未修改该服务。"
  }
  if ($DataDirectory) {
    $data = [regex]::Match($registration.PathName, '(?i)(?:^|\s)-D\s+(?:"([^"]+)"|(\S+))')
    $registeredData = if ($data.Groups[1].Success) { $data.Groups[1].Value } else { $data.Groups[2].Value }
    if (-not $data.Success -or -not [IO.Path]::GetFullPath($registeredData).Equals([IO.Path]::GetFullPath($DataDirectory), [StringComparison]::OrdinalIgnoreCase)) {
      throw "$Name 指向其它数据库目录，未修改该服务。"
    }
  }
}

function Assert-NovoraUninstallReady {
  param([string]$PendingPath = (Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'NovoraUninstaller\pending-uninstall.json'))
  if (Test-Path -LiteralPath $PendingPath) {
    throw '上次卸载尚未完成，请先使用外部卸载重试入口继续；未开始新的维护操作。'
  }
}

function Assert-NovoraUpdateReady {
  param([string]$InstallRoot, [switch]$AllowUninstall)
    if (-not $AllowUninstall) { Assert-NovoraUninstallReady }
    $statePath = Join-Path $InstallRoot 'updater\state.json'
    if (Test-Path -LiteralPath $statePath) {
      $state = [IO.File]::ReadAllText($statePath) | ConvertFrom-Json
      if ($state.phase -in @('stopping','migrating','switching','verifying','rolling-back','repair-required')) {
        throw '上次软件更新尚未完成，请先到 Windows 设置中的软件更新区域执行恢复，再重试此操作。'
      }
    }
}

function Assert-NovoraFullInstall {
  param([string]$InstallRoot, [string]$TargetVersion)
  if (-not $TargetVersion) {
    # The installer must compare against its own stamped version, never against the
    # version already on the machine: the pre-copy check is what blocks a downgrade.
    $TargetVersion = Get-NovoraProductVersion
    if (-not $TargetVersion) { throw '此安装包未注入产品版本，无法执行安装版本检查。请使用 build.ps1 生成的完整安装包重试，未覆盖文件。' }
  }
  $activePath = Join-Path $InstallRoot 'active-version.json'
  if (Test-Path -LiteralPath $activePath) {
    $active = [IO.File]::ReadAllText($activePath) | ConvertFrom-Json
    if (-not (Test-NovoraActiveVersionPointer $active)) { throw '活动版本指针无效，未覆盖文件。' }
    if ([Version]$active.version -gt [Version]$TargetVersion) { throw '活动应用版本高于此完整安装包，禁止降级。未覆盖文件。' }
  }
  $packagePath = Join-Path $InstallRoot 'package.json'
  if (Test-Path -LiteralPath $packagePath) {
    $package = [IO.File]::ReadAllText($packagePath) | ConvertFrom-Json
    if (-not $package.version -or $package.version -notmatch '^\d+\.\d+\.\d+$') { throw '无法识别已有安装版本，未覆盖文件。' }
    if ([Version]$package.version -gt [Version]$TargetVersion) { throw '现有应用版本高于此完整安装包，禁止降级。未覆盖文件。' }
  }
  $componentsPath = Join-Path $InstallRoot 'updater\components.json'
  if (Test-Path -LiteralPath $componentsPath -PathType Leaf) {
    try { $components = [IO.File]::ReadAllText($componentsPath) | ConvertFrom-Json }
    catch { throw '业务组件版本状态损坏，完整安装未覆盖文件。' }
    foreach ($name in @('web', 'api')) {
      $component = $components.$name
      if (-not $component -or $component.version -notmatch '^\d+\.\d+\.\d+$') { throw '业务组件版本状态无效，完整安装未覆盖文件。' }
      $directory = ([string]$component.directory).Replace('\', '/')
      if ($directory -notin @('.', ('versions/' + $component.version), ('versions/' + $name + '/' + $component.version))) { throw '业务组件版本目录无效，完整安装未覆盖文件。' }
      if ([Version]$component.version -gt [Version]$TargetVersion) { throw "$name 组件版本高于此完整安装包，禁止降级。未覆盖文件。" }
    }
  }
}

function Assert-NovoraRepairVersion {
  param([string]$InstallRoot, [string]$TargetVersion)
  if (-not $TargetVersion -or $TargetVersion -notmatch '^\d+\.\d+\.\d+$') { throw '修复包未注入有效产品版本，未覆盖文件。' }
  $activeVersion = Get-NovoraProductVersion $InstallRoot
  if (-not $activeVersion) { throw '无法识别现有安装版本，未执行修复。' }
  if ([Version]$activeVersion -ne [Version]$TargetVersion) { throw '修复包版本必须与当前活动应用版本完全一致；请使用匹配版本的完整安装包。' }
  $componentsPath = Join-Path $InstallRoot 'updater\components.json'
  if (Test-Path -LiteralPath $componentsPath -PathType Leaf) {
    try { $components = [IO.File]::ReadAllText($componentsPath) | ConvertFrom-Json }
    catch { throw '业务组件版本状态损坏，未执行修复。' }
    foreach ($name in @('web', 'api')) {
      $component = $components.$name
      if (-not $component -or $component.version -notmatch '^\d+\.\d+\.\d+$') { throw '业务组件版本状态与修复包不兼容，未执行修复。' }
      $directory = ([string]$component.directory).Replace('\', '/')
      if ($directory -notin @('.', ('versions/' + $component.version), ('versions/' + $name + '/' + $component.version))) { throw '业务组件版本目录无效，未执行修复。' }
    }
  }
}

function Enter-NovoraMaintenance {
  param([string]$InstallRoot, [string]$DataRoot = "$env:ProgramData\Novora", [switch]$AllowInstallRecovery)
  $mutex = New-Object Threading.Mutex($false, 'Global\Novora.DatabaseMaintenance')
  $locked = $false
  try {
    try { $locked = $mutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $locked = $true }
    if (-not $locked) { throw '另一个安装、初始化、备份、恢复或更新操作正在执行，请稍后重试。' }
    Assert-NovoraUpdateReady $InstallRoot
    if (-not $AllowInstallRecovery) { Assert-NovoraInstallRecoveryReady $DataRoot }
    return $mutex
  } catch {
    if ($locked) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
    throw
  }
}

function Assert-NovoraInstallRecoveryReady {
  param([string]$DataRoot = "$env:ProgramData\Novora")
  $statePath = Join-Path $DataRoot 'config\windows-install-recovery.json'
  if (Test-Path -LiteralPath $statePath) {
    throw '上次完整安装尚未完成，请先使用匹配的 restore-install-services.ps1 恢复或完成清理，再重试。'
  }
}

function ConvertTo-NovoraNativeArgument([string]$Value) {
  # CommandLineToArgvW quoting, including quotes and trailing backslashes.
  return '"' + [regex]::Replace([regex]::Replace($Value, '(\\*)"', '$1$1\"'), '(\\+)$', '$1$1') + '"'
}

function Start-NovoraShellShortcut([string]$ShortcutPath) {
  # These scripts run elevated, but a long-lived UI must not inherit that token: the desktop
  # shell runs with the interactive user's standard token, so hand the launch over to it.
  $session = (Get-Process -Id $PID).SessionId
  if (-not (Get-Process -Name explorer -ErrorAction SilentlyContinue | Where-Object { $_.SessionId -eq $session })) { return $false }
  Start-Process -FilePath "$env:SystemRoot\explorer.exe" -ArgumentList (ConvertTo-NovoraNativeArgument $ShortcutPath) | Out-Null
  return $true
}

function Start-NovoraUserInterface {
  param([Parameter(Mandatory = $true)][string]$Target, [string]$Arguments = '', [Parameter(Mandatory = $true)][string]$WorkingDirectory)
  # explorer resolves a shortcut but ignores arguments appended after the target path, so the
  # handoff carries them in a fixed per-entry-point shortcut under the user's temp directory.
  $tag = ($Arguments -replace '[^A-Za-z0-9._-]', '') -replace '^-+', ''
  if (-not $tag) { $tag = 'launch' }
  $shortcutPath = Join-Path ([IO.Path]::GetTempPath()) ("Novora-$tag.lnk")
  $shell = New-Object -ComObject WScript.Shell
  $shortcut = $shell.CreateShortcut($shortcutPath)
  $shortcut.TargetPath = $Target
  $shortcut.Arguments = $Arguments
  $shortcut.WorkingDirectory = $WorkingDirectory
  $shortcut.Save()
  [Runtime.InteropServices.Marshal]::ReleaseComObject($shortcut) | Out-Null
  [Runtime.InteropServices.Marshal]::ReleaseComObject($shell) | Out-Null
  return Start-NovoraShellShortcut $shortcutPath
}

function Read-NovoraNativeOutput {
  param([Parameter(Mandatory = $true)][string]$Path)
  $bytes = [IO.File]::ReadAllBytes($Path)
  if ($bytes.Length -eq 0) { return '' }
  if ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF) {
    return [Text.Encoding]::UTF8.GetString($bytes, 3, $bytes.Length - 3)
  }
  if ($bytes.Length -ge 2 -and $bytes[0] -eq 0xFF -and $bytes[1] -eq 0xFE) {
    return [Text.Encoding]::Unicode.GetString($bytes, 2, $bytes.Length - 2)
  }
  if ($bytes.Length -ge 2 -and $bytes[0] -eq 0xFE -and $bytes[1] -eq 0xFF) {
    return [Text.Encoding]::BigEndianUnicode.GetString($bytes, 2, $bytes.Length - 2)
  }
  # BOM-less UTF-16: alternating NUL bytes are the reliable signal.
  if ($bytes.Length -ge 4 -and $bytes[1] -eq 0 -and $bytes[3] -eq 0 -and $bytes[0] -ne 0) {
    return [Text.Encoding]::Unicode.GetString($bytes)
  }
  if ($bytes.Length -ge 4 -and $bytes[0] -eq 0 -and $bytes[2] -eq 0 -and $bytes[1] -ne 0) {
    return [Text.Encoding]::BigEndianUnicode.GetString($bytes)
  }
  try {
    return [Text.UTF8Encoding]::new($false, $true).GetString($bytes)
  } catch [System.Text.DecoderFallbackException] {
    # Native Windows tools (initdb, psql, pg_dump, sc) write the console code page,
    # e.g. CP936 on zh-CN. UTF-8 tools decode above; everything else falls back here.
    $codePage = [Globalization.CultureInfo]::CurrentCulture.TextInfo.OEMCodePage
    try { return [Text.Encoding]::GetEncoding($codePage).GetString($bytes) }
    catch { return [Text.Encoding]::GetEncoding(0).GetString($bytes) }
  }
}

function Invoke-NovoraNative {
  param([string]$FilePath, [string[]]$Arguments, [ValidateRange(1,3600)][int]$TimeoutSeconds = 60)
  $directory = Join-Path ([IO.Path]::GetTempPath()) ('novora-command-' + [Guid]::NewGuid().ToString('N'))
  New-Item -ItemType Directory -Path $directory | Out-Null
  $stdout = Join-Path $directory 'stdout.log'
  $stderr = Join-Path $directory 'stderr.log'
  $child = $null
  $watch = [Diagnostics.Stopwatch]::StartNew()
  $progressFile = $null
  $fileArgumentIndex = [Array]::IndexOf($Arguments, '--file')
  if ($fileArgumentIndex -ge 0 -and $fileArgumentIndex + 1 -lt $Arguments.Count) { $progressFile = $Arguments[$fileArgumentIndex + 1] }
  try {
    $parameters = @{ FilePath = $FilePath; PassThru = $true; WindowStyle = 'Hidden'; RedirectStandardOutput = $stdout; RedirectStandardError = $stderr; ErrorAction = 'Stop' }
    if ($Arguments.Count -gt 0) { $parameters.ArgumentList = ($Arguments | ForEach-Object { ConvertTo-NovoraNativeArgument $_ }) -join ' ' }
    # File redirection avoids waiting forever on a pipe inherited by PostgreSQL.
    $child = Start-Process @parameters
    # Retain the process handle before short-lived commands can exit (PS 5.1).
    $processHandle = $child.Handle
    while (-not $child.WaitForExit(500)) {
      if ($watch.Elapsed.TotalSeconds -ge $TimeoutSeconds) {
        # Only terminate this invocation, never unrelated PostgreSQL processes.
        if (-not (Stop-NovoraProcessTree -ProcessId $child.Id)) { throw "命令 $([IO.Path]::GetFileName($FilePath)) 的整棵进程树未退出，维护锁保持占用。" }
        throw "命令 $([IO.Path]::GetFileName($FilePath)) 超过 $TimeoutSeconds 秒，已停止等待；请查看初始化日志和数据库日志。已有数据已保留。"
      }
      if ($progressFile) {
        $bytes = if (Test-Path -LiteralPath $progressFile -PathType Leaf) { (Get-Item -LiteralPath $progressFile).Length } else { 0 }
        Write-NovoraProgress -Stage $script:NovoraStage -Item $script:NovoraItem -ElapsedSeconds ([int]$watch.Elapsed.TotalSeconds) -TimeoutSeconds $TimeoutSeconds -BytesCurrent $bytes
      } else {
        Write-NovoraProgress -Stage $script:NovoraStage -Item $script:NovoraItem -ElapsedSeconds ([int]$watch.Elapsed.TotalSeconds) -TimeoutSeconds $TimeoutSeconds -Message ("等待 " + [IO.Path]::GetFileName($FilePath) + ' 返回')
      }
    }
    $child.Refresh()
    $output = Read-NovoraNativeOutput $stdout
    $errorOutput = Read-NovoraNativeOutput $stderr
    return @{ ExitCode = $child.ExitCode; Output = ($output + $errorOutput).TrimEnd() }
  } finally {
    if ($child) { $child.Dispose() }
    foreach ($path in @($stdout, $stderr)) { Remove-Item -LiteralPath $path -Force -ErrorAction SilentlyContinue }
    Remove-Item -LiteralPath $directory -ErrorAction SilentlyContinue
  }
}

function Request-NovoraService {
  param([string]$Name, [ValidateSet('start','stop')][string]$Action)
  # sc requests the transition without PowerShell's unbounded pending-state wait.
  $result = Invoke-NovoraNative "$env:SystemRoot\System32\sc.exe" @($Action, $Name)
  $alreadyInState = ($Action -eq 'start' -and $result.ExitCode -eq 1056) -or ($Action -eq 'stop' -and $result.ExitCode -eq 1062)
  if ($result.ExitCode -ne 0 -and -not $alreadyInState) { throw "$Name 无法执行 $Action（Windows 错误 $($result.ExitCode)）。请查看系统服务事件及 Novora 日志。" }
}

function Invoke-NovoraPowerShellScript {
  param([Parameter(Mandatory=$true)][string]$FilePath, [string[]]$ScriptArguments = @(), [ValidateRange(60,7200)][int]$TimeoutSeconds = 1200)
  # Use the same CommandLineToArgvW quoting as native tools. Manual double quotes
  # break paths containing quotes, trailing backslashes, or other shell-looking text.
  $commandLine = '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File ' + (ConvertTo-NovoraNativeArgument $FilePath)
  foreach ($argument in $ScriptArguments) { $commandLine += ' ' + (ConvertTo-NovoraNativeArgument $argument) }
  $start = New-Object Diagnostics.ProcessStartInfo
  $start.FileName = "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe"
  $start.Arguments = $commandLine
  $start.UseShellExecute = $false
  $start.CreateNoWindow = $true
  $child = [Diagnostics.Process]::Start($start)
  if (-not $child) { throw "无法启动脚本：$FilePath" }
  $watch = [Diagnostics.Stopwatch]::StartNew()
  try {
    while (-not $child.WaitForExit(1000)) {
      if ($watch.Elapsed.TotalSeconds -ge $TimeoutSeconds) {
        if (-not (Stop-NovoraProcessTree -ProcessId $child.Id)) { throw "脚本 $FilePath 的整棵进程树未退出，维护锁保持占用。" }
        throw "脚本超过 $TimeoutSeconds 秒仍未完成，已停止等待：$FilePath"
      }
      # The child owns the shared progress snapshot. A parent heartbeat would
      # overwrite its current stage, deadline and measured file/byte progress.
    }
    if ($child.ExitCode -ne 0) {
      $detail = ''
      if ($env:NOVORA_PROGRESS_FILE -and (Test-Path -LiteralPath $env:NOVORA_PROGRESS_FILE)) {
        try {
          $snapshotFile = Get-Item -LiteralPath $env:NOVORA_PROGRESS_FILE
          if ($snapshotFile.Length -le 16384) {
            $snapshot = [IO.File]::ReadAllText($snapshotFile.FullName) | ConvertFrom-Json
            if ($snapshot.status -eq 'failed' -and $snapshot.message) { $detail = ': ' + (Protect-NovoraMessage ([string]$snapshot.message)) }
          }
        } catch { }
      }
      throw "脚本执行失败（退出码 $($child.ExitCode)）：$FilePath$detail"
    }
  } finally { $child.Dispose() }
}

function Invoke-NovoraPreInstallBackup {
  param([Parameter(Mandatory=$true)][string]$InstallRoot, [Parameter(Mandatory=$true)][string]$DataRoot)
  $cluster = Join-Path $DataRoot 'postgres-data'
  if (-not (Test-Path -LiteralPath (Join-Path $cluster 'PG_VERSION') -PathType Leaf)) { return }
  $backupScript = Join-Path $PSScriptRoot 'backup.ps1'
  if (-not (Test-Path -LiteralPath $backupScript -PathType Leaf)) { $backupScript = Join-Path $InstallRoot 'backup.ps1' }
  foreach ($required in @((Join-Path $DataRoot 'config\.env'), (Join-Path $DataRoot 'config\.db-password'), $backupScript)) {
    if (-not (Test-Path -LiteralPath $required -PathType Leaf)) { throw "已有数据库但缺少安装前保护备份所需文件：$required；未覆盖文件。" }
  }
  Write-NovoraProgress -Stage protection -Item '创建完整安装前数据库保护备份'
  $service = Get-Service -Name NovoraPostgreSQL -ErrorAction Stop
  if ($service.Status -notin @('Running', 'Stopped')) { throw 'PostgreSQL 正在切换状态，请稍后重试安装。' }
  $startedByUs = $service.Status -eq 'Stopped'
  try {
    if ($startedByUs) {
      # Compatibility with the old executable is required before temporarily starting it.
      $targetVersion = $script:NovoraPostgresVersion
      try { $script:NovoraPostgresVersion = ''; Assert-NovoraPostgresMajor $InstallRoot $DataRoot }
      finally { $script:NovoraPostgresVersion = $targetVersion }
      Request-NovoraService NovoraPostgreSQL start
      Wait-NovoraService NovoraPostgreSQL Running protection '等待 PostgreSQL 创建保护备份' 120 180
    }
    Invoke-NovoraPowerShellScript -FilePath $backupScript -ScriptArguments @(
      '-InstallRoot', $InstallRoot, '-DataRoot', $DataRoot, '-BackupRoot', (Join-Path $DataRoot 'backups'),
      '-Keep', '365', '-LockAlreadyHeld', '-Protection') -TimeoutSeconds 2200
  } finally {
    if ($startedByUs) {
      Request-NovoraService NovoraPostgreSQL stop
      Wait-NovoraService NovoraPostgreSQL Stopped protection '恢复 PostgreSQL 原停止状态' 120
    }
  }
}

function Assert-NovoraPostgresMajor {
  param([Parameter(Mandatory=$true)][string]$InstallRoot, [Parameter(Mandatory=$true)][string]$DataRoot)
  $pgVersionPath = Join-Path $DataRoot 'postgres-data\PG_VERSION'
  if (-not (Test-Path -LiteralPath $pgVersionPath -PathType Leaf)) { return }
  $dataMajor = ([IO.File]::ReadAllText($pgVersionPath)).Trim()
  if ($dataMajor -notmatch '^\d+$') { throw "无法识别 PostgreSQL 数据目录主版本：$dataMajor；数据已保留。" }
  $targetVersion = $script:NovoraPostgresVersion
  if ($targetVersion -notmatch '^(\d+)\.\d+(?:\.\d+)?$') {
    $postgres = Join-Path (Get-NovoraPostgresRoot $InstallRoot) 'bin\postgres.exe'
    if (-not (Test-Path -LiteralPath $postgres -PathType Leaf)) { throw "缺少 PostgreSQL 主程序，无法确认数据目录兼容性；数据已保留。" }
    $version = Invoke-NovoraNative $postgres @('--version')
    if ($version.ExitCode -ne 0) { throw '无法读取随包 PostgreSQL 主版本；数据已保留。' }
    $targetMajor = Get-NovoraPostgresMajorFromVersionOutput $version.Output
    if (-not $targetMajor) { throw '无法读取随包 PostgreSQL 主版本；数据已保留。' }
  } else { $targetMajor = $Matches[1] }
  if ($targetMajor -ne $dataMajor) { throw "PostgreSQL 主版本不兼容：数据目录为 $dataMajor，安装包为 $targetMajor。请先执行数据库迁移或恢复备份；旧数据已保留。" }
}

function Get-NovoraPostgresMajorFromVersionOutput([string]$Output) {
  if ($Output -match '(?i)PostgreSQL\)?\s+(\d+)') { return $Matches[1] }
  return ''
}

function Write-NovoraServiceWaitLog([string]$Message) {
  $path = if ($script:NovoraMaintenanceLogPath) { $script:NovoraMaintenanceLogPath } else { Join-Path $env:ProgramData 'Novora\logs\maintenance.log' }
  try {
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $path) | Out-Null
    [IO.File]::AppendAllText($path, "$(Get-Date -Format o) $Message`r`n", (New-Object Text.UTF8Encoding($false)))
  } catch { Write-Verbose '无法写入服务等待诊断日志。' }
}

function Test-NovoraPostgresQuiescent($Registration) {
  if (-not $Registration) { return $false }
  $path = [regex]::Match([string]$Registration.PathName, '^\s*(?:"([^"]+)"|(\S+))')
  if (-not $path.Success) { return $false }
  $executable = if ($path.Groups[1].Success) { $path.Groups[1].Value } else { $path.Groups[2].Value }
  $binPrefix = [IO.Path]::GetFullPath((Split-Path -Parent $executable)).TrimEnd('\') + '\'
  try {
    $owned = @(Get-CimInstance Win32_Process -ErrorAction Stop | Where-Object {
      $_.ExecutablePath -and
        [IO.Path]::GetFullPath([string]$_.ExecutablePath).StartsWith($binPrefix, [StringComparison]::OrdinalIgnoreCase) -and
        ([IO.Path]::GetFileName([string]$_.ExecutablePath) -in @('postgres.exe', 'pg_ctl.exe'))
    })
  } catch {
    Write-NovoraServiceWaitLog "Could not verify NovoraPostgreSQL owned processes: $($_.Exception.Message)"
    return $false
  }
  $data = [regex]::Match([string]$Registration.PathName, '(?i)(?:^|\s)-D\s+(?:"([^"]+)"|(\S+))')
  if (-not $data.Success) { return $false }
  $pidPath = if ($data.Success) {
    $directory = if ($data.Groups[1].Success) { $data.Groups[1].Value } else { $data.Groups[2].Value }
    Join-Path $directory 'postmaster.pid'
  }
  $pidFile = $pidPath -and (Test-Path -LiteralPath $pidPath -PathType Leaf)
  if ($owned.Count -gt 0 -or $pidFile) {
    $details = "owned processes=$($owned.Count), postmaster.pid=$pidFile"
    Write-NovoraServiceWaitLog "NovoraPostgreSQL reports stopped but is not quiescent: $details"
    return $false
  }
  return $true
}

function Wait-NovoraService {
  param([string]$Name, [string]$State, [string]$Stage, [string]$Item,
    [ValidateRange(1,240)][int]$TimeoutSeconds = 45, [ValidateRange(1,240)][int]$MaxTimeoutSeconds = 180)
  if ($MaxTimeoutSeconds -lt $TimeoutSeconds) { $MaxTimeoutSeconds = $TimeoutSeconds }
  $watch = [Diagnostics.Stopwatch]::StartNew()
  $lastStatus = ''; $lastCheckpoint = -1; $deadline = [double]$TimeoutSeconds; $lastDetail = 'SCM 未返回服务状态'
  $lastLoggedCheckpoint = -1
  do {
    $registration = Get-CimInstance Win32_Service -Filter "Name='$Name'" -ErrorAction SilentlyContinue
    if ($registration) {
      $lastStatus = [string]$registration.State
      $checkpoint = [int]$registration.CheckPoint
      $waitHint = [Math]::Max(0, [int]$registration.WaitHint)
      $lastDetail = "SCM=$lastStatus, PID=$($registration.ProcessId), CheckPoint=$checkpoint, WaitHint=$waitHint, ExitCode=$($registration.ExitCode)"
      if ($lastStatus -in @('Start Pending','Stop Pending','StartPending','StopPending')) {
        if ($checkpoint -gt $lastCheckpoint) {
          $windowSeconds = [Math]::Max(2, [Math]::Min(45, [Math]::Ceiling($waitHint / 1000.0 * 1.5)))
          $deadline = [Math]::Min($MaxTimeoutSeconds, [Math]::Max($deadline, $watch.Elapsed.TotalSeconds + $windowSeconds))
          $lastCheckpoint = $checkpoint
          if ($checkpoint -ne $lastLoggedCheckpoint) {
            Write-NovoraServiceWaitLog "$Name transition progress: $lastDetail; deadline=$([int]$deadline)s"
            $lastLoggedCheckpoint = $checkpoint
          }
        }
      }
    } else {
      $service = Get-Service -Name $Name -ErrorAction Stop
      if ($service.PSObject.Methods['Refresh']) { $service.Refresh() }
      $lastStatus = $service.Status.ToString()
      $lastDetail = "SCM=$lastStatus (Win32_Service details unavailable)"
    }
    $normalizedStatus = $lastStatus -replace '\s', ''
    $normalizedTarget = $State -replace '\s', ''
    Write-NovoraProgress -Stage $Stage -Item $Item -ElapsedSeconds ([int]$watch.Elapsed.TotalSeconds) -TimeoutSeconds $MaxTimeoutSeconds -Message ("$Name : $lastStatus") -CheckId ("$Name-$State") -CheckState $lastStatus
    if ($normalizedStatus -eq $normalizedTarget -and ($Name -ne 'NovoraPostgreSQL' -or $normalizedTarget -ne 'Stopped' -or (Test-NovoraPostgresQuiescent $registration))) {
      Write-NovoraServiceWaitLog "$Name reached $State after $([int]$watch.Elapsed.TotalSeconds)s; $lastDetail"
      Write-NovoraProgress -Stage $Stage -Item $Item -Status succeeded -ElapsedSeconds ([int]$watch.Elapsed.TotalSeconds) -TimeoutSeconds $MaxTimeoutSeconds -Message ("$Name : $lastStatus") -CheckId ("$Name-$State") -CheckState succeeded
      return
    }
    $elapsed = $watch.Elapsed.TotalSeconds
    if ($elapsed -ge $MaxTimeoutSeconds -or $elapsed -ge $deadline) { break }
    Start-Sleep -Milliseconds 500
  } while ($true)
  $detail = "$lastDetail; elapsed=$([int]$watch.Elapsed.TotalSeconds)s; max=$MaxTimeoutSeconds s"
  Write-NovoraServiceWaitLog "$Name wait failed for ${State}: $detail"
  throw "$Name 未能在等待期限内进入 $State 状态（$detail）。"
}

function Assert-NovoraProtectedInitializationPath {
  param([Parameter(Mandatory=$true)][string]$Path, [switch]$Ancestor, [switch]$AdminOnly)
  if ([IO.File]::GetAttributes($Path) -band [IO.FileAttributes]::ReparsePoint) { throw '初始化交接路径包含链接，拒绝继续。' }
  $acl = Get-Acl -LiteralPath $Path
  $sidType = [Security.Principal.SecurityIdentifier]
  $trusted = @('S-1-5-18', 'S-1-5-32-544')
  $rights = [Security.AccessControl.FileSystemRights]
  $mutate = [int][Security.AccessControl.FileSystemRights]'Delete,DeleteSubdirectoriesAndFiles,ChangePermissions,TakeOwnership' -bor 0x10000000
  if ($Ancestor) {
    $trusted += 'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464' # TrustedInstaller
  } elseif ($AdminOnly) {
    $mutate = -1
  } else {
    $mutate = $mutate -bor [int]$rights::Write -bor 0x40000000
  }
  $descriptor = [Security.AccessControl.RawSecurityDescriptor]::new($acl.GetSecurityDescriptorBinaryForm(), 0)
  $rules = $acl.GetAccessRules($true, $true, $sidType)
  if ($acl.GetOwner($sidType).Value -notin $trusted -or $null -eq $descriptor.DiscretionaryAcl -or
      $rules.Count -ne $descriptor.DiscretionaryAcl.Count -or ($AdminOnly -and -not $acl.AreAccessRulesProtected)) {
    throw '初始化交接路径不受系统或管理员控制。'
  }
  foreach ($rule in $rules) {
    if ($rule.AccessControlType -eq 'Allow' -and $rule.IdentityReference.Value -notin $trusted -and
        ($AdminOnly -or -not ($rule.PropagationFlags -band [Security.AccessControl.PropagationFlags]::InheritOnly)) -and
        ([int]$rule.FileSystemRights -band $mutate)) {
      throw '初始化交接路径可以被非管理员修改，拒绝继续。'
    }
  }
}

function Assert-NovoraPreparedInstallTarget {
  param([string]$InstallRoot, [string]$DataRoot, [string]$AttemptId, [string]$Version, [string]$BuildId, [string]$ManifestSha256)
  $target = [IO.File]::ReadAllText((Join-Path $DataRoot 'config\windows-install-target.json')) | ConvertFrom-Json
  $active = [IO.File]::ReadAllText((Join-Path $InstallRoot 'active-version.json')) | ConvertFrom-Json
  if ($BuildId -cnotmatch '^[0-9a-f]{12}$' -or $ManifestSha256 -cnotmatch '^[0-9a-f]{64}$' -or
      $target.schemaVersion -ne 1 -or $target.attemptId -cne $AttemptId -or $target.selfTestPassed -ne $true -or
      $target.targetVersion -cne $Version -or $target.targetBuildId -cne $BuildId -or
      -not (Test-NovoraActiveVersionPointer $active) -or $active.version -cne $Version -or
      $active.buildId -cne $BuildId -or $active.directory -cne $target.targetDirectory) {
    throw '通过自检的安装目标、已验证载荷和活动版本构建不一致，未提交。'
  }
}

function Assert-NovoraFreshInstallHandoff {
  param([string]$InstallRoot, [string]$DataRoot, [object]$Recovery, [object]$Pending)
  $install = [IO.Path]::GetFullPath($InstallRoot).TrimEnd('\')
  $data = [IO.Path]::GetFullPath($DataRoot).TrimEnd('\')
  $updates = Join-Path $data 'Updates'
  $attempt = [string]$Pending.pendingAttemptDirectory
  $attemptId = [Guid]::Empty
  if ($Recovery.keepNovoraRegistration -ne $true -or $Recovery.snapshotReady -ne $true -or
      $Recovery.preservePostgres -eq $true -or $Recovery.servicePathName -or $Recovery.activeVersionPointerExisted -eq $true -or
      $Recovery.serviceWasRunning -eq $true -or $Recovery.databaseWasRunning -eq $true -or
      -not [Guid]::TryParseExact([string]$Pending.attemptId, 'D', [ref]$attemptId) -or $attemptId -eq [Guid]::Empty -or
      $Recovery.attemptId -cne $Pending.attemptId -or $Recovery.targetVersion -cne $Pending.pendingVersion -or
      ([string]$Recovery.installRoot).TrimEnd('\') -ine $install -or $install -ine $Pending.pendingInstallRoot -or
      $data -ine $Pending.pendingDataRoot -or $Pending.pendingSilent -isnot [bool] -or -not $attempt -or
      $attempt -ine [IO.Path]::GetFullPath($attempt).TrimEnd('\') -or (Split-Path -Parent $attempt) -ine $updates -or
      (Split-Path -Leaf $attempt) -notmatch '^attempt-[A-Za-z0-9][A-Za-z0-9._-]*$') {
    throw '待初始化记录与本次首次安装的目录、版本或 attempt 不一致。'
  }
  # A protectable child is not enough if an ancestor can be replaced.
  for ($parent = [IO.DirectoryInfo]::new($data).Parent; $parent; $parent = $parent.Parent) {
    Assert-NovoraProtectedInitializationPath $parent.FullName -Ancestor
  }
  $config = Join-Path $data 'config'
  $updater = Join-Path $attempt 'updater'
  foreach ($path in @($data, $config,
      (Join-Path $config 'windows-install-recovery.json'), (Join-Path $config 'windows-install-state.json'),
      (Join-Path $config 'windows-install-target.json'), $updates, $attempt, $updater,
      (Join-Path $updater 'NovoraUpdater.exe'))) {
    Assert-NovoraProtectedInitializationPath $path
  }
  Assert-NovoraProtectedInitializationPath ($attempt + '-bundle') -AdminOnly
  Assert-NovoraPreparedInstallTarget $install $data $Pending.attemptId $Pending.pendingVersion $Pending.pendingBuildId $Pending.pendingManifestSha256
}

function Get-NovoraPendingInitialization {
  param([string]$InstallRoot, [string]$DataRoot)
  $recoveryPath = Join-Path $DataRoot 'config\windows-install-recovery.json'
  if (-not (Test-Path -LiteralPath $recoveryPath)) { return }
  if (-not (Test-Path -LiteralPath $recoveryPath -PathType Leaf)) { Assert-NovoraInstallRecoveryReady $DataRoot }
  $journal = [IO.File]::ReadAllText((Join-Path $DataRoot 'config\windows-install-state.json')) | ConvertFrom-Json
  if ($journal.phase -notin @('awaiting-initialization', 'initialization-health-starting', 'initialization-verified')) {
    Assert-NovoraInstallRecoveryReady $DataRoot
  }
  $recovery = [IO.File]::ReadAllText($recoveryPath) | ConvertFrom-Json
  Assert-NovoraFreshInstallHandoff $InstallRoot $DataRoot $recovery $journal
  return $journal
}

function New-NovoraInitializationHealthLease {
  param([Guid]$LeaseId)
  # initialize.ps1 runs under Windows PowerShell 5.1 (.NET Framework).
  # ReadPermissions lets ServiceHost check the event owner rather than trusting a name alone.
  $security = [Security.AccessControl.EventWaitHandleSecurity]::new()
  $security.SetOwner([Security.Principal.SecurityIdentifier]::new('S-1-5-32-544'))
  foreach ($sid in @('S-1-5-32-544', 'S-1-5-18', 'S-1-5-19')) {
    $access = if ($sid -eq 'S-1-5-19') { 'Synchronize,ReadPermissions' } else { 'FullControl' }
    $security.AddAccessRule([Security.AccessControl.EventWaitHandleAccessRule]::new(
      [Security.Principal.SecurityIdentifier]::new($sid), $access, 'Allow'))
  }
  $created = $false
  $lease = [Threading.EventWaitHandle]::new($false, 'ManualReset', ('Global\Novora.InitializationHealth-' + $LeaseId.ToString('D')), [ref]$created, $security)
  if (-not $created) { $lease.Dispose(); throw '本次首次安装的服务验证授权已被占用。' }
  return $lease
}

function Get-NovoraFullInstallServiceImagePath {
  param([string]$InstallRoot, [string]$DataRoot)
  $root = [IO.Path]::GetFullPath($InstallRoot).TrimEnd('\')
  $hostPath = Get-NovoraServiceHostPath $root
  return '"{0}" --app-root "{1}" --node-path "{2}" --env-file "{3}"' -f $hostPath, $root,
    (Join-Path $root 'runtime\node.exe'), (Join-Path ([IO.Path]::GetFullPath($DataRoot)) 'config\.env')
}

function Assert-NovoraFullInstallServiceRegistration {
  param([string]$InstallRoot, [string]$DataRoot)
  $expected = Get-NovoraFullInstallServiceImagePath $InstallRoot $DataRoot
  $registration = Get-CimInstance Win32_Service -Filter "Name='Novora'" -ErrorAction Stop
  if (-not $registration -or [string]$registration.PathName -ine $expected) { throw 'Novora 服务未指向本次激活的宿主及本机配置。' }
  if ($registration.StartMode -eq 'Disabled') { throw 'Novora 服务已禁用；未改变服务启动策略，不能提交完整安装。' }
}

function Assert-NovoraRunningFullInstallDatabase {
  param([string]$InstallRoot, [string]$DataRoot, [switch]$AllowLegacyPostgres)
  $database = Get-NovoraDatabaseSettings $InstallRoot $DataRoot
  if ((Get-Service -Name NovoraPostgreSQL -ErrorAction Stop).Status -ne 'Running') { throw 'NovoraPostgreSQL 未运行，不能提交完整安装。' }
  $legacy = Join-Path $InstallRoot 'postgres\bin\pg_ctl.exe'
  $alternate = if ($AllowLegacyPostgres -and (Test-Path -LiteralPath $legacy -PathType Leaf)) { @($legacy) } else { @() }
  Assert-NovoraServicePath NovoraPostgreSQL (Join-Path (Get-NovoraPostgresRoot $InstallRoot) 'bin\pg_ctl.exe') $database.DataDirectory -AlternateExecutables $alternate
  $previousPassword = $env:PGPASSWORD
  $previousTimeout = $env:PGCONNECT_TIMEOUT
  $previousOptions = $env:PGOPTIONS
  try {
    $env:PGPASSWORD = $database.Password
    $env:PGCONNECT_TIMEOUT = '3'
    $env:PGOPTIONS = '-c statement_timeout=5000 -c default_transaction_read_only=on'
    $identity = Invoke-NovoraNative $database.Psql @('-X', '-w', '-h', '127.0.0.1', '-p', "$($database.Port)", '-U', 'novora', '-d', 'novora', '-tAc',
      "SELECT current_user || '|' || current_database() || '|' || inet_server_port() || '|' || current_setting('data_directory')") -TimeoutSeconds 15
    $actual = $identity.Output.Trim() -split '\|', 4
    if ($identity.ExitCode -ne 0 -or $actual.Count -ne 4 -or $actual[0] -cne 'novora' -or $actual[1] -cne 'novora' -or
        $actual[2] -ne "$($database.Port)" -or [IO.Path]::GetFullPath($actual[3]).TrimEnd('\') -ine [IO.Path]::GetFullPath($database.DataDirectory).TrimEnd('\')) {
      throw '实际数据库的角色、名称、端口或数据目录不匹配，不能提交完整安装。'
    }
  } finally {
    $env:PGPASSWORD = $previousPassword
    $env:PGCONNECT_TIMEOUT = $previousTimeout
    $env:PGOPTIONS = $previousOptions
  }
}

function Get-NovoraDeferredInstallHealth {
  param([string]$InstallRoot, [string]$DataRoot)
  $path = Join-Path $DataRoot 'config\windows-install-state.json'
  if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { return }
  $state = [IO.File]::ReadAllText($path) | ConvertFrom-Json
  if ($state.phase -eq 'completed' -and $state.healthStatus -in @('deferred-initialization','deferred-stopped') -and
      [string]$state.committedInstallRoot -ieq [IO.Path]::GetFullPath($InstallRoot) -and
      $state.committedVersion -eq (Get-NovoraProductVersion $InstallRoot)) { return $state }
}

function Confirm-NovoraDeferredInstallHealth {
  param([string]$DataRoot, [object]$State, [int]$Port)
  Assert-NovoraHealthListener -Port $Port
  Update-NovoraInstallJournal -DataRoot $DataRoot -Phase 'completed' -AttemptId $State.attemptId -HealthStatus 'verified' | Out-Null
}

function Assert-NovoraHealthListener {
  param([int]$Port, [switch]$AllowNotReady)
  $registration = Get-CimInstance Win32_Service -Filter "Name='Novora'" -ErrorAction Stop
  if (-not $registration -or $registration.State -ne 'Running' -or [int]$registration.ProcessId -le 0) {
    if ($AllowNotReady) { return $false }
    throw 'Novora 服务未运行，不能确认健康响应归属。'
  }
  $processIds = @(Get-NovoraProcessTreeIds -RootProcessId ([int]$registration.ProcessId))
  $listeners = @(Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue |
    Where-Object LocalAddress -in @('127.0.0.1','0.0.0.0','::','::ffff:127.0.0.1'))
  if (-not $listeners.Count -and $AllowNotReady) { return $false }
  if (-not $listeners.Count -or @($listeners | Where-Object OwningProcess -notin $processIds).Count) {
    throw '健康端口的监听进程不属于当前 Novora 服务。'
  }
  if ($AllowNotReady) { return $true }
}

function Wait-NovoraHealth {
  param([int]$Port, [int]$TimeoutSeconds = 90, [string]$ExpectedVersion, [switch]$RequireOwnedListener)
  $watch = [Diagnostics.Stopwatch]::StartNew()
  $script:NovoraHealthWatch = $watch
  $script:NovoraHealthRemainingSeconds = $TimeoutSeconds
  $attempt = 0
  $lastResponse = '尚未收到健康检查响应'
  do {
    $attempt++
    $remainingOverall = [Math]::Max(0, $TimeoutSeconds - [int]$watch.Elapsed.TotalSeconds)
    Write-NovoraProgress -Stage 'health' -Item '等待 Novora HTTP 健康检查' -ElapsedSeconds ([int]$watch.Elapsed.TotalSeconds) -TimeoutSeconds $TimeoutSeconds -HealthAttempt $attempt -HealthRemainingSeconds $remainingOverall -LastResponse $lastResponse
    if ($RequireOwnedListener -and -not (Assert-NovoraHealthListener -Port $Port -AllowNotReady)) {
      $lastResponse = 'Novora 服务尚未监听目标端口'
      Start-Sleep -Milliseconds 500
      continue
    }
    try {
      $remaining = [Math]::Max(1, [Math]::Min(3, [Math]::Ceiling($TimeoutSeconds - $watch.Elapsed.TotalSeconds)))
      $request = @{ Uri = "http://127.0.0.1:$Port/api/health"; TimeoutSec = $remaining }
      if ($RequireOwnedListener) { $request.MaximumRedirection = 0 }
      $health = Invoke-RestMethod @request
      if ($RequireOwnedListener) { Assert-NovoraHealthListener -Port $Port }
      if ($health.ok -is [bool] -and $health.ok) {
        $actualVersion = [string]$health.version
        if ($ExpectedVersion -and $actualVersion -cne $ExpectedVersion) {
          $reportedVersion = if ($actualVersion) { $actualVersion } else { '未报告' }
          $lastResponse = "服务版本不匹配：期望 $ExpectedVersion，实际 $reportedVersion"
        } else {
          $lastResponse = if ($ExpectedVersion) { "HTTP 健康检查通过（版本 $actualVersion）" } else { 'HTTP 健康检查通过' }
          Write-NovoraProgress -Stage 'health' -Item 'Novora HTTP 健康检查通过' -Status succeeded -CheckId http-health -CheckState succeeded -ElapsedSeconds ([int]$watch.Elapsed.TotalSeconds) -TimeoutSeconds $TimeoutSeconds -HealthAttempt $attempt -HealthRemainingSeconds $remainingOverall -LastResponse $lastResponse
          return
        }
      } else { $lastResponse = '服务已响应，但健康状态未通过' }
    } catch { $lastResponse = '尚无有效响应：' + $_.Exception.GetType().Name }
    Start-Sleep -Milliseconds 500
  } while ($watch.Elapsed.TotalSeconds -lt $TimeoutSeconds)
  throw "Novora HTTP 健康检查未能在 $TimeoutSeconds 秒内通过（尝试 $attempt 次；最后响应：$lastResponse），请查看业务服务日志。"
}


function Get-NovoraDatabaseSettings {
  param([string]$InstallRoot, [string]$DataRoot)
  $envPath = Join-Path $DataRoot 'config\.env'
  $passwordPath = Join-Path $DataRoot 'config\.db-password'
  $psql = Join-Path (Get-NovoraPostgresRoot $InstallRoot) 'bin\psql.exe'
  foreach ($required in @($envPath, $passwordPath, $psql)) {
    if (-not (Test-Path -LiteralPath $required -PathType Leaf)) { throw "缺少初始化数据库所需文件：$required" }
  }
  $lines = @([IO.File]::ReadAllLines($envPath) | Where-Object { $_ -match '^\s*DATABASE_URL\s*=' })
  if ($lines.Count -ne 1) { throw '数据库连接配置缺失或重复，尚未启动服务。' }
  $value = ($lines[0] -split '=', 2)[1].Trim().Trim('"', "'")
  $uri = $null
  if (-not [Uri]::TryCreate($value, [UriKind]::Absolute, [ref]$uri) -or
      $uri.Scheme -notin @('postgres', 'postgresql') -or
      $uri.Host -notin @('127.0.0.1', 'localhost') -or
      $uri.Port -lt 1 -or $uri.Port -gt 65535 -or $uri.Port -eq 5432 -or
      $uri.AbsolutePath -cne '/novora' -or $uri.Query -or $uri.Fragment) {
    throw '初始化只管理本机 Novora 独立数据库（非 5432）；连接配置不匹配，尚未启动服务。'
  }
  $credentials = $uri.UserInfo -split ':', 2
  $password = [IO.File]::ReadAllText($passwordPath).Trim()
  if ($credentials.Count -ne 2 -or [Uri]::UnescapeDataString($credentials[0]) -cne 'novora' -or
      [string]::IsNullOrWhiteSpace($password) -or [Uri]::UnescapeDataString($credentials[1]) -cne $password) {
    throw '数据库角色或密码文件与连接配置不匹配，尚未启动服务。'
  }
  return @{ Port = $uri.Port; Password = $password; Psql = $psql; DataDirectory = (Join-Path $DataRoot 'postgres-data') }
}

function Assert-NovoraBackupDatabase {
  param([string]$InstallRoot, [string]$DataRoot, [string]$BackupRoot)
  # Backup/restore callers reach this check while holding the maintenance mutex.
  Assert-NovoraUninstallReady
  $database = Get-NovoraDatabaseSettings $InstallRoot $DataRoot
  if (Get-Service -Name Novora -ErrorAction SilentlyContinue) { Get-NovoraServiceHostPath $InstallRoot -Registered | Out-Null }
  Assert-NovoraServicePath NovoraPostgreSQL (Join-Path (Get-NovoraPostgresRoot $InstallRoot) 'bin\pg_ctl.exe') $database.DataDirectory
  $previousPassword = $env:PGPASSWORD
  $previousTimeout = $env:PGCONNECT_TIMEOUT
  try {
    $env:PGPASSWORD = $database.Password
    $env:PGCONNECT_TIMEOUT = '3'
    $identity = Invoke-NovoraNative $database.Psql @('-X', '-w', '-h', '127.0.0.1', '-p', "$($database.Port)", '-U', 'novora', '-d', 'novora', '-tAc', "SELECT current_user || '|' || inet_server_port() || '|' || current_setting('data_directory') || '|' || pg_database_size(current_database())") -TimeoutSeconds 15
    if ($identity.ExitCode -ne 0) { throw '无法连接 Novora 数据库进行备份身份检查，请确认数据库服务正在运行。' }
    $actual = $identity.Output.Trim() -split '\|', 4
    if ($actual.Count -ne 4 -or $actual[0] -cne 'novora' -or $actual[1] -ne "$($database.Port)" -or
        -not [IO.Path]::GetFullPath($actual[2]).TrimEnd('\').Equals([IO.Path]::GetFullPath($database.DataDirectory).TrimEnd('\'), [StringComparison]::OrdinalIgnoreCase)) {
      throw '实际数据库身份或数据目录不匹配，未执行备份或恢复。'
    }
    $drive = New-Object IO.DriveInfo([IO.Path]::GetPathRoot([IO.Path]::GetFullPath($BackupRoot)))
    if ($drive.AvailableFreeSpace -lt ([long]$actual[3] * 1.2 + 64MB)) { throw '备份盘剩余空间不足，未执行备份或恢复。' }
  } finally { $env:PGPASSWORD = $previousPassword; $env:PGCONNECT_TIMEOUT = $previousTimeout }
  return $database
}

function Start-NovoraInitializedServices {
  param([string]$InstallRoot, [string]$DataRoot, [int]$Port, [string]$ExpectedVersion, [switch]$RequireOwnedListener)
  # The caller holds the maintenance lock throughout settings and verification.
  Write-NovoraProgress -Stage database -Item '检查独立数据库连接配置'
  $database = Get-NovoraDatabaseSettings $InstallRoot $DataRoot
  Get-NovoraServiceHostPath $InstallRoot -Registered | Out-Null
  Assert-NovoraServicePath NovoraPostgreSQL (Join-Path (Get-NovoraPostgresRoot $InstallRoot) 'bin\pg_ctl.exe') $database.DataDirectory
  $previousPassword = $env:PGPASSWORD
  $previousTimeout = $env:PGCONNECT_TIMEOUT
  $previousOptions = $env:PGOPTIONS
  try {
    $env:PGPASSWORD = $database.Password
    $env:PGCONNECT_TIMEOUT = '2'
    $env:PGOPTIONS = '-c statement_timeout=30000 -c lock_timeout=10000'
    Write-NovoraProgress -Stage database -Item '通过 Windows 服务账户启动 PostgreSQL'
    $service = Get-Service -Name NovoraPostgreSQL -ErrorAction Stop
    if ($service.Status -eq 'StopPending') { Wait-NovoraService NovoraPostgreSQL Stopped database '等待 PostgreSQL 停止完成' 120 180; $service = Get-Service -Name NovoraPostgreSQL -ErrorAction Stop }
    if ($service.Status -ne 'Running' -and $service.Status -ne 'StartPending') { Request-NovoraService NovoraPostgreSQL start }
    Wait-NovoraService NovoraPostgreSQL Running database '等待 PostgreSQL 服务启动' 120 180
    $common = @('-X', '-w', '-v', 'ON_ERROR_STOP=1', '-h', '127.0.0.1', '-p', "$($database.Port)", '-U', 'novora')
    $watch = [Diagnostics.Stopwatch]::StartNew()
    do {
      Write-NovoraProgress -Stage database -Item '等待 PostgreSQL 接受实际 SQL 连接' -ElapsedSeconds ([int]$watch.Elapsed.TotalSeconds) -TimeoutSeconds 30
      $probe = Invoke-NovoraNative $database.Psql ($common + @('-d', 'postgres', '-tAc', 'SELECT 1'))
      if ($probe.ExitCode -eq 0 -and $probe.Output.Trim() -eq '1') { break }
      Start-Sleep -Milliseconds 500
    } while ($watch.Elapsed.TotalSeconds -lt 30)
    if ($probe.ExitCode -ne 0 -or $probe.Output.Trim() -ne '1') {
      $detail = Protect-NovoraMessage ($probe.Output.Replace($database.Password, '[凭据已隐藏]'))
      throw "PostgreSQL 在 30 秒内未接受 SQL 连接（退出码 $($probe.ExitCode)）：$detail"
    }
    Write-NovoraProgress -Stage database -Item '校验实际数据库端口、角色和数据目录'
    $identity = Invoke-NovoraNative $database.Psql ($common + @('-d', 'postgres', '-tAc', "SELECT current_user || '|' || inet_server_port() || '|' || current_setting('data_directory')"))
    if ($identity.ExitCode -ne 0) {
      $detail = Protect-NovoraMessage ($identity.Output.Replace($database.Password, '[凭据已隐藏]'))
      throw "数据库身份检查失败（退出码 $($identity.ExitCode)）：$detail"
    }
    $actual = $identity.Output.Trim() -split '\|', 3
    if ($actual.Count -ne 3 -or $actual[0] -cne 'novora' -or $actual[1] -ne "$($database.Port)" -or
        -not [IO.Path]::GetFullPath($actual[2]).TrimEnd('\').Equals([IO.Path]::GetFullPath($database.DataDirectory).TrimEnd('\'), [StringComparison]::OrdinalIgnoreCase)) {
      throw '实际连接的数据库角色、端口或数据目录与 Novora 注册信息不一致，未创建数据库或启动业务。'
    }
    Write-NovoraProgress -Stage database -Item '检查并准备 Novora 数据库'
    $exists = Invoke-NovoraNative $database.Psql ($common + @('-d', 'postgres', '-tAc', "SELECT 1 FROM pg_database WHERE datname = 'novora'"))
    if ($exists.ExitCode -ne 0) {
      $detail = Protect-NovoraMessage ($exists.Output.Replace($database.Password, '[凭据已隐藏]'))
      throw "数据库检查失败（退出码 $($exists.ExitCode)）：$detail"
    }
    if ($exists.Output.Trim() -ne '1') {
      $created = Invoke-NovoraNative $database.Psql ($common + @('-d', 'postgres', '-c', 'CREATE DATABASE novora'))
      if ($created.ExitCode -ne 0) {
        $detail = Protect-NovoraMessage ($created.Output.Replace($database.Password, '[凭据已隐藏]'))
        throw "创建 Novora 数据库失败（退出码 $($created.ExitCode)）：$detail"
      }
    }
    $verified = Invoke-NovoraNative $database.Psql ($common + @('-d', 'novora', '-tAc', 'SELECT 1'))
    if ($verified.ExitCode -ne 0 -or $verified.Output.Trim() -ne '1') {
      $detail = Protect-NovoraMessage ($verified.Output.Replace($database.Password, '[凭据已隐藏]'))
      throw "Novora 数据库连接验证失败（退出码 $($verified.ExitCode)）：$detail"
    }
    Write-NovoraProgress -Stage database -Item '数据库连接与身份验证通过' -Status succeeded -CheckId database-connection -CheckState succeeded
  } finally {
    $env:PGPASSWORD = $previousPassword
    $env:PGCONNECT_TIMEOUT = $previousTimeout
    $env:PGOPTIONS = $previousOptions
  }
  Write-NovoraProgress -Stage service -Item '启动 Novora 业务服务'
  $service = Get-Service -Name Novora -ErrorAction Stop
  if ($service.Status -eq 'StopPending') { Wait-NovoraService Novora Stopped service '等待业务服务停止完成' 60 180; $service = Get-Service -Name Novora -ErrorAction Stop }
  if ($service.Status -ne 'Running' -and $service.Status -ne 'StartPending') { Request-NovoraService Novora start }
  Wait-NovoraService Novora Running service '等待 Novora 业务服务运行' 60 180
  $healthArgs = @{ Port = $Port; TimeoutSeconds = 90; ExpectedVersion = $ExpectedVersion }
  if ($RequireOwnedListener) { $healthArgs.RequireOwnedListener = $true }
  Wait-NovoraHealth @healthArgs
}

function Get-NovoraClientRoot([string]$InstallRoot) {
  $root = [IO.Path]::GetFullPath($InstallRoot)
  $pointer = Join-Path $root 'active-version.json'
  if (-not (Test-Path -LiteralPath $pointer -PathType Leaf)) { return $root }
  $active = [IO.File]::ReadAllText($pointer) | ConvertFrom-Json
  if (-not (Test-NovoraActiveVersionPointer $active)) { throw '活动版本指针无效。' }
  $relative = if ($active.PSObject.Properties['clientDirectory'] -and $null -ne $active.clientDirectory) { [string]$active.clientDirectory } else { '' }
  if ($relative) {
    if ($relative -ne '.' -and $relative -cnotmatch '^versions/[A-Za-z0-9][A-Za-z0-9._-]*(/desktop)?$') { throw '客户端版本目录无效。' }
    return [IO.Path]::GetFullPath((Join-Path $root $relative))
  }
  $desktop = Join-Path $root (([string]$active.directory) + '/desktop')
  if ($active.directory -ne '.' -and (Test-Path -LiteralPath $desktop -PathType Container)) { return $desktop }
  return $root
}
