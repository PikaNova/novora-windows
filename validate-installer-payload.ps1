#requires -Version 7.0
[CmdletBinding()]
param(
  [Parameter(Mandatory=$true)][string]$StageRoot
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

# Every setup mode receives the same complete stage before launch-setup runs.
foreach ($name in @('launch-setup.ps1', 'updater\NovoraUpdater.exe', 'payload-files.json', 'payload-hashes.json')) {
  if (-not (Test-Path -LiteralPath (Join-Path $stage $name) -PathType Leaf)) {
    throw "Missing staged handoff entry: $name"
  }
}
foreach ($name in @('launch-setup.ps1', 'updater\NovoraUpdater.exe')) {
  if ($payload -notcontains $name -or $hashByPath[$name] -ne (Get-FileHash -LiteralPath (Join-Path $stage $name) -Algorithm SHA256).Hash) {
    throw "Staged handoff entry missing from or inconsistent with integrity manifest: $name"
  }
}
