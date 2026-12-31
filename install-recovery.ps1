# Only program files are snapshotted. PostgreSQL data and credentials stay in DataRoot.
function Get-NovoraPayloadFiles([string]$Root, [string]$Relative = '', [switch]$PreservePostgres) {
  $directory = if ($Relative) { Join-Path $Root $Relative } else { $Root }
  if (-not (Test-Path -LiteralPath $directory)) { return }
  foreach ($entry in Get-ChildItem -LiteralPath $directory -Force) {
    if (-not $Relative -and ($entry.Name -in @('versions', '.novora-staging') -or $entry.Name -match '^unins\d+\.(exe|dat|msg)$')) { continue }
    if ($PreservePostgres -and ((-not $Relative -and $entry.Name -ieq 'postgres') -or ($Relative -ieq 'runtime' -and $entry.Name -ieq 'postgres'))) { continue }
    if ($Relative -eq 'updater' -and ($entry.PSIsContainer -or $entry.Name -notmatch '\.(exe|dll|pdb|deps\.json|runtimeconfig\.json)$' -and $entry.Name -notin @('trust.json', 'components.json'))) { continue }
    if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw '程序目录包含链接，无法安全执行覆盖安装。' }
    $name = if ($Relative) { "$Relative\$($entry.Name)" } else { $entry.Name }
    if ($entry.PSIsContainer) { Get-NovoraPayloadFiles $Root $name -PreservePostgres:$PreservePostgres } else { $name }
  }
}

function Resolve-NovoraPayloadFile([string]$Root, [string]$Name) {
  if (-not $Name -or [IO.Path]::IsPathRooted($Name) -or $Name -match '(^|[\\/])\.\.?([\\/]|$)|:' -or
      ($Name -split '[\\/]')[0] -eq 'versions' -or $Name -match '^unins\d+\.(exe|dat|msg)$') { throw '程序文件清单包含无效路径。' }
  if ($Name -match '^updater[\\/]' -and $Name -notmatch '^updater[\\/][^\\/]+\.(exe|dll|pdb|deps\.json|runtimeconfig\.json)$' -and $Name -notin @('updater\trust.json', 'updater/trust.json', 'updater\components.json', 'updater/components.json')) { throw '文件清单不得修改更新器运行记录。' }
  $prefix = [IO.Path]::GetFullPath($Root).TrimEnd('\') + '\'
  $path = [IO.Path]::GetFullPath((Join-Path $Root $Name))
  if (-not $path.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { throw '程序文件清单超出安装目录。' }
  $parent = $path
  while ($parent -and $parent.Length -ge $prefix.Length) {
    if ((Test-Path -LiteralPath $parent) -and ((Get-Item -LiteralPath $parent -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw '程序文件路径包含链接。' }
    $parent = Split-Path $parent -Parent
  }
  return $path
}

function Copy-NovoraProgramRootSnapshot([string]$Source, [string]$Destination, [switch]$PreservePostgres) {
  $sourceRoot = [IO.Path]::GetFullPath($Source).TrimEnd('\')
  $destinationRoot = [IO.Path]::GetFullPath($Destination).TrimEnd('\')
  if ($sourceRoot.Equals($destinationRoot, [StringComparison]::OrdinalIgnoreCase)) { throw '程序快照目录不能与安装目录相同。' }
  New-Item -ItemType Directory -Force -Path $destinationRoot | Out-Null
  $copied = @{ Files = 0; Bytes = [Int64]0; Watch = [Diagnostics.Stopwatch]::StartNew() }
  $reportCopy = {
    if (-not $_.PSIsContainer) { $copied.Files++; $copied.Bytes += $_.Length }
    if ($copied.Watch.ElapsedMilliseconds -ge 350) {
      Write-NovoraProgress -Stage snapshot -Item '创建程序回退快照' -FilesCurrent $copied.Files -BytesCurrent $copied.Bytes
      $copied.Watch.Restart()
    }
  }
  foreach ($entry in Get-ChildItem -LiteralPath $sourceRoot -Force) {
    if ($entry.Name -in @('.novora-staging', 'versions')) { continue }
    if (($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw "程序目录包含链接，无法创建完整回退快照：$($entry.FullName)" }
    # Inno owns these files until the stable uninstaller replaces it.
    if (-not $entry.PSIsContainer -and $entry.Name -match '^unins\d+\.(exe|dat|msg)$') { continue }
    if ($PreservePostgres -and $entry.Name -ieq 'postgres') { continue }
    if ($PreservePostgres -and $entry.Name -ieq 'runtime' -and $entry.PSIsContainer) {
      $runtimeDestination = Join-Path $destinationRoot $entry.Name
      New-Item -ItemType Directory -Force -Path $runtimeDestination | Out-Null
      foreach ($runtimeEntry in Get-ChildItem -LiteralPath $entry.FullName -Force) {
        if ($runtimeEntry.Name -ieq 'postgres') { continue }
        if (($runtimeEntry.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw "程序目录包含链接，无法创建完整回退快照：$($runtimeEntry.FullName)" }
        Copy-Item -LiteralPath $runtimeEntry.FullName -Destination (Join-Path $runtimeDestination $runtimeEntry.Name) -Recurse -Force -PassThru | ForEach-Object $reportCopy
      }
      continue
    }
    Copy-Item -LiteralPath $entry.FullName -Destination (Join-Path $destinationRoot $entry.Name) -Recurse -Force -PassThru | ForEach-Object $reportCopy
  }
  Write-NovoraProgress -Stage snapshot -Item '程序回退快照已创建' -Status succeeded -FilesCurrent $copied.Files -BytesCurrent $copied.Bytes
}

function Clear-NovoraProgramRoot([string]$Root, [switch]$PreservePostgres) {
  $rootPath = [IO.Path]::GetFullPath($Root).TrimEnd('\')
  foreach ($entry in @(Get-ChildItem -LiteralPath $rootPath -Force)) {
    if ($entry.Name -in @('.novora-staging', 'versions', 'active-version.json')) { continue }
    if (($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw "程序目录包含链接，拒绝清理：$($entry.FullName)" }
    if (-not $entry.PSIsContainer -and $entry.Name -match '^unins\d+\.(exe|dat|msg)$') { continue }
    if ($PreservePostgres -and $entry.Name -ieq 'postgres') { continue }
    if ($PreservePostgres -and $entry.Name -ieq 'runtime' -and $entry.PSIsContainer) {
      foreach ($runtimeEntry in @(Get-ChildItem -LiteralPath $entry.FullName -Force)) {
        if ($runtimeEntry.Name -ieq 'postgres') { continue }
        if (($runtimeEntry.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw "程序目录包含链接，拒绝清理：$($runtimeEntry.FullName)" }
        Remove-Item -LiteralPath $runtimeEntry.FullName -Recurse -Force
      }
      continue
    }
    Remove-Item -LiteralPath $entry.FullName -Recurse -Force
  }
}

function Restore-NovoraProgramRootSnapshot([string]$Snapshot, [string]$Destination, [switch]$PreservePostgres) {
  if (-not (Test-Path -LiteralPath $Snapshot -PathType Container)) { throw "缺少完整程序快照：$Snapshot" }
  Clear-NovoraProgramRoot $Destination -PreservePostgres:$PreservePostgres
  $destinationRoot = [IO.Path]::GetFullPath($Destination).TrimEnd('\')
  foreach ($entry in Get-ChildItem -LiteralPath $Snapshot -Force) {
    if (($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw "程序快照包含链接，拒绝恢复：$($entry.FullName)" }
    if ($PreservePostgres -and $entry.Name -ieq 'runtime' -and $entry.PSIsContainer) {
      $runtimeDestination = Join-Path $destinationRoot $entry.Name
      New-Item -ItemType Directory -Force -Path $runtimeDestination | Out-Null
      foreach ($runtimeEntry in Get-ChildItem -LiteralPath $entry.FullName -Force) {
        if (($runtimeEntry.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw "程序快照包含链接，拒绝恢复：$($runtimeEntry.FullName)" }
        Copy-Item -LiteralPath $runtimeEntry.FullName -Destination (Join-Path $runtimeDestination $runtimeEntry.Name) -Recurse -Force
      }
      continue
    }
    Copy-Item -LiteralPath $entry.FullName -Destination (Join-Path $destinationRoot $entry.Name) -Recurse -Force
  }
}

function Copy-NovoraPayloadFiles([string]$Source, [string]$Destination, [string[]]$Names, [string]$Stage = 'snapshot') {
  $totalFiles = $Names.Count
  $totalBytes = 0L
  Write-NovoraProgress -Stage $Stage -Item '正在准备程序文件' -FilesTotal $totalFiles
  foreach ($name in $Names) { $totalBytes += (Get-Item -LiteralPath (Resolve-NovoraPayloadFile $Source $name)).Length }
  $files = 0
  $bytes = 0L
  $watch = [Diagnostics.Stopwatch]::StartNew()
  $lastReported = -500L
  $buffer = New-Object byte[] (1024 * 1024)
  foreach ($name in $Names) {
    $from = Resolve-NovoraPayloadFile $Source $name
    $to = Resolve-NovoraPayloadFile $Destination $name
    New-Item -ItemType Directory -Force -Path (Split-Path $to -Parent) | Out-Null
    $inputStream = $null
    $outputStream = $null
    try {
      $inputStream = [IO.File]::OpenRead($from)
      $outputStream = [IO.File]::Open($to, [IO.FileMode]::Create, [IO.FileAccess]::Write, [IO.FileShare]::None)
      while (($read = $inputStream.Read($buffer, 0, $buffer.Length)) -gt 0) {
        $outputStream.Write($buffer, 0, $read)
        $bytes += $read
        if ($watch.ElapsedMilliseconds - $lastReported -ge 500) {
          Write-NovoraProgress -Stage $Stage -Item $name -BytesCurrent $bytes -BytesTotal $totalBytes -FilesCurrent $files -FilesTotal $totalFiles -ElapsedSeconds ([int]$watch.Elapsed.TotalSeconds)
          $lastReported = $watch.ElapsedMilliseconds
        }
      }
    } finally {
      if ($outputStream) { $outputStream.Dispose() }
      if ($inputStream) { $inputStream.Dispose() }
    }
    $metadata = Get-Item -LiteralPath $from
    [IO.File]::SetCreationTimeUtc($to, $metadata.CreationTimeUtc)
    [IO.File]::SetLastWriteTimeUtc($to, $metadata.LastWriteTimeUtc)
    [IO.File]::SetAttributes($to, $metadata.Attributes)
    $files++
    if ($watch.ElapsedMilliseconds - $lastReported -ge 500 -or $files -eq $totalFiles) {
      Write-NovoraProgress -Stage $Stage -Item $name -BytesCurrent $bytes -BytesTotal $totalBytes -FilesCurrent $files -FilesTotal $totalFiles -ElapsedSeconds ([int]$watch.Elapsed.TotalSeconds)
      $lastReported = $watch.ElapsedMilliseconds
    }
  }
  Write-NovoraProgress -Stage $Stage -Item '程序文件已保存' -Status succeeded -BytesCurrent $bytes -BytesTotal $totalBytes -FilesCurrent $files -FilesTotal $totalFiles -ElapsedSeconds ([int]$watch.Elapsed.TotalSeconds)
}
