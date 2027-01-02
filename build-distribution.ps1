#requires -Version 7.0
[CmdletBinding()]
param(
  [Parameter(Mandatory)][string]$Stage,
  [Parameter(Mandatory)][string]$SetupFile,
  [Parameter(Mandatory)][string]$Output,
  [Parameter(Mandatory)][string]$MinimumVersion,
  [Parameter(Mandatory)][string]$NotesFile,
  [Parameter(Mandatory)][string]$SigningKeyFile
)
$ErrorActionPreference = 'Stop'
$stageRoot = (Resolve-Path -LiteralPath $Stage).Path
$setup = (Resolve-Path -LiteralPath $SetupFile).Path
$key = (Resolve-Path -LiteralPath $SigningKeyFile).Path
$notes = (Resolve-Path -LiteralPath $NotesFile).Path
$outputRoot = [IO.Path]::GetFullPath($Output)
$stagePrefix = $stageRoot.TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
if ($outputRoot.Equals($stageRoot, [StringComparison]::OrdinalIgnoreCase) -or $outputRoot.StartsWith($stagePrefix, [StringComparison]::OrdinalIgnoreCase)) {
  throw 'Distribution output must be outside the installer stage.'
}
foreach ($root in @($stageRoot, $outputRoot)) {
  if ($key.Equals($root, [StringComparison]::OrdinalIgnoreCase) -or $key.StartsWith($root.TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'The private signing key must be outside the stage and distribution output.'
  }
}
if ((Test-Path -LiteralPath $outputRoot) -and (Get-ChildItem -LiteralPath $outputRoot -Force | Select-Object -First 1)) {
  throw 'Distribution output must be empty. Use a new output directory.'
}
foreach ($relative in @('package.json', 'package-lock.json', 'build-info.json', 'dist', 'server-build', 'node_modules',
    'desktop/NovoraLauncher.exe', 'desktop/tray/NovoraTray.exe', 'updater/NovoraUpdater.exe', 'updater/NovoraUpdateHelper.exe',
    'updater/trust.json', 'NovoraServiceHost.exe', 'runtime/node.exe')) {
  if (-not (Test-Path -LiteralPath (Join-Path $stageRoot $relative))) { throw "Incomplete installer stage: $relative" }
}
$version = (Get-Content -LiteralPath (Join-Path $stageRoot 'package.json') -Raw | ConvertFrom-Json).version
$buildInfo = Get-Content -LiteralPath (Join-Path $stageRoot 'build-info.json') -Raw | ConvertFrom-Json
if ($version -notmatch '^\d+\.\d+\.\d+$' -or $MinimumVersion -notmatch '^\d+\.\d+\.\d+$' -or [version]$MinimumVersion -ge [version]$version) {
  throw 'MinimumVersion must be a stable version lower than the target version.'
}
if ($buildInfo.productVersion -ne $version -or [IO.Path]::GetFileName($setup) -ne "Novora-Setup-$version.exe") {
  throw 'Installer filename, application version and build-info version must match.'
}
$nodeVersion = $buildInfo.nodeVersion
if ($nodeVersion -notmatch '^24\.\d+\.\d+$') { throw 'The staged Node runtime must be a supported 24.x release.' }
$updaterVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $stageRoot 'updater/NovoraUpdater.exe')).ProductVersion
$versionMatch = [regex]::Match($updaterVersion ?? '', '^\d+\.\d+\.\d+(?=\.|\+|-|$)')
if (-not $versionMatch.Success) { throw 'The staged Updater must have a stable product version.' }
$updaterVersion = $versionMatch.Value
$trust = Get-Content -LiteralPath (Join-Path $stageRoot 'updater/trust.json') -Raw | ConvertFrom-Json
$rsa = [Security.Cryptography.RSA]::Create()
$verifier = [Security.Cryptography.RSA]::Create()
$work = Join-Path ([IO.Path]::GetTempPath()) ('novora-release-assets-' + [guid]::NewGuid().ToString('N'))
$repository = 'PikaNova/Novora'
$baseUrl = "https://github.com/$repository/releases/download/v$version"
$utf8 = [Text.UTF8Encoding]::new($false)
$componentArtifacts = [Collections.Generic.List[object]]::new()

function Write-ComponentRelease([string]$Component, [string]$ComponentVersion, [string]$Artifact, [hashtable]$Requires = @{}) {
  $file = Get-Item -LiteralPath $Artifact
  $manifest = [ordered]@{
    format = 1; component = $Component; version = $ComponentVersion; platform = 'win-x64'; channel = 'stable'
    minimumUpdater = '1.1.0'
    artifact = [ordered]@{ url = "$baseUrl/$($file.Name)"; size = $file.Length; sha256 = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash }
    notes = "Novora $version - $Component. See release-notes.md."
  }
  if ($Requires.Count) { $manifest.requires = $Requires }
  $bytes = $utf8.GetBytes(($manifest | ConvertTo-Json -Depth 8 -Compress))
  $signature = $rsa.SignData($bytes, [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pkcs1)
  $manifestName = "$Component-release-manifest.json"
  $signatureName = "$Component-release-manifest.sig"
  [IO.File]::WriteAllBytes((Join-Path $outputRoot $manifestName), $bytes)
  [IO.File]::WriteAllBytes((Join-Path $outputRoot $signatureName), $signature)
  $componentArtifacts.Add([ordered]@{ component = $Component; version = $ComponentVersion; artifact = $file.Name; manifest = $manifestName; signature = $signatureName })
}

try {
  $rsa.ImportFromPem([IO.File]::ReadAllText($key))
  $verifier.ImportFromPem($trust.publicKeyPem)
  if ($rsa.KeySize -lt 2048 -or $trust.repository -ne $repository -or
      -not [Linq.Enumerable]::SequenceEqual[byte]($rsa.ExportSubjectPublicKeyInfo(), $verifier.ExportSubjectPublicKeyInfo())) {
    throw 'Update signing key does not match the verification public key embedded in this installer.'
  }
  # Fail before copying Setup or compressing payloads, including for direct script callers.
  $probe = $utf8.GetBytes('Novora distribution signing preflight')
  try { $probeSignature = $rsa.SignData($probe, [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pkcs1) }
  catch { throw 'Distribution signing requires a usable RSA private key, not only its public key.' }
  if (-not $verifier.VerifyData($probe, $probeSignature, [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pkcs1)) {
    throw 'Distribution signing preflight verification failed.'
  }
  New-Item -ItemType Directory -Path $outputRoot, $work -Force | Out-Null
  Copy-Item -LiteralPath $setup -Destination $outputRoot
  Copy-Item -LiteralPath $notes -Destination (Join-Path $outputRoot 'release-notes.md')
  Copy-Item -LiteralPath (Join-Path $stageRoot 'build-info.json') -Destination $outputRoot

  # Keep the standard server manifest at the root for the existing GitHub fallback.
  # Other manifests get distinct names; the offline containers retain their standard internal names.
  foreach ($type in @('server', 'client', 'web-api', 'web', 'api')) {
    $packageOutput = Join-Path $work $type
    $arguments = @{
      Stage = $stageRoot; Output = $packageOutput; Repository = $repository
      MinimumVersion = $MinimumVersion; NotesFile = $notes; SigningKeyFile = $key
      SetupFile = $setup; SetupUrl = "$baseUrl/$([IO.Path]::GetFileName($setup))"; PayloadType = $type
    }
    # Single-component packages are deliberately compatible only with this release's counterpart.
    # Older split installations should use web-api instead of guessing a cross-version contract.
    if ($type -eq 'web') { $arguments.RequiresApiMinimum = $version; $arguments.RequiresApiMaximum = $version }
    if ($type -eq 'api') { $arguments.RequiresWebMinimum = $version; $arguments.RequiresWebMaximum = $version }
    & (Join-Path $PSScriptRoot 'build-update.ps1') @arguments
    foreach ($file in Get-ChildItem -LiteralPath $packageOutput -File) {
      $name = if ($type -ne 'server' -and $file.Name -like 'release-manifest.*') { ($file.Name -replace '^release-manifest', "$type-payload-manifest") } else { $file.Name }
      Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $outputRoot $name)
    }
    if ($type -in @('web', 'api', 'web-api')) {
      $artifact = Get-ChildItem -LiteralPath $packageOutput -Filter '*.nvu' -File
      # Outer discovery uses exact dependencies; the .nvu keeps the independently signed payload contract.
      $requires = if ($type -eq 'web') { @{ api = $version } } elseif ($type -eq 'api') { @{ web = $version } } else { @{} }
      Write-ComponentRelease $type $version (Join-Path $outputRoot $artifact.Name) $requires
    }
  }

  # The standard client packager already applies the consumer's desktop allow-list.
  # Reuse that payload, not raw desktop/ (which also contains PDBs and createdump.exe).
  $desktopSource = Join-Path $work 'desktop'
  [IO.Compression.ZipFile]::ExtractToDirectory((Join-Path $outputRoot "Novora-Client-$version-win-x64.zip"), $desktopSource)
  $componentProject = Join-Path $PSScriptRoot 'Novora.WindowsComponent.Packager/Novora.WindowsComponent.Packager.csproj'
  foreach ($component in @('control-center', 'launcher', 'service-host', 'updater', 'node-runtime')) {
    $source = Join-Path $work "source-$component"
    New-Item -ItemType Directory -Path $source | Out-Null
    $componentVersion = $version
    switch ($component) {
      { $_ -in @('control-center', 'launcher') } {
        foreach ($item in Get-ChildItem -LiteralPath $desktopSource -Force) {
          if ($component -eq 'control-center' -and $item.Name -eq 'tray') { continue }
          Copy-Item -LiteralPath $item.FullName -Destination $source -Recurse
        }
      }
      'service-host' { Copy-Item -LiteralPath (Join-Path $stageRoot 'NovoraServiceHost.exe') -Destination $source }
      'updater' {
        $componentVersion = $updaterVersion
        # Do not replace trust.json, transaction state, or arbitrary files from updater/.
        foreach ($name in @('NovoraUpdater.exe', 'NovoraUpdateHelper.exe')) {
          Copy-Item -LiteralPath (Join-Path $stageRoot "updater/$name") -Destination $source
        }
      }
      'node-runtime' {
        $componentVersion = $nodeVersion
        New-Item -ItemType Directory -Path (Join-Path $source 'runtime') | Out-Null
        Copy-Item -LiteralPath (Join-Path $stageRoot 'runtime/node.exe') -Destination (Join-Path $source 'runtime')
      }
    }
    $componentOutput = Join-Path $work "package-$component"
    $arguments = @($component, $componentVersion, $source, $key, $componentOutput)
    if ($component -eq 'node-runtime') {
      $arguments += @('--package-url', "$baseUrl/Novora-NodeRuntime-$nodeVersion-win-x64.nvu", '--minimum-version', '24.0.0')
    }
    dotnet run --project $componentProject -c Release -- @arguments
    if ($LASTEXITCODE -ne 0) { throw "Component packaging failed: $component" }
    $artifact = @(Get-ChildItem -LiteralPath $componentOutput -File)
    if ($artifact.Count -ne 1) { throw "Expected one signed artifact for $component." }
    Copy-Item -LiteralPath $artifact[0].FullName -Destination $outputRoot
    Write-ComponentRelease $component $componentVersion (Join-Path $outputRoot $artifact[0].Name)
  }

  $guide = @"
# Novora $version Windows distribution

This directory is a complete release asset set from one installer stage. Upload files individually to PikaNova/Novora release v$version; artifact upload alone does not publish an update.

- Full install / repair: Novora-Setup-$version.exe. The software update page downloads and verifies it; the administrator runs Setup manually.
- Existing server installations: Novora-App-$version-win-x64.zip plus release-manifest.json and release-manifest.sig. The .nvu is the corresponding offline import.
- Split Web/API installations: prefer Novora-WebApi-$version-win-x64.nvu. Independent Web and API updates require the counterpart at exactly $version.
- Desktop update: Novora-Client-$version-win-x64.nvu, or signed control-center / launcher component ZIPs. The control-center package excludes tray; launcher includes the complete desktop.
- ServiceHost component ZIP is ONLY for compatible legacy flat installations. Version-directory ServiceHost, installer, maintenance/recovery/uninstaller changes require the full Setup.
- Updater and Node runtime keep their own product/runtime versions. Do not recommend them when the installed version is already equal or newer.
- Component recommendation metadata: <component>-release-manifest.json with its .sig. Import the exact original bytes/signature into the author component release service. Business .nvu manifests remain inside the container.
- Enable only the intended author-side stable recommendations after uploading and testing downloads. Do not recommend every component merely because a package exists.
- URLs are signed for https://github.com/$repository/releases/download/v$version/. Changing signed URLs requires repackaging/re-signing. Binary signatures must not be edited or Base64-rewritten on disk.
- Minimum application source version: $MinimumVersion. It must match the versions actually accepted for this release.
- Update signatures are mandatory here. Setup Authenticode is separate and is not required by this packaging script. No signing private key, stage copy, runtime cache, or second full-install payload archive belongs in this distribution.
"@
  [IO.File]::WriteAllText((Join-Path $outputRoot 'PUBLISHING.md'), $guide, $utf8)
  $inventory = [ordered]@{
    format = 1; complete = $true; repository = $repository; version = $version; minimumVersion = $MinimumVersion
    installer = [IO.Path]::GetFileName($setup); components = $componentArtifacts.ToArray()
    files = @(Get-ChildItem -LiteralPath $outputRoot -File | Sort-Object Name | ForEach-Object { [ordered]@{ name = $_.Name; size = $_.Length } })
  }
  # This is the completion marker; incomplete/failed packaging never produces it.
  [IO.File]::WriteAllText((Join-Path $outputRoot 'distribution-index.json'), ($inventory | ConvertTo-Json -Depth 8), $utf8)
  Write-Host "Complete signed Windows distribution written to $outputRoot. Nothing was uploaded or published."
} finally {
  $rsa.Dispose()
  $verifier.Dispose()
  $resolvedWork = [IO.Path]::GetFullPath($work)
  $tempPrefix = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
  if ($resolvedWork.StartsWith($tempPrefix, [StringComparison]::OrdinalIgnoreCase) -and
      [IO.Path]::GetFileName($resolvedWork) -like 'novora-release-assets-*' -and (Test-Path -LiteralPath $resolvedWork)) {
    Remove-Item -LiteralPath $resolvedWork -Recurse -Force
  }
}
