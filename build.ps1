#requires -Version 7.0
[CmdletBinding()]
param(
  [string]$SourceRoot = $env:NOVORA_SOURCE_ROOT,
  [string]$OutputRoot,
  [string]$NodeVersion = "24.18.0",
  [ValidatePattern('^\d+\.\d+(?:\.\d+)?$')][string]$PostgresVersion = "16.10",
  [string]$UpdateTrustFile,
  [string]$FullInstallSigningKeyFile,
  [string]$DatabaseMigrationDirectory,
  [ValidateSet('PikaNova/Novora', 'PikaNova/Novora-future')][string]$SourceRepository = 'PikaNova/Novora'
)
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.IO.Compression.FileSystem
$scriptRoot = Split-Path -Parent $PSCommandPath
$repoRoot = (Resolve-Path $scriptRoot).Path
if ([string]::IsNullOrWhiteSpace($SourceRoot)) { throw 'Pass -SourceRoot or set NOVORA_SOURCE_ROOT to a Novora source checkout.' }
$sourceRoot = (Resolve-Path -LiteralPath $SourceRoot -ErrorAction Stop).Path
if (-not (Test-Path -LiteralPath (Join-Path $sourceRoot 'package.json'))) { throw "SourceRoot is not a Novora source checkout: $sourceRoot" }
. (Join-Path $scriptRoot 'install-database-common.ps1')
$migrationBytes = @{}
$migrationScripts = @()
if ($PSBoundParameters.ContainsKey('DatabaseMigrationDirectory')) {
  $migrationSource = Get-Item -LiteralPath $DatabaseMigrationDirectory -Force
  if (-not $migrationSource.PSIsContainer -or ($migrationSource.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw 'DatabaseMigrationDirectory 必须指向普通目录。'
  }
  $migrationFiles = @(Get-ChildItem -LiteralPath $migrationSource.FullName -Force)
  if ($migrationFiles.Count -lt 1 -or $migrationFiles.Count -gt 16) { throw '请提供 1–16 个已评审迁移 SQL；无迁移时不要指定 DatabaseMigrationDirectory。' }
  foreach ($sql in $migrationFiles) {
    if ($sql.PSIsContainer -or ($sql.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        $sql.Name -cnotmatch '\A[0-9]{4}_[a-z][a-z0-9_]{0,47}\.sql\z' -or $sql.Length -gt 8192) {
      throw "无效的迁移 SQL：$($sql.Name)"
    }
    $bytes = [IO.File]::ReadAllBytes($sql.FullName)
    ConvertFrom-NovoraMigrationSql -Bytes $bytes | Out-Null
    $migrationBytes[$sql.BaseName] = $bytes
  }
  [string[]]$ids = @($migrationBytes.Keys)
  [Array]::Sort($ids, [StringComparer]::Ordinal)
  $migrationScripts = @(foreach ($id in $ids) { [ordered]@{ id = $id; path = "database-migrations/$id.sql" } })
}
$databaseMigration = [ordered]@{ mode = if ($migrationScripts.Count) { 'compatible' } else { 'none' }; scripts = $migrationScripts }
if ([string]::IsNullOrWhiteSpace($OutputRoot)) { $OutputRoot = Join-Path $repoRoot "artifacts\windows" }
$OutputRoot = if ([IO.Path]::IsPathRooted($OutputRoot)) { [IO.Path]::GetFullPath($OutputRoot) } else { [IO.Path]::GetFullPath((Join-Path (Get-Location) $OutputRoot)) }
function Assert-BuildDirectory([string]$Path) {
  $resolved = [IO.Path]::GetFullPath($Path)
  $prefix = $OutputRoot.TrimEnd('\') + '\'
  if (-not $resolved.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { throw "Build directory is outside OutputRoot: $resolved" }
}

function Publish-NovoraStableSingleFile([string]$ProjectPath, [string]$ExpectedExeName, [string]$DestinationPath, [string]$ComponentName) {
  if (-not (Test-Path -LiteralPath $ProjectPath -PathType Leaf)) {
    throw "$ComponentName project is missing: $ProjectPath"
  }

  $publishRoot = Join-Path ([IO.Path]::GetTempPath()) ("novora-$([Guid]::NewGuid().ToString('N'))")
  New-Item -ItemType Directory -Force -Path $publishRoot | Out-Null
  try {
    & dotnet publish $ProjectPath -c Release -r win-x64 --self-contained true `
      -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
      -p:DebugType=None -p:DebugSymbols=false -o $publishRoot
    if ($LASTEXITCODE -ne 0) { throw "Publishing $ComponentName failed with exit code $LASTEXITCODE." }

    $publishedExe = Join-Path $publishRoot $ExpectedExeName
    if (-not (Test-Path -LiteralPath $publishedExe -PathType Leaf)) {
      throw "Published $ComponentName is missing $ExpectedExeName."
    }
    $sidecars = @(Get-ChildItem -LiteralPath $publishRoot -Force | Where-Object { $_.Name -ne $ExpectedExeName })
    if ($sidecars.Count -gt 0) {
      throw "$ComponentName must publish as one self-contained executable; unexpected output: $($sidecars.Name -join ', ')."
    }
    $destinationDirectory = Split-Path -Parent $DestinationPath
    New-Item -ItemType Directory -Force -Path $destinationDirectory | Out-Null
    Copy-Item -LiteralPath $publishedExe -Destination $DestinationPath -Force
  } finally {
    $resolvedPublishRoot = [IO.Path]::GetFullPath($publishRoot)
    $tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\', '/')
    if (-not [IO.Path]::GetDirectoryName($resolvedPublishRoot).Equals($tempRoot, [StringComparison]::OrdinalIgnoreCase) -or
        [IO.Path]::GetFileName($resolvedPublishRoot) -cnotmatch '\Anovora-[0-9a-f]{32}\z') {
      throw "Unsafe stable publish cleanup path: $resolvedPublishRoot"
    }
    Remove-Item -LiteralPath $resolvedPublishRoot -Recurse -Force -ErrorAction SilentlyContinue
  }
}
$updateTrustText = $null
if ($UpdateTrustFile) {
  $trustSource = (Resolve-Path -LiteralPath $UpdateTrustFile -ErrorAction Stop).Path
  $updateTrustText = [IO.File]::ReadAllText($trustSource)
  $trust = $updateTrustText | ConvertFrom-Json
  if ($trust.repository -ne 'PikaNova/Novora' -or -not $trust.publicKeyPem -or $trust.publicKeyPem -notmatch 'BEGIN PUBLIC KEY') { throw '更新信任配置必须包含 PikaNova/Novora repository 和公钥。' }
  $authorUri = $null
  $authorHosts = @('update.novorahub.top', 'telemetry.novorahub.top')
  if (-not $trust.authorBaseUrl -or -not [Uri]::TryCreate([string]$trust.authorBaseUrl, [UriKind]::Absolute, [ref]$authorUri) -or
      $authorUri.Scheme -ne 'https' -or $authorHosts -notcontains $authorUri.Host -or $authorUri.Port -ne 443 -or
      $authorUri.AbsolutePath -ne '/' -or $authorUri.UserInfo -or $authorUri.Query -or $authorUri.Fragment) {
    throw '作者端更新地址必须是 https://update.novorahub.top/（兼容 https://telemetry.novorahub.top/），且不能包含凭据、额外路径、查询参数或片段。'
  }

}
$stage = Join-Path $OutputRoot "stage"
Assert-BuildDirectory $stage
Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force -Path $stage, "$stage\runtime", "$stage\runtime\postgres", "$stage\server-build", "$stage\config" | Out-Null

# package.json is the only release-version source: it is stamped into the staged scripts and
# passed to Inno Setup, so no installer artifact carries a hand-maintained version.
$releaseVersion = [string]([IO.File]::ReadAllText((Join-Path $sourceRoot "package.json")) | ConvertFrom-Json).version
if ($releaseVersion -notmatch '^\d+\.\d+\.\d+$') { throw "package.json version must be major.minor.patch, got: $releaseVersion" }
$commit = 'unknown'
try { $commit = (& git -C $sourceRoot rev-parse --short=12 HEAD 2>$null).Trim(); if (-not $commit) { $commit = 'unknown' } } catch { }
$sourceDirty = $false
try { $sourceDirty = @(& git -C $sourceRoot status --porcelain 2>$null).Count -gt 0 } catch { }

Push-Location $sourceRoot
try {
  npm ci
  if ($LASTEXITCODE -ne 0) { throw "npm ci failed." }
  $env:VITE_SPEED_INSIGHTS = "false"
  npm run build
  if ($LASTEXITCODE -ne 0) { throw "Web build failed." }
  npm run serve:build
  if ($LASTEXITCODE -ne 0) { throw "Server build failed." }
} finally { Pop-Location }

# Build the WebView2 control-center UI before publishing the native host. The Vite
# project writes directly to Novora.ControlCenter/Web, which the project file packages.
$controlCenterWebRoot = Join-Path $scriptRoot 'controlcenter-web'
if (-not (Test-Path -LiteralPath (Join-Path $controlCenterWebRoot 'package.json'))) {
  throw "Control center web source is missing: $controlCenterWebRoot"
}
Push-Location $controlCenterWebRoot
try {
  npm ci
  if ($LASTEXITCODE -ne 0) { throw "Control center web npm ci failed." }
  npm run build
  if ($LASTEXITCODE -ne 0) { throw "Control center web build failed." }
} finally { Pop-Location }
$controlCenterWebOutput = Join-Path $scriptRoot 'Novora.ControlCenter\Web'
if (-not (Test-Path -LiteralPath (Join-Path $controlCenterWebOutput 'index.html'))) {
  throw "Control center web build did not produce $controlCenterWebOutput\index.html"
}

Copy-Item "$sourceRoot\dist" "$stage\dist" -Recurse
Copy-Item "$sourceRoot\server-build\*" "$stage\server-build" -Recurse -Force
Copy-Item "$sourceRoot\package.json" "$stage\package.json"
Copy-Item "$sourceRoot\package-lock.json" "$stage\package-lock.json"
npm ci --omit=dev --prefix $stage
if ($LASTEXITCODE -ne 0) { throw "Publishing Windows payload failed." }

$serviceProject = Join-Path $scriptRoot "Novora.ServiceHost\Novora.ServiceHost.csproj"
dotnet publish $serviceProject -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o $stage
if ($LASTEXITCODE -ne 0) { throw "Publishing Windows payload failed." }

$trayProject = Join-Path $scriptRoot "Novora.Tray\Novora.Tray.csproj"
dotnet publish $trayProject -c Release -r win-x64 --self-contained true -p:Version=$releaseVersion -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o "$stage\desktop\tray"
if ($LASTEXITCODE -ne 0) { throw "Publishing Windows payload failed." }
Copy-Item "$scriptRoot\Assets\favicon.ico" "$stage\desktop\tray\favicon.ico" -Force
Copy-Item "$scriptRoot\Assets\favicon.ico" "$stage\favicon.ico" -Force
$launcherProject = Join-Path $scriptRoot "Novora.ControlCenter\Novora.ControlCenter.csproj"
dotnet publish $launcherProject -c Release -r win-x64 --self-contained true -p:Version=$releaseVersion -p:PublishSingleFile=false -p:IncludeNativeLibrariesForSelfExtract=false -o "$stage\desktop"
if ($LASTEXITCODE -ne 0) { throw "Publishing Windows payload failed." }
$updaterProject = Join-Path $scriptRoot 'Novora.Updater\Novora.Updater.csproj'
$signatureRequired = if ($FullInstallSigningKeyFile) { 'true' } else { 'false' }
dotnet publish $updaterProject -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true "-p:RequireFullInstallSignature=$signatureRequired" -o "$stage\updater"
if ($LASTEXITCODE -ne 0) { throw 'Publishing Windows updater failed.' }
$updateHelperProject = Join-Path $scriptRoot 'Novora.UpdateHelper\Novora.UpdateHelper.csproj'
dotnet publish $updateHelperProject -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o "$stage\updater"
if ($LASTEXITCODE -ne 0) { throw 'Publishing Windows update helper failed.' }
if (-not (Test-Path -LiteralPath "$stage\updater\NovoraUpdateHelper.exe")) { throw 'Published Windows update helper is missing.' }
# Phase 3 stable launchers live at the install root and must not depend on a version directory.
$recoveryProject = Join-Path $scriptRoot 'Novora.Recovery\Novora.Recovery.csproj'
Publish-NovoraStableSingleFile $recoveryProject 'NovoraRecovery.exe' (Join-Path $stage 'NovoraRecovery.exe') 'Novora Recovery launcher'
$uninstallerProject = Join-Path $scriptRoot 'Novora.Uninstaller\Novora.Uninstaller.csproj'
Publish-NovoraStableSingleFile $uninstallerProject 'NovoraUninstall.exe' (Join-Path $stage 'NovoraUninstall.exe') 'Novora stable uninstaller'
$clientEntryProject = Join-Path $scriptRoot 'Novora.ClientEntry\Novora.ClientEntry.csproj'
Publish-NovoraStableSingleFile $clientEntryProject 'NovoraLauncher.exe' (Join-Path $stage 'NovoraLauncher.exe') 'Novora stable desktop entry'


if ($updateTrustText) { [IO.File]::WriteAllText((Join-Path $stage 'updater\trust.json'), $updateTrustText, (New-Object Text.UTF8Encoding($false))) }

New-Item -ItemType Directory -Force -Path "$stage\assets\icons" | Out-Null
Copy-Item "$scriptRoot\Assets\*" "$stage\assets\icons" -Recurse -Force

$nodeZip = Join-Path $OutputRoot "node-v$NodeVersion-win-x64.zip"
$nodeUrl = "https://nodejs.org/dist/v$NodeVersion/node-v$NodeVersion-win-x64.zip"
function Test-ZipArchive([string]$Path) {
  if (-not (Test-Path $Path)) { return $false }
  try {
    $archive = [System.IO.Compression.ZipFile]::OpenRead($Path)
    $archive.Dispose()
    return $true
  } catch { return $false }
}
function Test-WindowsExecutable([string]$Path) {
  if (-not (Test-Path -LiteralPath $Path)) { return $false }
  try {
    $stream = [IO.File]::OpenRead($Path)
    try {
      if ($stream.Length -lt 100MB) { return $false }
      return ($stream.ReadByte() -eq 0x4D -and $stream.ReadByte() -eq 0x5A)
    } finally { $stream.Dispose() }
  } catch { return $false }
}
if (-not (Test-ZipArchive $nodeZip)) {
  Remove-Item $nodeZip -Force -ErrorAction SilentlyContinue
  Start-BitsTransfer -Source $nodeUrl -Destination $nodeZip
}
$nodeExtract = Join-Path $OutputRoot "node-extract"
Assert-BuildDirectory $nodeExtract
Remove-Item $nodeExtract -Recurse -Force -ErrorAction SilentlyContinue
$null = New-Item -ItemType Directory -Force -Path $nodeExtract
tar.exe -xf $nodeZip -C $nodeExtract
if ($LASTEXITCODE -ne 0) { throw "Failed to extract the Node.js runtime archive." }
Copy-Item (Join-Path $nodeExtract "node-v$NodeVersion-win-x64\node.exe") "$stage\runtime\node.exe"

$postgresZip = Join-Path $OutputRoot "postgresql-$PostgresVersion-1-windows-x64-binaries.zip"
$postgresUrl = "https://get.enterprisedb.com/postgresql/postgresql-$PostgresVersion-1-windows-x64-binaries.zip"
if (-not (Test-ZipArchive $postgresZip)) {
  Remove-Item $postgresZip -Force -ErrorAction SilentlyContinue
  Start-BitsTransfer -Source $postgresUrl -Destination $postgresZip
}
$postgresExtract = Join-Path $OutputRoot "postgres-extract"
Assert-BuildDirectory $postgresExtract
Remove-Item $postgresExtract -Recurse -Force -ErrorAction SilentlyContinue
$null = New-Item -ItemType Directory -Force -Path $postgresExtract
tar.exe -xf $postgresZip -C $postgresExtract
if ($LASTEXITCODE -ne 0) { throw "Failed to extract the PostgreSQL runtime archive." }
$postgresPayload = Get-ChildItem $postgresExtract -Directory | Select-Object -First 1
if (-not $postgresPayload) { throw "PostgreSQL payload is empty after extraction." }
foreach ($runtimeDirectory in @('bin', 'lib', 'share')) {
  $sourceDirectory = Join-Path $postgresPayload.FullName $runtimeDirectory
  if (-not (Test-Path $sourceDirectory)) { throw "PostgreSQL payload is missing $runtimeDirectory." }
  Copy-Item $sourceDirectory -Destination (Join-Path $stage 'runtime\postgres') -Recurse -Force
}

$vcRedist = Join-Path $OutputRoot "vc_redist.x64.exe"
if (-not (Test-Path $vcRedist)) {
  Start-BitsTransfer -Source "https://aka.ms/vs/17/release/vc_redist.x64.exe" -Destination $vcRedist
}
Copy-Item $vcRedist $stage

# Bundle Microsoft's Evergreen Standalone x64 installer so target machines stay offline.
# The cache is reused on subsequent builds to keep the selected runtime reproducible.
$webView2RuntimeInstaller = Join-Path $OutputRoot 'webview2-runtime-installer.exe'
$webView2RuntimeUrl = 'https://go.microsoft.com/fwlink/?linkid=2124701'
if (-not (Test-WindowsExecutable $webView2RuntimeInstaller)) {
  Remove-Item $webView2RuntimeInstaller -Force -ErrorAction SilentlyContinue
  Start-BitsTransfer -Source $webView2RuntimeUrl -Destination $webView2RuntimeInstaller
}
if (-not (Test-WindowsExecutable $webView2RuntimeInstaller)) {
  throw "Downloaded WebView2 Evergreen Standalone x64 installer is not a Windows executable: $webView2RuntimeInstaller"
}
Copy-Item $webView2RuntimeInstaller (Join-Path $stage 'webview2-runtime-installer.exe') -Force

Copy-Item "$scriptRoot\service-operation.ps1", "$scriptRoot\operation-progress.ps1", "$scriptRoot\stop-running-clients.ps1", "$scriptRoot\install-runner.ps1", "$scriptRoot\prepare-install.ps1", "$scriptRoot\install-recovery.ps1", "$scriptRoot\restore-install-services.ps1", "$scriptRoot\deploy-staged-payload.ps1", "$scriptRoot\repair-install.ps1", "$scriptRoot\install.ps1", "$scriptRoot\initialize.ps1", "$scriptRoot\provision-services.ps1", "$scriptRoot\inspect.ps1", "$scriptRoot\shortcuts.ps1", "$scriptRoot\launch-setup.ps1", "$scriptRoot\uninstall.ps1", "$scriptRoot\status.ps1", "$scriptRoot\backup.ps1", "$scriptRoot\validate-backup.ps1", "$scriptRoot\remove-backup.ps1", "$scriptRoot\restore-backup.ps1" $stage
Copy-Item "$scriptRoot\install-database-common.ps1", "$scriptRoot\migrate-install-database.ps1" $stage
if ($migrationScripts.Count) {
  New-Item -ItemType Directory -Path (Join-Path $stage 'database-migrations') | Out-Null
  foreach ($migration in $migrationScripts) {
    [IO.File]::WriteAllBytes((Join-Path $stage $migration.path), $migrationBytes[$migration.id])
  }
}

# Stamp the release version into the staged helper. Inno embeds the staged copy of
# operation-progress.ps1 for its pre-install step, so the version must be resolved here
# rather than left as a literal in the scripts.
$versionMarker = "(NovoraProductVersion = ')[^']*(')"
$helperPath = Join-Path $stage "operation-progress.ps1"
$helperText = [IO.File]::ReadAllText($helperPath)
if ([regex]::Matches($helperText, $versionMarker).Count -ne 1) { throw "operation-progress.ps1 must hold exactly one injectable version marker." }
# Keep the BOM: Windows PowerShell 5.1 decodes a BOM-less script with the ANSI code page and
# this helper contains Chinese labels, so dropping it would break parsing of the payload.
[IO.File]::WriteAllText($helperPath, [regex]::Replace($helperText, $versionMarker, ('${1}' + $releaseVersion + '${2}')), (New-Object Text.UTF8Encoding($true)))
if (([IO.File]::ReadAllText($helperPath)) -notmatch [regex]::Escape("`$script:NovoraProductVersion = '$releaseVersion'")) { throw "Failed to stamp the release version into $helperPath." }
$postgresVersionMarker = "(?m)^(\`$script:NovoraPostgresVersion = ')[^']*(')"
$helperText = [IO.File]::ReadAllText($helperPath)
if ([regex]::Matches($helperText, $postgresVersionMarker).Count -ne 1) { throw "operation-progress.ps1 must hold exactly one injectable PostgreSQL version marker." }
[IO.File]::WriteAllText($helperPath, [regex]::Replace($helperText, $postgresVersionMarker, ('${1}' + $PostgresVersion + '${2}')), (New-Object Text.UTF8Encoding($true)))
if (([IO.File]::ReadAllText($helperPath)) -notmatch [regex]::Escape("`$script:NovoraPostgresVersion = '$PostgresVersion'")) { throw "Failed to stamp PostgreSQL version into $helperPath." }

$buildInfo = [ordered]@{
  productVersion = $releaseVersion
  commit = if ($sourceDirty) { "${commit}-dirty" } else { $commit }
  builtAt = (Get-Date).ToUniversalTime().ToString('o')
  nodeVersion = $NodeVersion
  postgresVersion = $PostgresVersion
  webView2Runtime = 'Evergreen Standalone x64'
  sourceRepository = $SourceRepository
  phase3 = [ordered]@{
    stableRootExecutables = @('NovoraRecovery.exe', 'NovoraUninstall.exe')
    stableDesktopEntry = 'NovoraLauncher.exe'
    vmAcceptance = 'not-run-by-builder'
  }
}
[IO.File]::WriteAllText((Join-Path $stage 'build-info.json'), ($buildInfo | ConvertTo-Json), (New-Object Text.UTF8Encoding($false)))

$payloadFiles = @(Get-ChildItem -LiteralPath $stage -File -Recurse | ForEach-Object { $_.FullName.Substring($stage.TrimEnd('\').Length + 1) }) + @('payload-files.json')
$payloadFiles = @($payloadFiles | Sort-Object -Unique)
[IO.File]::WriteAllText((Join-Path $stage 'payload-files.json'), ($payloadFiles | ConvertTo-Json), (New-Object Text.UTF8Encoding($false)))
$payloadHashes = @(foreach ($relative in $payloadFiles) {
  $file = Join-Path $stage $relative.Replace('/', '\\')
  [ordered]@{ path = $relative; sha256 = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant() }
})
# Keep this application-only selection aligned with deploy-staged-payload.ps1.
# Stable root tools remain in the full integrity manifest, not the version directory.
[string[]]$applicationPaths = @($payloadFiles | Where-Object { $_ -match '^(?i:dist|server-build|node_modules|desktop)[\\/]' -or $_ -match '^(?i:package\.json|package-lock\.json|NovoraServiceHost\.exe)$' })
[Array]::Sort($applicationPaths, [StringComparer]::Ordinal)
$hashByPath = @{}
foreach ($file in $payloadHashes) { $hashByPath[$file.path] = $file.sha256.ToUpperInvariant() }
$buildIdInput = ($applicationPaths | ForEach-Object { $_.Replace('\','/') + ':' + $hashByPath[$_] }) -join "`n"
$buildId = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($buildIdInput))).Substring(0,12).ToLowerInvariant()
$hashManifest = [ordered]@{ format = 1; targetProduct = 'PikaNova/Novora'; version = $releaseVersion; buildId = $buildId; databaseMigration = $databaseMigration; files = $payloadHashes }
$hashManifestPath = Join-Path $stage 'payload-hashes.json'
$manifestBytes = [Text.Encoding]::UTF8.GetBytes(($hashManifest | ConvertTo-Json -Depth 4))
[IO.File]::WriteAllBytes($hashManifestPath, $manifestBytes)
if ($FullInstallSigningKeyFile) {
  $keyPath = (Resolve-Path -LiteralPath $FullInstallSigningKeyFile).Path
  $signer = [Security.Cryptography.RSA]::Create()
  $verifier = [Security.Cryptography.RSA]::Create()
  try {
    $signer.ImportFromPem([IO.File]::ReadAllText($keyPath))
    $verifier.ImportFromPem([IO.File]::ReadAllText((Join-Path $scriptRoot 'Assets\full-install-release-public.pem')))
    $algorithm = [Security.Cryptography.HashAlgorithmName]::SHA256
    $padding = [Security.Cryptography.RSASignaturePadding]::Pkcs1
    $signature = $signer.SignData($manifestBytes, $algorithm, $padding)
    if (-not $verifier.VerifyData($manifestBytes, $signature, $algorithm, $padding)) { throw '完整安装签名密钥与发行公钥不匹配。' }
    [IO.File]::WriteAllBytes((Join-Path $stage 'payload-hashes.sig'), $signature)
  } finally { $signer.Dispose(); $verifier.Dispose() }
} else {
  Write-Warning '完整安装载荷未使用发行密钥签名；产物仅供开发测试。'
}

# Existing-install upgrades transfer one archive into ProgramData first. The visible
# updater expands it while reporting file progress; fresh installs still use direct Inno copy.
$payloadArchive = Join-Path $OutputRoot 'installer-payload.zip'
if (Test-Path -LiteralPath $payloadArchive) { Remove-Item -LiteralPath $payloadArchive -Force }
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$payloadFilesToArchive = @(Get-ChildItem -LiteralPath $stage -File -Recurse)
$archiveStream = [IO.File]::Open($payloadArchive, [IO.FileMode]::CreateNew, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
try {
  $archive = [IO.Compression.ZipArchive]::new($archiveStream, [IO.Compression.ZipArchiveMode]::Create, $true)
  try {
    foreach ($file in $payloadFilesToArchive) {
      $relativePath = $file.FullName.Substring($stage.TrimEnd('\').Length + 1).Replace('\', '/')
      $entry = $archive.CreateEntry($relativePath, [IO.Compression.CompressionLevel]::Optimal)
      $inputStream = [IO.File]::OpenRead($file.FullName)
      try {
        $outputStream = $entry.Open()
        try { $inputStream.CopyTo($outputStream) } finally { $outputStream.Dispose() }
      } finally { $inputStream.Dispose() }
    }
  } finally { $archive.Dispose() }
} finally { $archiveStream.Dispose() }
Write-Host "Existing-install payload archive staged at $payloadArchive"
Write-Host "Windows payload staged at $stage"
Write-Host "Bundled Node.js $NodeVersion and PostgreSQL $PostgresVersion are included in the payload."

$compiler = Get-Command iscc.exe -ErrorAction SilentlyContinue
if (-not $compiler) {
  $knownCompilerPaths = @(
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
  )
  $compilerPath = $knownCompilerPaths | Where-Object { Test-Path $_ } | Select-Object -First 1
  if ($compilerPath) { $compiler = Get-Item $compilerPath }
}
if ($compiler) {
  $compilerCommand = if ($compiler -is [System.IO.FileInfo]) { $compiler.FullName } else { $compiler.Source }
  $installerOutput = Join-Path $OutputRoot "installer"
  New-Item -ItemType Directory -Force -Path $installerOutput | Out-Null
  $manifestHash = (Get-FileHash -LiteralPath $hashManifestPath -Algorithm SHA256).Hash
  $updaterHash = (Get-FileHash -LiteralPath (Join-Path $stage 'updater\NovoraUpdater.exe') -Algorithm SHA256).Hash
  $launcherHash = (Get-FileHash -LiteralPath (Join-Path $stage 'launch-setup.ps1') -Algorithm SHA256).Hash
  & $compilerCommand (Join-Path $scriptRoot "Novora.iss") "/DPayloadDir=$stage" "/DInstallerOutputDir=$installerOutput" "/DInstallerPayloadArchive=$payloadArchive" "/DAppVersion=$releaseVersion" "/DPayloadManifestHash=$manifestHash" "/DUpdaterHash=$updaterHash" "/DSetupLauncherHash=$launcherHash"
  if ($LASTEXITCODE -ne 0) { throw "Inno Setup compile failed with exit code $LASTEXITCODE." }
} else {
  Write-Warning "Payload staged; Inno Setup 6 compiler ISCC.exe was not found."
}
