[CmdletBinding()]
param(
  [Parameter(Mandatory=$true)][string]$InstallRoot,
  [Parameter(Mandatory=$true)][string]$StagingRoot,
  [Parameter(Mandatory=$true)][string]$DataRoot,
  [switch]$PreservePostgres,
  [ValidateSet('DeployAndActivate', 'Deploy', 'SelfTest', 'Activate')][string]$Mode = 'DeployAndActivate'
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'operation-progress.ps1')
. (Join-Path $PSScriptRoot 'install-recovery.ps1')

function Get-NovoraExistingPayloadBytes($File) {
  if ($null -eq $File) { return 0L }
  $nonReusableAllocation = [IO.FileAttributes]::Compressed -bor [IO.FileAttributes]::SparseFile
  if (($File.Attributes -band $nonReusableAllocation) -ne 0) { return 0L }
  return [Int64]$File.Length
}

function Get-NovoraDeploymentSpaceRequirement([object[]]$Entries) {
  $cumulativeNetGrowth = 0L
  $peakRequiredBytes = 0L
  foreach ($entry in $Entries) {
    # The current destination still exists while its same-directory partial copy is written.
    $requiredForCopy = $cumulativeNetGrowth + [Int64]$entry.Bytes
    if ($requiredForCopy -gt $peakRequiredBytes) { $peakRequiredBytes = $requiredForCopy }
    $cumulativeNetGrowth += [Int64]$entry.Bytes - [Int64]$entry.ExistingBytes
  }
  if ($cumulativeNetGrowth -gt $peakRequiredBytes) { $peakRequiredBytes = $cumulativeNetGrowth }
  return [Int64][Math]::Max(0L, $peakRequiredBytes)
}

function Set-NovoraPostgresRuntimeServicePath([string]$InstallRoot, [string]$DataRoot) {
  $registration = Get-CimInstance Win32_Service -Filter "Name='NovoraPostgreSQL'" -ErrorAction SilentlyContinue
  if (-not $registration) { return $false }
  $legacyExecutable = [IO.Path]::GetFullPath((Join-Path $InstallRoot 'postgres\bin\pg_ctl.exe'))
  $runtimeExecutable = [IO.Path]::GetFullPath((Join-Path $InstallRoot 'runtime\postgres\bin\pg_ctl.exe'))
  $path = [regex]::Match([string]$registration.PathName, '^\s*(?:"([^"]+)"|(\S+))')
  if (-not $path.Success) { throw 'NovoraPostgreSQL 服务启动路径无效，未迁移稳定运行时。' }
  $registeredExecutable = if ($path.Groups[1].Success) { $path.Groups[1].Value } else { $path.Groups[2].Value }
  $registeredExecutable = [IO.Path]::GetFullPath($registeredExecutable)
  $data = [regex]::Match([string]$registration.PathName, '(?i)(?:^|\s)-D\s+(?:"([^"]+)"|(\S+))')
  $registeredData = if ($data.Groups[1].Success) { $data.Groups[1].Value } else { $data.Groups[2].Value }
  $expectedData = [IO.Path]::GetFullPath((Join-Path $DataRoot 'postgres-data'))
  if (-not $data.Success -or -not [IO.Path]::GetFullPath($registeredData).Equals($expectedData, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'NovoraPostgreSQL 指向其它数据库目录，未迁移稳定运行时。'
  }
  if ($registeredExecutable.Equals($runtimeExecutable, [StringComparison]::OrdinalIgnoreCase)) { return $false }
  if (-not $registeredExecutable.Equals($legacyExecutable, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'NovoraPostgreSQL 指向其它安装目录，未迁移稳定运行时。'
  }
  $binPath = '"{0}" runservice -N "NovoraPostgreSQL" -D "{1}" -w' -f $runtimeExecutable, $expectedData
  $changed = Invoke-CimMethod -InputObject $registration -MethodName Change -Arguments @{ PathName = $binPath }
  if ($changed.ReturnValue -ne 0) { throw "无法迁移 PostgreSQL 服务启动路径（代码 $($changed.ReturnValue)）。" }
  return $true
}

function Write-NovoraInstallTarget {
  param(
    [Parameter(Mandatory=$true)][string]$Path,
    [Parameter(Mandatory=$true)][string]$AttemptId,
    [Parameter(Mandatory=$true)][string]$Version,
    [Parameter(Mandatory=$true)][string]$BuildId,
    [Parameter(Mandatory=$true)][string]$Directory,
    [Parameter(Mandatory=$true)][string]$VersionRoot,
    [Parameter(Mandatory=$true)][bool]$SelfTestPassed
  )
  $target = [ordered]@{
    schemaVersion = 1
    attemptId = $AttemptId
    targetVersion = $Version
    targetBuildId = $BuildId
    targetDirectory = $Directory
    targetVersionRoot = [IO.Path]::GetFullPath($VersionRoot)
    selfTestPassed = $SelfTestPassed
    updatedAt = (Get-Date).ToString('o')
  }
  Write-NovoraAtomicUtf8File -Path $Path -Content ($target | ConvertTo-Json -Depth 4)
  return [pscustomobject]$target
}

function Read-NovoraInstallTarget([string]$Path) {
  if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { throw '安装目标记录缺失，无法继续版本自检或激活。' }
  try { return [IO.File]::ReadAllText($Path) | ConvertFrom-Json }
  catch { throw '安装目标记录损坏，无法继续版本自检或激活。' }
}

function Assert-NovoraInstallTarget {
  param(
    [Parameter(Mandatory=$true)]$Target,
    [Parameter(Mandatory=$true)][string]$AttemptId,
    [Parameter(Mandatory=$true)][string]$Version,
    [Parameter(Mandatory=$true)][string]$BuildId,
    [Parameter(Mandatory=$true)][string]$Directory,
    [Parameter(Mandatory=$true)][string]$VersionRoot,
    [switch]$RequireSelfTest
  )
  $expectedRoot = [IO.Path]::GetFullPath($VersionRoot)
  $recordedRoot = try { [IO.Path]::GetFullPath([string]$Target.targetVersionRoot) } catch { '' }
  if ([int]$Target.schemaVersion -ne 1 -or
      -not ([string]$Target.attemptId).Equals($AttemptId, [StringComparison]::OrdinalIgnoreCase) -or
      [string]$Target.targetVersion -cne $Version -or
      [string]$Target.targetBuildId -cne $BuildId -or
      [string]$Target.targetDirectory -cne $Directory -or
      -not $recordedRoot.Equals($expectedRoot, [StringComparison]::OrdinalIgnoreCase)) {
    throw '安装目标记录与当前 attempt 或暂存 payload 不一致，拒绝继续。'
  }
  if ($RequireSelfTest -and $Target.selfTestPassed -ne $true) { throw '目标版本尚未通过静态自检，拒绝激活。' }
}

function Test-NovoraPublishedVersion {
  param(
    [Parameter(Mandatory=$true)][string]$VersionRoot,
    [Parameter(Mandatory=$true)][string]$StagingRoot,
    [Parameter(Mandatory=$true)][string[]]$ApplicationNames,
    [Parameter(Mandatory=$true)][string]$Version
  )
  if (-not (Test-Path -LiteralPath $VersionRoot -PathType Container)) { throw '目标版本目录缺失，静态自检失败。' }
  if (((Get-Item -LiteralPath $VersionRoot -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
    throw '目标版本目录是链接，静态自检失败。'
  }
  $expected = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
  foreach ($name in $ApplicationNames) {
    if (-not $expected.Add(([string]$name).Replace('\', '/'))) { throw '暂存应用文件清单包含重复路径，静态自检失败。' }
  }
  $actual = @(Get-NovoraVersionFileNames $VersionRoot)
  if ($actual.Count -ne $expected.Count -or @($actual | Where-Object { -not $expected.Contains([string]$_) }).Count -gt 0) {
    throw '目标版本目录文件集合与暂存 payload 不一致，静态自检失败。'
  }
  $publishedPackagePath = Join-Path $VersionRoot 'package.json'
  try { $publishedVersion = [string](([IO.File]::ReadAllText($publishedPackagePath) | ConvertFrom-Json).version) }
  catch { throw '目标版本 package.json 无法解析，静态自检失败。' }
  if ($publishedVersion -cne $Version) { throw '目标版本 package.json 版本不一致，静态自检失败。' }
  if (-not (Test-Path -LiteralPath (Join-Path $VersionRoot 'server-build\server\serve.js') -PathType Leaf)) {
    throw '目标版本缺少 server-build\server\serve.js，静态自检失败。'
  }
  foreach ($name in $ApplicationNames) {
    $source = Resolve-NovoraPayloadFile $StagingRoot ([string]$name)
    $destination = Join-Path $VersionRoot (([string]$name).Replace('/', '\'))
    if (-not (Test-Path -LiteralPath $destination -PathType Leaf) -or
        (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash -ne (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash) {
      throw "目标版本文件哈希与暂存 payload 不一致：$name"
    }
  }
}

$install = [IO.Path]::GetFullPath($InstallRoot).TrimEnd('\')
$stage = [IO.Path]::GetFullPath($StagingRoot).TrimEnd('\')
$stagePrefix = $stage + '\'
$manifestPath = Join-Path $stage 'payload-files.json'
if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) { throw '暂存 payload 缺少文件清单，未部署程序文件。' }
$names = [string[]]([IO.File]::ReadAllText($manifestPath) | ConvertFrom-Json)
$packagePath = Join-Path $stage 'package.json'
if (-not (Test-Path -LiteralPath $packagePath -PathType Leaf)) { throw '暂存 payload 缺少 package.json。' }
$version = [string](([IO.File]::ReadAllText($packagePath) | ConvertFrom-Json).version)
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw '暂存 payload 产品版本无效。' }
[string[]]$applicationNames = @($names | Where-Object { [string]$_ -match '^(?i:dist|server-build|node_modules|desktop)[\\/]' -or [string]$_ -match '^(?i:package\.json|package-lock\.json|NovoraServiceHost\.exe)$' })
if ($applicationNames.Count -eq 0) { throw '暂存 payload 缺少应用文件。' }
[Array]::Sort($applicationNames, [StringComparer]::Ordinal)
$hashInput = New-Object 'System.Collections.Generic.List[string]'
foreach ($name in $applicationNames) {
  $path = Resolve-NovoraPayloadFile $stage ([string]$name)
  if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "暂存应用文件缺失：$name" }
  $hashInput.Add(([string]$name).Replace('\', '/') + ':' + (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash)
}
$sha = [Security.Cryptography.SHA256]::Create()
try { $buildId = ([BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes(($hashInput -join "`n"))))).Replace('-', '').Substring(0, 12).ToLowerInvariant() }
finally { $sha.Dispose() }
$integrityManifest = Join-Path $stage 'payload-hashes.json'
if (Test-Path -LiteralPath $integrityManifest -PathType Leaf) {
  $integrity = [IO.File]::ReadAllText($integrityManifest) | ConvertFrom-Json
  if ($integrity.version -cne $version -or $integrity.buildId -cne $buildId) { throw '应用文件计算出的版本或 build ID 与载荷清单不符。' }
}
$versionDirectory = "versions\$version-$buildId"
$versionRoot = Join-Path $install $versionDirectory
$targetDirectory = $versionDirectory.Replace('\', '/')
$recoveryStatePath = Join-Path $DataRoot 'config\windows-install-recovery.json'
$recoveryState = if (Test-Path -LiteralPath $recoveryStatePath -PathType Leaf) { [IO.File]::ReadAllText($recoveryStatePath) | ConvertFrom-Json } else { $null }
$preservePostgres = $PreservePostgres -or ($recoveryState -and $recoveryState.preservePostgres -eq $true)
$journalPath = Join-Path $DataRoot 'config\windows-install-state.json'
if (-not (Test-Path -LiteralPath $journalPath -PathType Leaf)) { throw '安装状态记录缺失，未部署程序文件。' }
$journal = [IO.File]::ReadAllText($journalPath) | ConvertFrom-Json
$attemptId = [string]$journal.attemptId
if (-not $attemptId) { throw '安装状态缺少尝试编号，未部署程序文件。' }
$environmentAttemptId = [string]$env:NOVORA_ATTEMPT_ID
if ($environmentAttemptId -and -not $environmentAttemptId.Equals($attemptId, [StringComparison]::OrdinalIgnoreCase)) {
  throw '环境 attemptId 与安装状态记录不一致，拒绝继续。'
}
if ($recoveryState -and $recoveryState.attemptId -and
    -not ([string]$recoveryState.attemptId).Equals($attemptId, [StringComparison]::OrdinalIgnoreCase)) {
  throw '恢复记录 attemptId 与安装状态记录不一致，拒绝继续。'
}
if ($recoveryState -and $recoveryState.targetVersion -and [string]$recoveryState.targetVersion -cne $version) {
  throw '恢复记录目标版本与暂存 payload 不一致，拒绝继续。'
}
$allowedPhases = switch ($Mode) {
  'DeployAndActivate' { @('deploying') }
  'Deploy' { @('deploying') }
  'SelfTest' { @('version-deployed', 'version-self-tested') }
  'Activate' { @('database-migrated', 'files-switched') }
}
if ($journal.phase -notin $allowedPhases) { throw "安装状态不允许执行版本操作：$Mode。" }
$versionStaging = "$versionRoot.staging-$attemptId"
$targetStatePath = Join-Path $DataRoot 'config\windows-install-target.json'
if ($Mode -in @('DeployAndActivate', 'Deploy')) {
$postgresMigrationNames = @($names | Where-Object { [string]$_ -match '^(?i:runtime[\\/]postgres)[\\/]' })
$runtimePostgresRoot = Join-Path $install 'runtime\postgres'
# Phased full installs preserve the actual running PostgreSQL binary and its
# registration, including legacy layout. The legacy combined entry remains intact.
$migratePostgresRuntime = $Mode -eq 'DeployAndActivate' -and $preservePostgres -and $postgresMigrationNames.Count -gt 0 -and
  -not (Test-Path -LiteralPath (Join-Path $runtimePostgresRoot 'bin\pg_ctl.exe') -PathType Leaf)
if ($preservePostgres) { $names = @($names | Where-Object { [string]$_ -notmatch '^(?i:postgres|runtime[\\/]postgres)[\\/]' }) }
if ($names.Count -eq 0 -or 'payload-files.json' -notin $names) { throw '暂存 payload 文件清单无效，未部署程序文件。' }
$reuseVersionRoot = $false
if (Test-Path -LiteralPath $versionRoot -PathType Container) {
  $expectedVersionFiles = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
  foreach ($name in $applicationNames) {
    if (-not $expectedVersionFiles.Add(([string]$name).Replace('\', '/'))) { throw '暂存应用文件清单包含重复路径，拒绝复用目标版本目录。' }
  }
  $actualVersionFiles = @(Get-NovoraVersionFileNames $versionRoot)
  if ($actualVersionFiles.Count -ne $expectedVersionFiles.Count -or @($actualVersionFiles | Where-Object { -not $expectedVersionFiles.Contains([string]$_) }).Count -gt 0) {
    throw '目标版本目录文件集合与暂存 payload 不一致，拒绝复用或覆盖。'
  }
  foreach ($name in $applicationNames) {
    $source = Resolve-NovoraPayloadFile $stage ([string]$name)
    $destination = Join-Path $versionRoot (([string]$name).Replace('/', '\'))
    if (-not (Test-Path -LiteralPath $destination -PathType Leaf) -or
        (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash -ne (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash) {
      throw '目标版本目录与暂存 payload 不一致，拒绝复用或覆盖。'
    }
  }
  $reuseVersionRoot = $true
}
if (Test-Path -LiteralPath $versionStaging) { Remove-Item -LiteralPath $versionStaging -Recurse -Force }
$seen = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
$entries = New-Object 'System.Collections.Generic.List[object]'
foreach ($name in $names) {
  if (-not $seen.Add([string]$name)) { throw '暂存 payload 文件清单包含重复路径，未部署程序文件。' }
  $source = Resolve-NovoraPayloadFile $stage ([string]$name)
  if (-not $source.StartsWith($stagePrefix, [StringComparison]::OrdinalIgnoreCase) -or
      -not (Test-Path -LiteralPath $source -PathType Leaf)) { throw "暂存 payload 文件缺失或越界：$name；未部署程序文件。" }
  $isApplicationFile = $applicationNames -contains [string]$name
  if ($reuseVersionRoot -and $isApplicationFile) { continue }
  $destination = if ($isApplicationFile) {
    $relative = ([string]$name).Replace('/', '\')
    [IO.Path]::GetFullPath((Join-Path $versionStaging $relative))
  } else { Resolve-NovoraPayloadFile $install ([string]$name) }
  $parent = Split-Path -Parent $destination
  if (Test-Path -LiteralPath $parent -PathType Leaf) { throw "程序文件目标父路径已是文件：$name；未部署程序文件。" }
  $existing = if (Test-Path -LiteralPath $destination -PathType Leaf) { Get-Item -LiteralPath $destination } else { $null }
  $entries.Add([pscustomobject]@{
    Name = [string]$name
    Source = $source
    Destination = $destination
    Bytes = [Int64](Get-Item -LiteralPath $source).Length
    ExistingBytes = [Int64](Get-NovoraExistingPayloadBytes $existing)
  })
}

# Account for already committed net growth and the next same-directory partial file.
# Keep a fixed reserve for allocation rounding, filesystem metadata, and small races.
$requiredBytes = (Get-NovoraDeploymentSpaceRequirement $entries.ToArray()) + 64MB
$drive = New-Object IO.DriveInfo([IO.Path]::GetPathRoot($install))
if ($drive.AvailableFreeSpace -lt $requiredBytes) { throw "程序部署所需磁盘空间不足（至少需要 $requiredBytes 字节）；未部署程序文件。" }

$totalFiles = $entries.Count
$totalBytes = [Int64](($entries | Measure-Object -Property Bytes -Sum).Sum)
$processedFiles = 0
$processedBytes = 0L
$deployWatch = [Diagnostics.Stopwatch]::StartNew()
$lastReported = 0L
Write-NovoraProgress -Stage deploy -Item "校验完成，准备切换程序文件" -Current 0 -Total $totalFiles -ElapsedSeconds 0 -BytesCurrent 0 -BytesTotal $totalBytes -FilesCurrent 0 -FilesTotal $totalFiles
foreach ($entry in $entries) {
  $destination = $entry.Destination
  New-Item -ItemType Directory -Force -Path (Split-Path -Parent $destination) | Out-Null
  $temporary = "$destination.novora-$attemptId.partial"
  $previous = "$destination.novora-$attemptId.previous"
  try {
    $inputStream = $null
    $outputStream = $null
    try {
      $inputStream = [IO.File]::OpenRead($entry.Source)
      $outputStream = [IO.File]::Open($temporary, [IO.FileMode]::Create, [IO.FileAccess]::Write, [IO.FileShare]::None)
      $buffer = New-Object byte[] (1024 * 1024)
      $currentFileBytes = 0L
      while (($read = $inputStream.Read($buffer, 0, $buffer.Length)) -gt 0) {
        $outputStream.Write($buffer, 0, $read)
        $currentFileBytes += $read
        $now = $deployWatch.ElapsedMilliseconds
        if ($now - $lastReported -ge 500) {
          $doneBytes = $processedBytes + $currentFileBytes
          Write-NovoraProgress -Stage deploy -Item "正在部署 $($entry.Name)（文件 $($processedFiles + 1) / $totalFiles）" -Current $processedFiles -Total $totalFiles -ElapsedSeconds ([int]$deployWatch.Elapsed.TotalSeconds) -BytesCurrent $doneBytes -BytesTotal $totalBytes -FilesCurrent ($processedFiles + 1) -FilesTotal $totalFiles
          $lastReported = $now
        }
      }
      $outputStream.Flush()
    } finally {
      if ($outputStream) { $outputStream.Dispose() }
      if ($inputStream) { $inputStream.Dispose() }
    }
    $sourceMetadata = Get-Item -LiteralPath $entry.Source
    [IO.File]::SetCreationTimeUtc($temporary, $sourceMetadata.CreationTimeUtc)
    [IO.File]::SetLastWriteTimeUtc($temporary, $sourceMetadata.LastWriteTimeUtc)
    if ($applicationNames -contains $entry.Name) {
      # Version payload is built privately and published as a directory after every file is copied.
      [IO.File]::Move($temporary, $destination)
    } elseif (Test-Path -LiteralPath $destination -PathType Leaf) {
      [IO.File]::Replace($temporary, $destination, $previous, $true)
      if (Test-Path -LiteralPath $previous -PathType Leaf) { Remove-Item -LiteralPath $previous -Force }
    } else {
      [IO.File]::Move($temporary, $destination)
    }
    [IO.File]::SetAttributes($destination, $sourceMetadata.Attributes)
  } finally {
    if (Test-Path -LiteralPath $temporary -PathType Leaf) { Remove-Item -LiteralPath $temporary -Force }
    if (Test-Path -LiteralPath $previous -PathType Leaf) { Remove-Item -LiteralPath $previous -Force }
  }
  $processedFiles++
  $processedBytes += [Int64]$entry.Bytes
  if ($processedFiles -eq $totalFiles -or $deployWatch.ElapsedMilliseconds - $lastReported -ge 500) {
    Write-NovoraProgress -Stage deploy -Item "正在部署 $($entry.Name)（文件 $processedFiles / $totalFiles）" -Current $processedFiles -Total $totalFiles -ElapsedSeconds ([int]$deployWatch.Elapsed.TotalSeconds) -BytesCurrent $processedBytes -BytesTotal $totalBytes -FilesCurrent $processedFiles -FilesTotal $totalFiles
    $lastReported = $deployWatch.ElapsedMilliseconds
  }
}
$publishedPostgresRuntime = $false
if ($migratePostgresRuntime) {
  if (Test-Path -LiteralPath $runtimePostgresRoot) { throw 'PostgreSQL 稳定运行时目录已存在但不完整，拒绝覆盖。' }
  $postgresMigrationStaging = "$runtimePostgresRoot.staging-$attemptId"
  $runtimeParent = Split-Path -Parent $runtimePostgresRoot
  New-Item -ItemType Directory -Force -Path $runtimeParent | Out-Null
  Get-ChildItem -LiteralPath $runtimeParent -Directory -Filter 'postgres.staging-*' -ErrorAction SilentlyContinue | Remove-Item -Recurse -Force
  New-Item -ItemType Directory -Force -Path $postgresMigrationStaging | Out-Null
  foreach ($name in $postgresMigrationNames) {
    $source = Resolve-NovoraPayloadFile $stage ([string]$name)
    $relative = ([string]$name).Replace('/', '\').Substring('runtime\postgres\'.Length)
    $destination = Join-Path $postgresMigrationStaging $relative
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $destination) | Out-Null
    Copy-Item -LiteralPath $source -Destination $destination -Force
    if ((Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash -ne (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash) {
      throw "PostgreSQL 稳定运行时迁移校验失败：$name"
    }
  }
  if (-not (Test-Path -LiteralPath (Join-Path $postgresMigrationStaging 'bin\pg_ctl.exe') -PathType Leaf)) { throw 'PostgreSQL 稳定运行时迁移缺少 pg_ctl.exe。' }
  [IO.Directory]::Move($postgresMigrationStaging, $runtimePostgresRoot)
  $publishedPostgresRuntime = $true
}
if ($Mode -eq 'DeployAndActivate' -and $preservePostgres -and (Test-Path -LiteralPath (Join-Path $runtimePostgresRoot 'bin\pg_ctl.exe') -PathType Leaf)) {
  try { [void](Set-NovoraPostgresRuntimeServicePath -InstallRoot $install -DataRoot $DataRoot) }
  catch {
    if ($publishedPostgresRuntime -and (Test-Path -LiteralPath $runtimePostgresRoot -PathType Container)) {
      Remove-Item -LiteralPath $runtimePostgresRoot -Recurse -Force
    }
    throw
  }
}
if (-not $reuseVersionRoot) {
  [IO.Directory]::Move($versionStaging, $versionRoot)
}
  Write-NovoraInstallTarget -Path $targetStatePath -AttemptId $attemptId -Version $version -BuildId $buildId -Directory $targetDirectory -VersionRoot $versionRoot -SelfTestPassed $false | Out-Null
  Update-NovoraInstallJournal -DataRoot $DataRoot -Phase 'version-deployed' -AttemptId $attemptId | Out-Null
  if ($Mode -eq 'Deploy') {
    Write-NovoraProgress -Stage deploy -Item "目标版本目录已发布（$totalFiles / $totalFiles）" -Status succeeded -Current $totalFiles -Total $totalFiles -ElapsedSeconds ([int]$deployWatch.Elapsed.TotalSeconds) -BytesCurrent $totalBytes -BytesTotal $totalBytes -FilesCurrent $totalFiles -FilesTotal $totalFiles
    return
  }
}

if ($Mode -in @('DeployAndActivate', 'SelfTest')) {
  $target = Read-NovoraInstallTarget -Path $targetStatePath
  Assert-NovoraInstallTarget -Target $target -AttemptId $attemptId -Version $version -BuildId $buildId -Directory $targetDirectory -VersionRoot $versionRoot
  Test-NovoraPublishedVersion -VersionRoot $versionRoot -StagingRoot $stage -ApplicationNames $applicationNames -Version $version
  Write-NovoraInstallTarget -Path $targetStatePath -AttemptId $attemptId -Version $version -BuildId $buildId -Directory $targetDirectory -VersionRoot $versionRoot -SelfTestPassed $true | Out-Null
  Update-NovoraInstallJournal -DataRoot $DataRoot -Phase 'version-self-tested' -AttemptId $attemptId | Out-Null
  if ($Mode -eq 'SelfTest') {
    Write-NovoraProgress -Stage deploy -Item '目标版本静态自检通过' -Status succeeded
    return
  }
}

$target = Read-NovoraInstallTarget -Path $targetStatePath
Assert-NovoraInstallTarget -Target $target -AttemptId $attemptId -Version $version -BuildId $buildId -Directory $targetDirectory -VersionRoot $versionRoot -RequireSelfTest
$pointerPath = Join-Path $install 'active-version.json'
$pointerTemp = "$pointerPath.$attemptId.tmp"
$pointer = [ordered]@{ version = $version; directory = $targetDirectory; buildId = $buildId }
if (@($applicationNames | Where-Object { $_ -match '^desktop[\\/]NovoraLauncher\.exe$' }).Count) {
  $pointer.clientDirectory = $targetDirectory + '/desktop'
}
$pointerJson = $pointer | ConvertTo-Json -Compress
[IO.File]::WriteAllText($pointerTemp, $pointerJson, (New-Object Text.UTF8Encoding($false)))
if (Test-Path -LiteralPath $pointerPath -PathType Leaf) { [IO.File]::Replace($pointerTemp, $pointerPath, [NullString]::Value) }
else { [IO.File]::Move($pointerTemp, $pointerPath) }
Update-NovoraInstallJournal -DataRoot $DataRoot -Phase 'files-switched' -AttemptId $attemptId | Out-Null
if ($Mode -eq 'DeployAndActivate') {
  Write-NovoraProgress -Stage deploy -Item "程序文件已部署（$totalFiles / $totalFiles）" -Status succeeded -Current $totalFiles -Total $totalFiles -ElapsedSeconds ([int]$deployWatch.Elapsed.TotalSeconds) -BytesCurrent $totalBytes -BytesTotal $totalBytes -FilesCurrent $totalFiles -FilesTotal $totalFiles
} else {
  Write-NovoraProgress -Stage deploy -Item '目标版本已激活' -Status succeeded
}
