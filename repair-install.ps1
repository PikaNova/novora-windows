[CmdletBinding()]
param(
  [string]$InstallRoot = "$env:ProgramFiles\Novora",
  [string]$DataRoot = "$env:ProgramData\Novora",
  [string]$StagingRoot,
  [string]$TargetVersion,
  [switch]$LockAlreadyHeld,
  [switch]$Rollback
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'operation-progress.ps1')
. (Join-Path $PSScriptRoot 'install-recovery.ps1')
$maintenance = $null
$markerPath = Join-Path $DataRoot 'config\windows-install-repair.json'
$snapshotRoot = Join-Path $DataRoot 'install-recovery\repair-files'
$repairMarkerWritten = $false

function Get-RepairApplicationState {
  $activePath = Resolve-NovoraPayloadFile $InstallRoot 'active-version.json'
  if (-not (Test-Path -LiteralPath $activePath)) {
    return [pscustomobject]@{ Version = (Get-NovoraProductVersion $InstallRoot); Directory = '.'; BuildId = ''; Root = [IO.Path]::GetFullPath($InstallRoot) }
  }
  try { $active = [IO.File]::ReadAllText($activePath) | ConvertFrom-Json }
  catch { throw '活动版本指针损坏，未执行修复。' }
  if (-not (Test-NovoraActiveVersionPointer $active)) { throw '活动版本指针无效，未执行修复。' }
  $directory = ([string]$active.directory).Replace('\', '/')
  $root = if ($directory -eq '.') { [IO.Path]::GetFullPath($InstallRoot) } else { [IO.Path]::GetFullPath((Join-Path $InstallRoot $directory.Replace('/', '\'))) }
  $installPrefix = [IO.Path]::GetFullPath($InstallRoot).TrimEnd('\') + '\'
  if ($directory -ne '.' -and -not $root.StartsWith($installPrefix, [StringComparison]::OrdinalIgnoreCase)) { throw '活动版本目录超出安装目录，未执行修复。' }
  return [pscustomobject]@{ Version = [string]$active.version; Directory = $directory; BuildId = [string]$active.buildId; Root = $root }
}

function Get-RepairApplicationStateFromMarker {
  param([Parameter(Mandatory = $true)][object]$Marker)
  if (-not $Marker.applicationDirectory) {
    return [pscustomobject]@{ Version = ''; Directory = '.'; BuildId = ''; Root = [IO.Path]::GetFullPath($InstallRoot) }
  }
  $active = [pscustomobject]@{ version = [string]$Marker.activeVersion; directory = [string]$Marker.applicationDirectory; buildId = [string]$Marker.activeBuildId }
  if (-not (Test-NovoraActiveVersionPointer $active)) { throw '修复记录中的活动版本目录无效。' }
  $directory = ([string]$active.directory).Replace('\', '/')
  $root = if ($directory -eq '.') { [IO.Path]::GetFullPath($InstallRoot) } else { [IO.Path]::GetFullPath((Join-Path $InstallRoot $directory.Replace('/', '\'))) }
  $installPrefix = [IO.Path]::GetFullPath($InstallRoot).TrimEnd('\') + '\'
  if ($directory -ne '.' -and -not $root.StartsWith($installPrefix, [StringComparison]::OrdinalIgnoreCase)) { throw '修复记录中的活动版本目录超出安装目录。' }
  return [pscustomobject]@{ Version = [string]$active.version; Directory = $directory; BuildId = [string]$active.buildId; Root = $root }
}

function Test-RepairApplicationFile([string]$Name) {
  return $Name -match '^(?i:dist|server-build|node_modules|desktop)[\\/]' -or $Name -match '^(?i:package[^\\/]*\.json)$'
}

function Resolve-RepairDestination {
  param([Parameter(Mandatory = $true)][string]$Name, [Parameter(Mandatory = $true)][string]$Target, [Parameter(Mandatory = $true)][string]$ApplicationRoot)
  if ($Target -notin @('application', 'install')) { throw '修复记录包含无效文件目标。' }
  $root = if ($Target -eq 'application') { $ApplicationRoot } else { $InstallRoot }
  # The shared resolver checks descendants, not the root passed to it.
  $roots = @($InstallRoot)
  if ($Target -eq 'application' -and $ApplicationRoot -ine [IO.Path]::GetFullPath($InstallRoot)) {
    $roots += @((Join-Path $InstallRoot 'versions'), $ApplicationRoot)
  }
  foreach ($path in $roots) {
    $item = Get-Item -LiteralPath $path -Force -ErrorAction SilentlyContinue
    if ($item -and ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw '修复程序目录包含链接。' }
  }
  return Resolve-NovoraPayloadFile $root $Name
}

function Get-RepairManifestEntries {
  param([string]$Root, [object]$ApplicationState)
  $manifestPath = Join-Path $Root 'payload-files.json'
  if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) { throw '修复 payload 缺少文件清单。' }
  $names = [string[]]([IO.File]::ReadAllText($manifestPath) | ConvertFrom-Json)
  if ($names.Count -eq 0) { throw '修复 payload 文件清单为空。' }
  if ($ApplicationState.BuildId) {
    # Updater verifies the staged manifest and its file digests before invoking repair.
    $identityPath = Resolve-NovoraPayloadFile $Root 'payload-hashes.json'
    if (-not (Test-Path -LiteralPath $identityPath -PathType Leaf)) { throw '版本化修复包缺少构建身份。' }
    $identity = [IO.File]::ReadAllText($identityPath) | ConvertFrom-Json
    if ($identity.targetProduct -cne 'PikaNova/Novora' -or $identity.version -cne $ApplicationState.Version -or
        $identity.buildId -cne $ApplicationState.BuildId) { throw '修复包 build ID 与活动版本不一致，未覆盖文件。' }
    if ($names -inotcontains 'NovoraServiceHost.exe') { throw '版本化修复包缺少受管服务宿主。' }
  }
  $seen = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
  $entries = New-Object 'System.Collections.Generic.List[object]'
  foreach ($name in $names) {
    if (-not $seen.Add([string]$name)) { throw '修复 payload 文件清单包含重复路径。' }
    if ([string]$name -match '^(?i:postgres|runtime[\\/]postgres)[\\/]') { continue }
    $source = Resolve-NovoraPayloadFile $Root ([string]$name)
    if (-not (Test-Path -LiteralPath $source -PathType Leaf)) { throw "修复 payload 文件缺失：$name。" }
    $isVersionedHost = $ApplicationState.BuildId -and $name -ieq 'NovoraServiceHost.exe'
    $target = if ((Test-RepairApplicationFile ([string]$name)) -or $isVersionedHost) { 'application' } else { 'install' }
    $destination = Resolve-RepairDestination ([string]$name) $target ([string]$ApplicationState.Root)
    if (Test-Path -LiteralPath $destination -PathType Container) { throw "修复目标是目录：$name。" }
    $exists = Test-Path -LiteralPath $destination -PathType Leaf
    if ($isVersionedHost -and $exists) {
      $hostHash = [string]($identity.files | Where-Object { $_.path -ieq $name }).sha256
      # Don't replace an intact executable that SCM may be running.
      if ($hostHash -and (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash -ieq $hostHash) { continue }
    }
    $entries.Add([pscustomobject]@{ Name = [string]$name; Source = $source; Destination = $destination; Target = $target; Existed = $exists })
  }
  if ($entries.Count -eq 0) { throw '修复 payload 不包含可修复的程序文件。' }
  return $entries.ToArray()
}

function Write-RepairMarker {
  param([object[]]$Entries, [object]$ApplicationState, [string]$AttemptId, [string]$ServicePathBefore, [string]$ServicePathAfter)
  New-Item -ItemType Directory -Force -Path (Split-Path -Parent $markerPath), $snapshotRoot | Out-Null
  $value = [ordered]@{
    schemaVersion = 3
    attemptId = $AttemptId
    installRoot = [IO.Path]::GetFullPath($InstallRoot).TrimEnd('\')
    stagingRoot = [IO.Path]::GetFullPath($StagingRoot)
    snapshotRoot = [IO.Path]::GetFullPath($snapshotRoot)
    activeVersion = [string]$ApplicationState.Version
    activeBuildId = [string]$ApplicationState.BuildId
    applicationDirectory = [string]$ApplicationState.Directory
    files = @($Entries | ForEach-Object { [ordered]@{ name = $_.Name; target = $_.Target; existed = [bool]$_.Existed } })
    servicePathBefore = $ServicePathBefore
    servicePathAfter = $ServicePathAfter
    databaseManaged = $false
    phase = 'snapshot-pending'
    snapshotReady = $false
    createdAt = (Get-Date).ToString('o')
  }
  Write-NovoraUtf8File -Path "$markerPath.tmp" -Content ($value | ConvertTo-Json -Depth 5)
  Move-Item -LiteralPath "$markerPath.tmp" -Destination $markerPath -Force
}

function Restore-RepairServiceRegistration {
  param([object]$Marker, [string]$ApplicationRoot)
  $servicePathBefore = [string]$Marker.servicePathBefore
  $servicePathAfter = [string]$Marker.servicePathAfter
  if ($Marker.schemaVersion -ge 3 -and -not $servicePathBefore -and -not $servicePathAfter) { return }
  $registration = Get-OwnedNovoraServiceRegistration $ApplicationRoot
  if (-not $registration) {
    if ($ServicePathBefore) { throw 'Novora 服务注册在修复期间丢失，无法恢复原注册。' }
    return
  }
  if ($registration.PathName -ceq $servicePathBefore) { return }
  if ($Marker.schemaVersion -ge 3 -and $registration.PathName -cne $servicePathAfter) {
    throw 'Novora 服务注册在修复期间发生变化，未修改该服务。'
  }
  if ($servicePathBefore) {
    $changed = Invoke-CimMethod -InputObject $registration -MethodName Change -Arguments @{ PathName = $servicePathBefore }
    if ($changed.ReturnValue -ne 0) { throw "无法恢复 Novora 原服务路径（代码 $($changed.ReturnValue)）。" }
  } else {
    $deleted = Invoke-NovoraNative "$env:SystemRoot\System32\sc.exe" @('delete', 'Novora')
    if ($deleted.ExitCode -notin @(0,1060)) { throw "无法移除本次修复新建的 Novora 服务（代码 $($deleted.ExitCode)）。" }
  }
}

function Set-RepairMarkerPhase([string]$Phase) {
  $value = [IO.File]::ReadAllText($markerPath) | ConvertFrom-Json
  $value.phase = $Phase
  if ($Phase -eq 'snapshot-ready') { $value.snapshotReady = $true }
  Write-NovoraUtf8File -Path "$markerPath.tmp" -Content ($value | ConvertTo-Json -Depth 5)
  Move-Item -LiteralPath "$markerPath.tmp" -Destination $markerPath -Force
}

function Save-RepairSnapshot {
  param([object[]]$Entries)
  foreach ($entry in $Entries) {
    if (-not (Test-Path -LiteralPath $entry.Destination -PathType Leaf)) { continue }
    $snapshot = Resolve-NovoraPayloadFile $snapshotRoot $entry.Name
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $snapshot) | Out-Null
    Copy-Item -LiteralPath $entry.Destination -Destination $snapshot -Force
  }
}

function Restore-RepairSnapshot {
  param([object[]]$Files, [string]$ApplicationRoot)
  foreach ($file in $Files) {
    $legacy = $file -is [string]
    $name = if ($legacy) { [string]$file } else { [string]$file.name }
    $target = if ($legacy) { 'install' } else { [string]$file.target }
    $snapshot = Resolve-NovoraPayloadFile $snapshotRoot $name
    $destination = Resolve-RepairDestination $name $target $ApplicationRoot
    if (($legacy -or $file.existed -eq $true) -and (Test-Path -LiteralPath $snapshot -PathType Leaf)) {
      New-Item -ItemType Directory -Force -Path (Split-Path -Parent $destination) | Out-Null
      Copy-Item -LiteralPath $snapshot -Destination $destination -Force
    } elseif (-not $legacy -and $file.existed -eq $true) {
      throw "缺少修复前的文件快照：$name。"
    } elseif (Test-Path -LiteralPath $destination -PathType Leaf) {
      Remove-Item -LiteralPath $destination -Force
    }
  }
}

function Copy-RepairFiles {
  param([object[]]$Entries, [string]$AttemptId)
  foreach ($entry in $Entries) {
    $destination = $entry.Destination
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $destination) | Out-Null
    $temporary = "$destination.novora-repair-$AttemptId.partial"
    $previous = "$destination.novora-repair-$AttemptId.previous"
    try {
      Copy-Item -LiteralPath $entry.Source -Destination $temporary -Force
      if (Test-Path -LiteralPath $destination -PathType Leaf) {
        [IO.File]::Replace($temporary, $destination, $previous, $true)
      } else {
        [IO.File]::Move($temporary, $destination)
      }
    } finally {
      if (Test-Path -LiteralPath $temporary -PathType Leaf) { Remove-Item -LiteralPath $temporary -Force -ErrorAction SilentlyContinue }
      if (Test-Path -LiteralPath $previous -PathType Leaf) { Remove-Item -LiteralPath $previous -Force -ErrorAction SilentlyContinue }
    }
  }
}

function Get-OwnedNovoraServiceRegistration {
  param([string]$ApplicationRoot)
  $registration = Get-CimInstance Win32_Service -Filter "Name='Novora'" -ErrorAction Stop
  if (-not $registration) { return $null }
  $match = [regex]::Match([string]$registration.PathName, '^\s*(?:"([^"]+)"|(\S+))')
  $command = if ($match.Groups[1].Success) { $match.Groups[1].Value } else { $match.Groups[2].Value }
  $command = [Environment]::ExpandEnvironmentVariables($command)
  if ($command -notmatch '^(?:[A-Za-z]:[\\/]|\\\\)') { throw 'Novora 服务宿主不是绝对路径，修复已停止。' }
  $executable = [IO.Path]::GetFullPath($command)
  if ($executable -ine $command.Replace('/', '\')) { throw 'Novora 服务宿主不是规范路径，修复已停止。' }
  $stableHost = Join-Path ([IO.Path]::GetFullPath($InstallRoot)) 'NovoraServiceHost.exe'
  $activeHost = Join-Path $ApplicationRoot 'NovoraServiceHost.exe'
  if ($executable -ieq $stableHost) {
    $null = Resolve-RepairDestination 'NovoraServiceHost.exe' 'install' $ApplicationRoot
  } elseif ($executable -ieq $activeHost) {
    # A missing managed active host is itself a supported repair case.
    $null = Resolve-RepairDestination 'NovoraServiceHost.exe' 'application' $ApplicationRoot
  } else {
    # A stale registration can still be owned, but only a real, link-free Novora
    # host in this installation's version layout qualifies.
    $parent = Split-Path -Parent $executable
    if ([IO.Path]::GetFileName($executable) -ine 'NovoraServiceHost.exe' -or
        [IO.Path]::GetFileName($parent) -notmatch '^\d+\.\d+\.\d+(?:-[0-9a-f]{12})?$' -or
        (Split-Path -Parent $parent) -ine (Join-Path ([IO.Path]::GetFullPath($InstallRoot)) 'versions') -or
        -not (Test-Path -LiteralPath $executable -PathType Leaf)) {
      throw 'Novora 服务名当前指向其它安装目录或非受管宿主，修复已停止。'
    }
    $null = Resolve-RepairDestination 'NovoraServiceHost.exe' 'application' $parent
  }
  return $registration
}

function Get-RepairServicePath {
  param([object]$ApplicationState, [object]$Registration)
  $nodeExe = Join-Path $InstallRoot 'runtime\node.exe'
  $envPath = Join-Path $DataRoot 'config\.env'
  if (-not (Test-Path -LiteralPath $envPath -PathType Leaf)) {
    if ($Registration -or (Test-Path -LiteralPath $envPath) -or
        (Test-Path -LiteralPath (Join-Path $DataRoot 'config\windows-initialized.json')) -or
        (Test-Path -LiteralPath (Join-Path $DataRoot 'config\runtime.json')) -or
        (Test-Path -LiteralPath (Join-Path $DataRoot 'postgres-data\PG_VERSION'))) {
      throw "现有 Novora 初始化状态缺少服务配置：$envPath。"
    }
    return ''
  }
  $hostTarget = if ($ApplicationState.BuildId) { 'application' } else { 'install' }
  $hostExe = Resolve-RepairDestination 'NovoraServiceHost.exe' $hostTarget $ApplicationState.Root
  return '"{0}" --app-root "{1}" --node-path "{2}" --env-file "{3}"' -f $hostExe, $InstallRoot, $nodeExe, $envPath
}

function Repair-NovoraServiceRegistration {
  param([object]$ApplicationState, [string]$ServicePathBefore, [string]$ServicePathAfter)
  $hostTarget = if ($ApplicationState.BuildId) { 'application' } else { 'install' }
  $hostExe = Resolve-RepairDestination 'NovoraServiceHost.exe' $hostTarget $ApplicationState.Root
  foreach ($path in @($hostExe, (Join-Path $InstallRoot 'runtime\node.exe'), (Join-Path $ApplicationState.Root 'server-build\server\serve.js'))) {
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "修复所需服务文件缺失：$path。" }
  }
  $registration = Get-OwnedNovoraServiceRegistration $ApplicationState.Root
  if ([string]$registration.PathName -cne $ServicePathBefore) { throw 'Novora 服务注册在修复期间发生变化，未修改该服务。' }
  if ($registration) {
    if ($registration.PathName -cne $ServicePathAfter) {
      $changed = Invoke-CimMethod -InputObject $registration -MethodName Change -Arguments @{ PathName = $ServicePathAfter }
      if ($changed.ReturnValue -ne 0) { throw "无法修复 Novora 服务注册（代码 $($changed.ReturnValue)）。" }
    }
  } else {
    $credential = New-Object Management.Automation.PSCredential('NT AUTHORITY\LocalService', (New-Object Security.SecureString))
    New-Service -Name 'Novora' -BinaryPathName $ServicePathAfter -DisplayName 'Novora School Server' -Description 'Novora school LAN server' -StartupType Manual -Credential $credential | Out-Null
  }
}

try {
  if (-not $LockAlreadyHeld) { $maintenance = Enter-NovoraMaintenance $InstallRoot $DataRoot }
  Assert-NovoraUpdateReady $InstallRoot
  $install = [IO.Path]::GetFullPath($InstallRoot).TrimEnd('\')
  if (-not $Rollback) {
    if (-not $StagingRoot) { throw '修复缺少暂存目录。' }
    $stage = [IO.Path]::GetFullPath($StagingRoot).TrimEnd('\')
    $attemptParent = [IO.Path]::GetFullPath((Join-Path $DataRoot 'Updates')).TrimEnd('\')
    if (-not [IO.Path]::GetDirectoryName($stage).Equals($attemptParent, [StringComparison]::OrdinalIgnoreCase) -or
        [IO.Path]::GetFileName($stage) -notmatch '^attempt-[A-Za-z0-9][A-Za-z0-9._-]*$' -or
        -not (Test-Path -LiteralPath $attemptParent -PathType Container) -or
        -not (Test-Path -LiteralPath $stage -PathType Container)) { throw '修复 attempt 目录必须是数据目录 Updates 下的直接子目录。' }
    foreach ($path in @($attemptParent, $stage)) {
      if (([IO.File]::GetAttributes($path) -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw '修复 attempt 路径不能是重解析点。' }
    }
  }
  if ($Rollback) {
    if (-not (Test-Path -LiteralPath $markerPath -PathType Leaf)) { throw '没有可回退的修复记录。' }
    $marker = [IO.File]::ReadAllText($markerPath) | ConvertFrom-Json
    if (-not ([string]$marker.installRoot).TrimEnd('\').Equals($install, [StringComparison]::OrdinalIgnoreCase)) { throw '修复记录与安装目录不匹配。' }
    if ($marker.phase -eq 'repair-completed') {
      try { if (Test-Path -LiteralPath $snapshotRoot) { Remove-Item -LiteralPath $snapshotRoot -Recurse -Force }; Remove-Item -LiteralPath $markerPath -Force } catch { }
      Write-NovoraProgress -Stage repair -Item '已完成修复的残留记录已清理' -Status succeeded -Current 1 -Total 1
      return
    }
    if ($marker.snapshotReady -eq $true) {
      $markerApplication = Get-RepairApplicationStateFromMarker $marker
      Restore-RepairSnapshot @($marker.files) ([string]$markerApplication.Root)
      Restore-RepairServiceRegistration $marker ([string]$markerApplication.Root)
    }
    Update-NovoraInstallJournal -DataRoot $DataRoot -Phase 'rolled-back' -AttemptId ([string]$marker.attemptId) -LastError '' | Out-Null
    Remove-Item -LiteralPath $markerPath -Force
    if (Test-Path -LiteralPath $snapshotRoot) { Remove-Item -LiteralPath $snapshotRoot -Recurse -Force }
    Write-NovoraProgress -Stage repair -Item '修复回退完成' -Status succeeded -Current 1 -Total 1
    return
  }
  if (Test-Path -LiteralPath $markerPath -PathType Leaf) { throw '上次修复尚未完成，请先使用 -RepairOnly -Rollback 恢复。' }
  $applicationState = Get-RepairApplicationState
  Assert-NovoraRepairVersion $InstallRoot $TargetVersion
  if ([string]$applicationState.Version -ne $TargetVersion) { throw '修复包版本必须与活动版本指针完全一致。' }
  $entries = @(Get-RepairManifestEntries $stage $applicationState)
  $existingService = Get-OwnedNovoraServiceRegistration $applicationState.Root
  $servicePathBefore = if ($existingService) { [string]$existingService.PathName } else { '' }
  $servicePathAfter = Get-RepairServicePath $applicationState $existingService
  $attemptId = [Guid]::NewGuid().ToString('N')
  Write-RepairMarker $entries $applicationState $attemptId $servicePathBefore $servicePathAfter
  $repairMarkerWritten = $true
  Save-RepairSnapshot $entries
  Set-RepairMarkerPhase 'snapshot-ready'
  Update-NovoraInstallJournal -DataRoot $DataRoot -Phase 'repairing' -AttemptId $attemptId -LastError '' | Out-Null
  Write-NovoraProgress -Stage repair -Item '恢复受管程序文件' -Current 0 -Total $entries.Count
  Set-RepairMarkerPhase 'repairing-files'
  Copy-RepairFiles $entries $attemptId
  if ($servicePathAfter) {
    Write-NovoraProgress -Stage repair -Item '修复 Novora 服务注册（不启动服务）' -Current $entries.Count -Total $entries.Count
    Repair-NovoraServiceRegistration $applicationState $servicePathBefore $servicePathAfter
  }
  Set-RepairMarkerPhase 'repair-completed'
  Update-NovoraInstallJournal -DataRoot $DataRoot -Phase 'completed' -AttemptId $attemptId -LastError '' | Out-Null
  try {
    if (Test-Path -LiteralPath $snapshotRoot) { Remove-Item -LiteralPath $snapshotRoot -Recurse -Force }
    Remove-Item -LiteralPath $markerPath -Force
  } catch { Write-Warning '修复已完成，但回退快照或终态标记未清理；再次运行修复可安全清理。' }
  $completion = if ($servicePathAfter) { '程序文件与服务注册修复完成' } else { '程序文件修复完成，服务保留待初始化' }
  Write-NovoraProgress -Stage repair -Item $completion -Status succeeded -Current $entries.Count -Total $entries.Count
} catch {
  if ($repairMarkerWritten -and (Test-Path -LiteralPath $markerPath -PathType Leaf)) {
    $marker = $null
    try {
      $marker = [IO.File]::ReadAllText($markerPath) | ConvertFrom-Json
      if ($marker.snapshotReady -eq $true -and $marker.phase -ne 'repair-completed') {
        $markerApplication = Get-RepairApplicationStateFromMarker $marker
        Restore-RepairSnapshot @($marker.files) ([string]$markerApplication.Root)
        Restore-RepairServiceRegistration $marker ([string]$markerApplication.Root)
      }
    } catch { Write-Warning ("无法自动回退修复：{0}" -f $_.Exception.Message) }
    if ($marker -and $marker.phase -ne 'repair-completed') {
      try { Set-RepairMarkerPhase 'repair-failed' } catch { }
      try { Update-NovoraInstallJournal -DataRoot $DataRoot -Phase 'repair-failed' -AttemptId ([string]$marker.attemptId) -LastError $_.Exception.Message | Out-Null } catch { }
    }
  }
  $failure = if (Test-Path -LiteralPath $markerPath -PathType Leaf) { '修复失败，已保留修复记录' } else { '修复未完成' }
  Write-NovoraProgress -Stage repair -Item $failure -Status failed -Message $_.Exception.Message
  throw
} finally {
  if ($maintenance) { $maintenance.ReleaseMutex(); $maintenance.Dispose() }
}
