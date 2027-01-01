#requires -Version 7.0
[CmdletBinding()]
param(
  [Parameter(Mandatory=$true)][string]$StageRoot,
  [string]$PayloadArchive
)
$ErrorActionPreference = 'Stop'
$stage = (Resolve-Path -LiteralPath $StageRoot).Path
$payload = @(Get-Content -LiteralPath (Join-Path $stage 'payload-files.json') -Raw | ConvertFrom-Json)
$integrity = Get-Content -LiteralPath (Join-Path $stage 'payload-hashes.json') -Raw | ConvertFrom-Json
$hashByPath = @{}
foreach ($file in $integrity.files) { $hashByPath[$file.path] = $file.sha256 }
foreach ($name in @('NovoraRecovery.exe', 'NovoraUninstall.exe', 'NovoraLauncher.exe', 'desktop\NovoraLauncher.exe', 'desktop\tray\NovoraTray.exe')) {
  $path = Join-Path $stage $name
  if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing phase 3 stable executable: $name" }
  $stream = [IO.File]::OpenRead($path)
  try {
    if ($stream.ReadByte() -ne 0x4D -or $stream.ReadByte() -ne 0x5A) { throw "Stable executable is not a Windows PE file: $name" }
  } finally { $stream.Dispose() }
  if ($payload -notcontains $name) { throw "Stable executable missing from payload-files.json: $name" }
  if ($hashByPath[$name] -ne (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash) {
    throw "Stable executable missing from or inconsistent with payload-hashes.json: $name"
  }
}

# Mirror the deploy consumer, not the stable root inventory. Hashing here checks
# the packaging/deployment identity contract before uploading a candidate.
$version = [string](Get-Content -LiteralPath (Join-Path $stage 'package.json') -Raw | ConvertFrom-Json).version
[string[]]$applicationNames = @($payload | Where-Object { [string]$_ -match '^(?i:dist|server-build|node_modules|desktop)[\\/]' -or [string]$_ -match '^(?i:package\.json|package-lock\.json|NovoraServiceHost\.exe)$' })
[Array]::Sort($applicationNames, [StringComparer]::Ordinal)
$hashInput = foreach ($name in $applicationNames) {
  $path = Join-Path $stage $name
  $hash = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash
  if ($hashByPath[$name] -ne $hash) { throw "Application integrity entry missing or inconsistent: $name" }
  $name.Replace('\', '/') + ':' + $hash
}
$buildId = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes(($hashInput -join "`n")))).Substring(0,12).ToLowerInvariant()
if ($integrity.version -cne $version -or $integrity.buildId -cne $buildId) {
  throw 'Application version/buildId does not match the deployment consumer.'
}
Write-Host "Phase 3 payload contract passed: $version-$buildId (stable root tools excluded from application identity)."

# Existing-install upgrades only receive the archive before the updater expands it.
# Verify the stable tools and their manifests survive that transport unchanged.
if ($PayloadArchive) {
  $archive = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $PayloadArchive).Path)
  try {
    foreach ($name in @('NovoraRecovery.exe', 'NovoraUninstall.exe', 'NovoraLauncher.exe', 'desktop/NovoraLauncher.exe', 'desktop/tray/NovoraTray.exe', 'payload-files.json', 'payload-hashes.json')) {
      $entries = @($archive.Entries | Where-Object { $_.FullName.Replace('\', '/') -ieq $name })
      if ($entries.Count -ne 1) { throw "Upgrade archive must contain exactly one root entry: $name" }
      $stream = $entries[0].Open()
      $sha = [Security.Cryptography.SHA256]::Create()
      try { $archiveHash = [Convert]::ToHexString($sha.ComputeHash($stream)) }
      finally { $sha.Dispose(); $stream.Dispose() }
      $stageHash = if ($hashByPath.ContainsKey($name)) { $hashByPath[$name] } else { (Get-FileHash -LiteralPath (Join-Path $stage $name) -Algorithm SHA256).Hash }
      if ($archiveHash -ne $stageHash) { throw "Upgrade archive differs from staged payload: $name" }
    }
  } finally { $archive.Dispose() }
  Write-Host 'Upgrade archive contract passed: stable root tools and manifests are available after extraction.'
}
