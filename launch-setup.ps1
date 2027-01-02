[CmdletBinding()]
param(
  [Parameter(Mandatory = $true)][string]$InstallRoot,
  [Parameter(Mandatory = $true)][string]$AttemptRoot,
  [Parameter(Mandatory = $true)][string]$DataRoot,
  [Parameter(Mandatory = $true)][string]$Version,
  [Parameter(Mandatory = $true)][ValidateSet('fresh', 'existing')][string]$InstallKind,
  [Parameter(Mandatory = $true)][ValidateSet('Setup', 'Resume', 'Repair')][string]$Mode,
  [Parameter(Mandatory = $true)][ValidatePattern('^[a-fA-F0-9]{64}$')][string]$ExpectedManifestSha256,
  [switch]$Silent,
  [long]$SetupWindowHandle = 0,
  [switch]$ContinueTransaction
)
$ErrorActionPreference = 'Stop'

$script:InstallTracePath = Join-Path $DataRoot 'logs\installer-handoff.log'
function Write-InstallTrace([string]$Message) {
  try {
    $directory = Split-Path -Parent $script:InstallTracePath
    New-Item -ItemType Directory -Force -Path $directory | Out-Null
    if ((Test-Path -LiteralPath $script:InstallTracePath -PathType Leaf) -and (Get-Item -LiteralPath $script:InstallTracePath).Length -gt 2MB) {
      $archive = $script:InstallTracePath + '.1'
      if (Test-Path -LiteralPath $archive) { Remove-Item -LiteralPath $archive -Force }
      Move-Item -LiteralPath $script:InstallTracePath -Destination $archive -Force
    }
    $safe = [regex]::Replace($Message, '(?i)postgres(?:ql)?://[^\s]+', '[database uri redacted]')
    $safe = [regex]::Replace($safe, '(?i)(password|passwd|pwd|token|secret|api[_-]?key|connection[_ -]?string)(\s*[:=]\s*)[^\s;]+', '$1$2[redacted]')
    [IO.File]::AppendAllText($script:InstallTracePath, ('{0:o} pid={1} {2}{3}' -f [DateTimeOffset]::Now, $PID, $safe, [Environment]::NewLine), (New-Object Text.UTF8Encoding($false)))
  } catch { }
}
$script:InstallPhase = 'startup'
$script:InstallParentPid = 0
try { $script:InstallParentPid = [int](Get-CimInstance Win32_Process -Filter "ProcessId=$PID" -ErrorAction Stop).ParentProcessId } catch { }

function Quote-WindowsArgument([string]$Value) {
  $builder = New-Object Text.StringBuilder
  [void]$builder.Append('"')
  $slashes = 0
  foreach ($character in $Value.ToCharArray()) {
    if ($character -eq '\') { $slashes++; continue }
    if ($character -eq '"') {
      [void]$builder.Append('\' * (2 * $slashes + 1))
      [void]$builder.Append('"')
    } else {
      [void]$builder.Append('\' * $slashes)
      [void]$builder.Append($character)
    }
    $slashes = 0
  }
  [void]$builder.Append('\' * (2 * $slashes))
  [void]$builder.Append('"')
  return $builder.ToString()
}

function Show-InstallError([string]$Message) {
  if (-not $Silent) {
    Add-Type -AssemblyName PresentationFramework
    [System.Windows.MessageBox]::Show($Message, 'Novora 安装未完成', 'OK', 'Error') | Out-Null
  }
}

# A process start does not mean its WPF window has rendered. Keep Inno visible
# until the current updater explicitly acknowledges ContentRendered.
function Wait-InstallWindowReady([Diagnostics.Process]$Process, [Threading.EventWaitHandle]$Ready, [int]$TimeoutMilliseconds = 30000) {
  $clock = [Diagnostics.Stopwatch]::StartNew()
  while (-not $Process.HasExited -and $clock.ElapsedMilliseconds -lt $TimeoutMilliseconds) {
    if ($Ready.WaitOne(100)) {
      if ($Process.HasExited) { break }
      Write-InstallTrace ('event=window-ready pid={0} elapsedMs={1}' -f $Process.Id,$clock.ElapsedMilliseconds)
      return $true
    }
  }
  Write-InstallTrace ('event=window-not-ready pid={0} exited={1} elapsedMs={2}; Inno remains visible' -f $Process.Id,$Process.HasExited,$clock.ElapsedMilliseconds)
  return $false
}

# A timeout detaches Setup; the independent continuation still owns result
# validation, desktop-session client launch and finalization.
function Wait-SetupContinuation([Diagnostics.Process]$Process, [int]$TimeoutMilliseconds = 7200000) {
  if ($Process.WaitForExit($TimeoutMilliseconds)) { return $Process.ExitCode }
  Write-InstallTrace ('event=setup-wait-timeout pid={0}; background handoff continues; attempt retained' -f $Process.Id)
  return 11
}

function Wait-InstallObservers([string]$AttemptId) {
  $observerLock = $null
  try {
    try { $observerLock = [Threading.Mutex]::OpenExisting('Local\Novora.FullInstallObserver.' + $AttemptId) }
    catch [Threading.WaitHandleCannotBeOpenedException] { return }
    try { [void]$observerLock.WaitOne() }
    catch [Threading.AbandonedMutexException] { } # Crashed UI never owns the transaction.
    $observerLock.ReleaseMutex()
  } finally { if ($observerLock) { $observerLock.Dispose() } }
}

function Write-ProtectedHandoffFile([string]$Path, [string]$Content, [switch]$Replace) {
  $bytes = [Text.Encoding]::UTF8.GetBytes($Content)
  $security = New-Object Security.AccessControl.FileSecurity
  $security.SetAccessRuleProtection($true, $false)
  $admins = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
  $security.SetOwner($admins)
  foreach ($sid in @($admins, [Security.Principal.SecurityIdentifier]::new('S-1-5-18'))) {
    $security.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid, 'FullControl', 'Allow'))
  }
  $temporary = Join-Path (Split-Path -Parent $Path) ('handoff-' + [Guid]::NewGuid().ToString('N') + '.tmp')
  try {
    $stream = [IO.FileStream]::new($temporary, 'CreateNew', 'Write', 'None', 4096, 'None', $security)
    try { $stream.Write($bytes, 0, $bytes.Length); $stream.Flush($true) }
    finally { $stream.Dispose() }
    if ($Replace -and [IO.File]::Exists($Path)) { [IO.File]::Replace($temporary, $Path, [NullString]::Value) }
    else { [IO.File]::Move($temporary, $Path) }
  } finally {
    if ([IO.File]::Exists($temporary)) { [IO.File]::Delete($temporary) }
  }
}

function Write-LocalInstallHandoff {
  param([string]$BundlePath, [string]$InstallPath, [string]$DataPath, [string]$AttemptPath)
  $manifestPath = Join-Path $AttemptPath 'payload-hashes.json'
  $manifestFile = Get-Item -LiteralPath $manifestPath
  if ($manifestFile.PSIsContainer -or ($manifestFile.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
      $manifestFile.Length -gt 16MB) { throw '暂存安装清单路径或大小无效。' }
  $bytes = [IO.File]::ReadAllBytes($manifestPath)
  $sha = [Security.Cryptography.SHA256]::Create()
  try { $hash = [BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-', '').ToLowerInvariant() }
  finally { $sha.Dispose() }
  if ($hash -ine $ExpectedManifestSha256) { throw '暂存安装清单与本安装包不符，未启动安装事务。' }
  $manifest = [Text.Encoding]::UTF8.GetString($bytes).TrimStart([char]0xFEFF) | ConvertFrom-Json
  if ($manifest.format -ne 1 -or $manifest.targetProduct -cne 'PikaNova/Novora' -or
      $manifest.version -cne $Version -or $manifest.buildId -cnotmatch '\A[a-f0-9]{12}\z') {
    throw '暂存安装清单缺少匹配的构建身份。'
  }

  $attemptId = [Guid]::NewGuid().ToString('D')
  $record = [ordered]@{
    format = 1
    attemptId = $attemptId
    installRoot = $InstallPath
    dataRoot = $DataPath
    attemptRoot = $AttemptPath
    version = $Version
    operation = if ($Mode -eq 'Repair') { 'repair' } else { 'full-install' }
    installKind = if ($Mode -eq 'Repair') { $null } else { $InstallKind }
    silent = $Silent.IsPresent
    buildId = $manifest.buildId
    manifestSha256 = $hash
    confirmedAt = [DateTimeOffset]::UtcNow.ToString('o')
    confirmationMode = if ($Silent) { 'silent' } else { 'interactive' }
    confirmationSource = if ($Silent) { 'silent-policy' } else { 'setup-install-action' }
  }
  # Publish a complete record with its final ACL, without replacing a prior handoff.
  Write-ProtectedHandoffFile (Join-Path $BundlePath 'install-handoff.json') ($record | ConvertTo-Json -Compress)
  return $record
}

function Read-InstallResult([string]$AttemptPath, [string]$AttemptId, [int]$Code) {
  $result = [IO.File]::ReadAllText((Join-Path $AttemptPath 'updater\result.json')) | ConvertFrom-Json
  if ($result.attemptId -ne $AttemptId -or $result.version -ne $Version) {
    throw '安装程序退出后未找到匹配的本次安装回执，暂存与恢复材料已保留。'
  }
  if ($Code -eq 10) {
    if ($result.ok -isnot [bool] -or $result.ok -or $result.exitCode -ne 10) {
      throw '安装程序的暂停回执与实际退出状态不一致。'
    }
    if ($result.status -cnotin @('awaiting-initialization', 'awaiting-client-launch')) {
      throw '安装程序的暂停回执状态无效。'
    }
  } elseif ($Code -ne 0 -or $result.ok -isnot [bool] -or -not $result.ok -or
      ($Mode -ne 'Repair' -and ($result.status -cnotin @('succeeded', 'metadata-pending', 'client-launch-failed') -or $result.exitCode -ne 0))) {
    throw '安装程序退出后未找到有效的提交回执，暂存与恢复材料已保留。'
  }
  return $result
}

function Start-DesktopClient([string]$Target, [string]$Arguments, [string]$Link) {
  $shell = New-Object -ComObject WScript.Shell
  try {
    $shortcut = $shell.CreateShortcut($Link)
    try {
      $shortcut.TargetPath = $Target
      $shortcut.Arguments = $Arguments
      $shortcut.WorkingDirectory = Split-Path -Parent $Target
      $shortcut.Save()
    } finally { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($shortcut) }
  } finally { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($shell) }
  Start-Process -FilePath "$env:SystemRoot\explorer.exe" -ArgumentList (Quote-WindowsArgument $Link)
}

function Test-DesktopClient([string]$Target, [int]$SessionId, [switch]$RequireWindow) {
  foreach ($candidate in (Get-Process -Name ([IO.Path]::GetFileNameWithoutExtension($Target)) -ErrorAction SilentlyContinue)) {
    try {
      if ($candidate.SessionId -eq $SessionId -and $candidate.Path -ieq $Target -and
          (-not $RequireWindow -or $candidate.MainWindowHandle -ne [IntPtr]::Zero)) { return $true }
    } catch [InvalidOperationException] {
      # It exited between enumeration and inspection.
    }
  }
  return $false
}

function Start-PostInstallClients {
  param([string]$InstallPath, [string]$AttemptPath, [string]$BuildId, [bool]$AwaitingInitialization)
  $session = (Get-Process -Id $PID).SessionId
  if ($session -eq 0 -or -not (Get-Process -Name explorer -ErrorAction SilentlyContinue | Where-Object { $_.SessionId -eq $session })) {
    throw '找不到当前桌面会话。'
  }
  $active = [IO.File]::ReadAllText((Join-Path $InstallPath 'active-version.json')) | ConvertFrom-Json
  $relative = "versions/$Version-$BuildId"
  if ($active.version -cne $Version -or $active.buildId -cne $BuildId -or
      ([string]$active.directory).Replace('\', '/') -cne $relative) {
    throw '活动版本不匹配，未自动启动客户端。'
  }
  # Full installs launch the clients bound to this exact build, never a previous root client.
  $clientRoot = Join-Path $InstallPath ($relative + '/desktop')
  if (-not (Test-Path -LiteralPath $clientRoot -PathType Container)) { $clientRoot = $InstallPath } # pre-versioning payload
  $center = Join-Path $clientRoot 'NovoraLauncher.exe'
  $tray = Join-Path $clientRoot 'tray\NovoraTray.exe'
  if (-not [IO.File]::Exists($center) -or (-not $AwaitingInitialization -and -not [IO.File]::Exists($tray))) {
    throw '安装目录缺少客户端可执行文件。'
  }
  # Put shell links outside the payload tree; initialization can revalidate it
  # while Setup is still confirming that the wizard opened.
  $centerLink = $AttemptPath + '-open-center.lnk'
  $trayLink = $AttemptPath + '-open-tray.lnk'
  try {
    if (-not $AwaitingInitialization) { Start-DesktopClient $tray '' $trayLink }
    $centerArgs = if ($AwaitingInitialization) { '--windows-setup' } else { '--overview' }
    Start-DesktopClient $center $centerArgs $centerLink
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
      $centerSeen = Test-DesktopClient $center $session -RequireWindow
      $traySeen = -not $AwaitingInitialization -and (Test-DesktopClient $tray $session)
      if ($centerSeen -and ($AwaitingInitialization -or $traySeen)) { break }
      Start-Sleep -Milliseconds 250
    } while ($clock.Elapsed.TotalSeconds -lt 10)
    return [ordered]@{
      clientLaunchStatus = if ($centerSeen -and ($AwaitingInitialization -or $traySeen)) { 'succeeded' } else { 'failed' }
      clientLaunchTarget = if ($AwaitingInitialization) { 'initialization-wizard' } else { 'control-center-and-tray' }
      centerWindowObserved = $centerSeen
      trayProcessObserved = $traySeen
    }
  } finally {
    foreach ($link in @($centerLink, $trayLink)) { [IO.File]::Delete($link) }
  }
}

if (-not $ContinueTransaction) {
  $continuation = $null
  try {
    $continuationArguments = @('-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', $PSCommandPath,
      '-InstallRoot', $InstallRoot, '-AttemptRoot', $AttemptRoot, '-DataRoot', $DataRoot,
      '-Version', $Version, '-InstallKind', $InstallKind, '-Mode', $Mode,
      '-ExpectedManifestSha256', $ExpectedManifestSha256, '-SetupWindowHandle', [string]$SetupWindowHandle, '-ContinueTransaction')
    if ($Silent) { $continuationArguments += '-Silent' }
    $start = New-Object Diagnostics.ProcessStartInfo
    $start.FileName = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $start.Arguments = ($continuationArguments | ForEach-Object { Quote-WindowsArgument ([string]$_) }) -join ' '
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
    $continuation = [Diagnostics.Process]::Start($start)
    exit (Wait-SetupContinuation $continuation)
  } catch {
    Show-InstallError $_.Exception.Message
    exit 1
  } finally { if ($continuation) { $continuation.Dispose() } }
}

$handoffCompletedCode = $null
try {
  $script:InstallPhase = 'validate-paths'
  $installPath = [IO.Path]::GetFullPath($InstallRoot).TrimEnd('\')
  $dataPath = [IO.Path]::GetFullPath($DataRoot).TrimEnd('\')
  $attemptPath = [IO.Path]::GetFullPath($AttemptRoot).TrimEnd('\')
  $attemptParent = [IO.Path]::GetFullPath((Join-Path $dataPath 'Updates')).TrimEnd('\')
  if (-not [IO.Path]::GetDirectoryName($attemptPath).Equals($attemptParent, [StringComparison]::OrdinalIgnoreCase) -or
      [IO.Path]::GetFileName($attemptPath) -notmatch '^attempt-[A-Za-z0-9][A-Za-z0-9._-]*$' -or
      -not (Test-Path -LiteralPath $attemptParent -PathType Container) -or
      -not (Test-Path -LiteralPath $attemptPath -PathType Container)) {
    throw '安装 attempt 目录无效，文件已保留。请重新运行安装器。'
  }
  foreach ($path in @($dataPath, $attemptParent, $attemptPath)) {
    if (([IO.File]::GetAttributes($path) -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw '安装 attempt 路径不能是重解析点。' }
  }

  Write-InstallTrace ('event=started parentPid={0} version={1} installKind={2} mode={3} silent={4} attempt={5}' -f $script:InstallParentPid,$Version,$InstallKind,$Mode,$Silent.IsPresent,$attemptPath)
  Write-InstallTrace ('event=paths-validated installRoot={0} attemptExists={1}' -f $installPath,(Test-Path -LiteralPath $attemptPath -PathType Container))
  $script:InstallPhase = 'validate-updater'
  $bundlePath = $attemptPath + '-bundle'
  if (-not (Test-Path -LiteralPath $bundlePath -PathType Container) -or
      ([IO.File]::GetAttributes($bundlePath) -band [IO.FileAttributes]::ReparsePoint)) {
    throw '安装程序缺少有效的受保护运行时解包目录。'
  }
  $env:DOTNET_BUNDLE_EXTRACT_BASE_DIR = $bundlePath
  $updater = Join-Path $attemptPath 'updater\NovoraUpdater.exe'
  if (-not (Test-Path -LiteralPath $updater -PathType Leaf)) { throw "暂存安装包缺少更新程序：$updater" }
  Write-InstallTrace ('event=updater-found path={0} length={1}' -f $updater,(Get-Item -LiteralPath $updater).Length)

  $script:InstallPhase = 'bind-local-handoff'
  $handoff = Write-LocalInstallHandoff -BundlePath $bundlePath -InstallPath $installPath -DataPath $dataPath -AttemptPath $attemptPath
  $attemptId = $handoff.attemptId
  $modeArgument = if ($Mode -eq 'Repair') { '--offline-repair' } else { '--offline-full-install' }
  $arguments = @($modeArgument, '--install-root', $installPath, '--data-root', $dataPath,
    '--attempt-dir', $attemptPath, '--version', $Version)
  if ($Mode -ne 'Repair') { $arguments += @('--install-kind', $InstallKind) }
  $arguments += @('--attempt-id', $attemptId)
  if ($Silent) { $arguments += @('--silent', 'true') }
  $argumentLine = ($arguments | ForEach-Object { Quote-WindowsArgument ([string]$_) }) -join ' '
  $windowReady = $null
  $previousReadyEvent = $env:NOVORA_SETUP_WINDOW_READY_EVENT
  $process = $null
  $observerProcess = $null
  $observerLink = $null
  try {
    # Only the coordinator starts the Host; progress windows are observers.
    $process = Start-Process -FilePath $updater -ArgumentList $argumentLine -WorkingDirectory $attemptPath -PassThru -WindowStyle Hidden
    if (-not $Silent -and $Mode -ne 'Repair') {
      $owner = [Diagnostics.Process]::GetCurrentProcess()
      try { $ownerTicks = $owner.StartTime.ToUniversalTime().Ticks } finally { $owner.Dispose() }
      $observerArguments = @('--full-install-ui') + $arguments[1..($arguments.Length - 1)] +
        @('--observe-only', 'true', '--owner-pid', [string]$PID, '--owner-start-ticks', [string]$ownerTicks)
      $observerLine = ($observerArguments | ForEach-Object { Quote-WindowsArgument ([string]$_) }) -join ' '
      # Outside the payload inventory, and bound to this exact transaction.
      # WScript shortcut persistence uses the system code page for the file name.
      # Keep this internal entry ASCII on non-Chinese Windows too.
      $observerLink = Join-Path $attemptParent ('install-progress-' + $attemptId + '.lnk')
      try {
        $shell = New-Object -ComObject WScript.Shell
        $link = $shell.CreateShortcut($observerLink)
        $link.TargetPath = $updater
        $link.Arguments = $observerLine
        $link.WorkingDirectory = $attemptPath
        $link.Description = '查看本次 Novora 安装进度（不会新建安装事务）'
        $link.Save()
      } catch {
        Write-InstallTrace ('event=observer-shortcut-warning error={0}' -f $_.Exception.Message)
        $observerLink = $null
      }
      try {
        $eventName = 'Local\Novora.SetupWindowReady.' + $attemptId
        $windowReady = [Threading.EventWaitHandle]::new($false, [Threading.EventResetMode]::ManualReset, $eventName)
        $env:NOVORA_SETUP_WINDOW_READY_EVENT = $eventName
        Write-InstallTrace 'event=window-starting; Inno remains visible until the transaction window renders'
        $observerProcess = Start-Process -FilePath $updater -ArgumentList $observerLine -WorkingDirectory $attemptPath -PassThru
        if ((Wait-InstallWindowReady $observerProcess $windowReady) -and $SetupWindowHandle -gt 0) {
          Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class NovoraSetupWindow {
  [DllImport("user32.dll")] public static extern bool ShowWindowAsync(IntPtr window, int command);
}
'@
          [void][NovoraSetupWindow]::ShowWindowAsync([IntPtr]$SetupWindowHandle, 0)
        }
      } catch {
        # UI launch failure must not orphan a Host already making changes.
        Write-InstallTrace ('event=observer-warning error={0}; Host continues' -f $_.Exception.Message)
      } finally { $env:NOVORA_SETUP_WINDOW_READY_EVENT = $previousReadyEvent }
    }
    $process.WaitForExit()
    $code = $process.ExitCode
    Write-InstallTrace ('event=worker-exited pid={0} exitCode={1}' -f $process.Id,$code)
  } finally {
    $env:NOVORA_SETUP_WINDOW_READY_EVENT = $previousReadyEvent
    if ($windowReady) { $windowReady.Dispose() }
    if ($observerProcess) { $observerProcess.Dispose() }
    if ($process) { $process.Dispose() }
  }
  if ($code -ne 0 -and ($code -ne 10 -or $Mode -eq 'Repair')) {
    $resultPath = Join-Path $attemptPath 'updater\result.json'
    if (Test-Path -LiteralPath $resultPath -PathType Leaf) {
      $failure = [IO.File]::ReadAllText($resultPath) | ConvertFrom-Json
      if ($failure.attemptId -eq $attemptId -and $failure.ok -is [bool] -and -not $failure.ok -and $failure.exitCode -eq $code) {
        if ($failure.status -eq 'rolled-back') {
          Show-InstallError '安装未完成，已恢复旧程序和服务。可查看 ProgramData\Novora\logs 后重试。'
          exit 1
        }
        if ($failure.status -eq 'rollback-failed') {
          Show-InstallError '安装与自动恢复都未完成。请保留暂存与恢复材料，查看 ProgramData\Novora\logs 后处理。'
          exit 2
        }
      }
    }
    throw "完整安装事务失败（退出码 $code）。暂存与恢复材料已保留；请查看 ProgramData\Novora\logs 后重试。"
  }
  $result = Read-InstallResult $attemptPath $attemptId $code
  $awaitingInitialization = $code -eq 10 -and $result.status -ceq 'awaiting-initialization'
  $clientLaunchPending = $code -eq 10 -and $result.status -ceq 'awaiting-client-launch'
  if ($awaitingInitialization) {
    Write-InstallTrace 'event=awaiting-initialization; application commit not yet confirmed'
  } elseif ($clientLaunchPending) {
    Write-InstallTrace 'event=awaiting-client-launch; setup owns the desktop-session launch handoff'
  }
  $handoffCompletedCode = $code
  if ($Silent -or $Mode -eq 'Repair') { exit $handoffCompletedCode }
  $script:InstallPhase = 'start-ui'
  try {
    $client = Start-PostInstallClients $installPath $attemptPath $handoff.buildId $awaitingInitialization
  } catch {
    Write-InstallTrace ('event=client-launch-error error={0}' -f $_.Exception.Message)
    $client = [ordered]@{ clientLaunchStatus = 'failed'; clientLaunchTarget = if ($awaitingInitialization) { 'initialization-wizard' } else { 'control-center-and-tray' } }
  }
  $client.attemptId = $attemptId
  $client.version = $Version
  $client.buildId = $handoff.buildId
  $client.manifestSha256 = $handoff.manifestSha256
  $client.installRoot = $installPath
  $client.dataRoot = $dataPath
  $client.attemptRoot = $attemptPath
  $client.status = $result.status
  $client.exitCode = $code
  Write-InstallTrace ('event=client-launch status={0} target={1} centerWindow={2} trayProcess={3}' -f $client.clientLaunchStatus,$client.clientLaunchTarget,$client.centerWindowObserved,$client.trayProcessObserved)
  # Keep launch verification separate from result.json, which initialization can
  # update as soon as the wizard opens. Preserve it when Setup removes staging.
  Write-ProtectedHandoffFile (Join-Path $attemptParent 'last-client-launch.json') ($client | ConvertTo-Json -Compress) -Replace
  if ($clientLaunchPending) {
    $requestPath = Join-Path $attemptPath 'updater\client-launch-request.json'
    if (Test-Path -LiteralPath $requestPath -PathType Leaf) {
      $request = [IO.File]::ReadAllText($requestPath) | ConvertFrom-Json
      if ($request.attemptId -ne $attemptId -or $request.version -ne $Version -or $request.buildId -ne $handoff.buildId -or
          $request.manifestSha256 -ine $handoff.manifestSha256 -or $request.installRoot -ine $installPath -or
          $request.dataRoot -ine $dataPath -or $request.attemptRoot -ine $attemptPath) {
        throw '客户端启动交接请求与当前安装不匹配。'
      }
    } elseif ($client.clientLaunchStatus -ne 'failed') {
      throw '缺少客户端启动交接请求，未完成安装终态。'
    } else {
      Write-InstallTrace 'event=client-launch-request-missing; finalizer will close the matched failure receipt'
    }
    $finalizerArguments = @('--finalize-client-launch', '--install-root', $installPath, '--data-root', $dataPath,
      '--attempt-dir', $attemptPath, '--version', $Version, '--install-kind', $InstallKind, '--attempt-id', $attemptId)
    $finalizerLine = ($finalizerArguments | ForEach-Object { Quote-WindowsArgument ([string]$_) }) -join ' '
    $finalizer = Start-Process -FilePath $updater -ArgumentList $finalizerLine -WorkingDirectory $attemptPath -PassThru -WindowStyle Hidden
    try { $finalizer.WaitForExit(); $finalizerCode = $finalizer.ExitCode }
    finally { $finalizer.Dispose() }
    if ($finalizerCode -ne 0) { throw "客户端启动回执未能提交安装终态（退出码 $finalizerCode）。" }
    $result = Read-InstallResult $attemptPath $attemptId $finalizerCode
    $handoffCompletedCode = $finalizerCode
    Write-InstallTrace ('event=client-launch-finalized status={0}' -f $client.clientLaunchStatus)
  }
  if ($client.clientLaunchStatus -eq 'failed') {
    $message = if ($awaitingInitialization) { '程序已部署，请从开始菜单打开 Novora 完成初始化。' }
      else { '安装已提交，但未能确认控制中心和托盘均已启动。请从开始菜单打开 Novora。' }
    Add-Type -AssemblyName PresentationFramework
    [System.Windows.MessageBox]::Show($message, 'Novora', 'OK', 'Warning') | Out-Null
  }
} catch {
  if ($null -ne $handoffCompletedCode) {
    Write-InstallTrace ('event=post-install-warning error={0}' -f $_.Exception.Message)
    if ($awaitingInitialization) {
      Write-Warning '程序已部署但尚未初始化；请从桌面或开始菜单打开 Novora 完成初始化。'
    } else { Write-Warning '安装已提交；请从桌面或开始菜单打开 Novora。' }
    exit $handoffCompletedCode
  }
  Show-InstallError $_.Exception.Message
  exit 1
} finally {
  # Failed/pending handoffs retain their attempt anyway. Let their owner exit so
  # an observer can report missing finalization rather than wait on itself.
  if ($observerProcess -and $handoffCompletedCode -eq 0) { Wait-InstallObservers $attemptId }
  if ($observerLink -and (Test-Path -LiteralPath $observerLink)) {
    Remove-Item -LiteralPath $observerLink -Force -ErrorAction SilentlyContinue
  }
}
exit $handoffCompletedCode
