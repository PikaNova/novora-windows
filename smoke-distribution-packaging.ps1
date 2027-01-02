#requires -Version 7.0
# Small disposable packaging inputs; no installed product, services, database or release keys are used.
$ErrorActionPreference = 'Stop'
function Assert-Distribution([bool]$Condition, [string]$Message) {
  if (-not $Condition) { throw $Message }
}
$root = Join-Path ([IO.Path]::GetTempPath()) ('novora-distribution-fixture-' + [guid]::NewGuid().ToString('N'))
$stage = Join-Path $root 'stage'
$output = Join-Path $root 'distribution'
$keyFile = Join-Path $root 'fixture-only.pem'
$trustFile = Join-Path $stage 'updater/trust.json'
$rsa = [Security.Cryptography.RSA]::Create(2048)
$otherKey = [Security.Cryptography.RSA]::Create(2048)
$passed = $false
try {
  foreach ($directory in @('dist', 'server-build', 'node_modules/fixture', 'desktop/Web', 'desktop/tray', 'desktop/runtimes/win-x64/native', 'updater', 'runtime/postgres')) {
    New-Item -ItemType Directory -Path (Join-Path $stage $directory) -Force | Out-Null
  }
  $files = @{
    'package.json' = '{"name":"novora-distribution-fixture","version":"2.8.6"}'
    'package-lock.json' = '{"lockfileVersion":3}'
    'build-info.json' = '{"productVersion":"2.8.6","nodeVersion":"24.18.0","sourceRepository":"PikaNova/Novora","commit":"fixture-only"}'
    'dist/index.html' = '<main>fixture</main>'
    'server-build/index.js' = 'console.log("fixture");'
    'node_modules/fixture/index.js' = 'module.exports = {};'
    'desktop/NovoraLauncher.exe' = 'fixture launcher'
    'desktop/NovoraLauncher.deps.json' = '{}'
    'desktop/NovoraLauncher.runtimeconfig.json' = '{}'
    'desktop/Novora.Ui.dll' = 'fixture desktop dependency'
    'desktop/NovoraLauncher.pdb' = 'debug symbols are not desktop update payload'
    'desktop/createdump.exe' = 'runtime debugging tool is outside the desktop allow-list'
    'desktop/runtimes/win-x64/native/WebView2Loader.dll' = 'fixture native desktop dependency'
    'desktop/Web/index.html' = '<main>desktop fixture</main>'
    'desktop/tray/NovoraTray.exe' = 'fixture tray'
    'NovoraServiceHost.exe' = 'fixture ServiceHost'
    'updater/NovoraUpdateHelper.exe' = 'fixture helper'
    'updater/state.json' = '{"mustNotBePackaged":true}'
    'runtime/node.exe' = 'fixture node'
    'runtime/postgres/must-not-ship-in-node-runtime.txt' = 'PostgreSQL is not the Node runtime'
  }
  foreach ($entry in $files.GetEnumerator()) { [IO.File]::WriteAllText((Join-Path $stage $entry.Key), $entry.Value) }
  dotnet build (Join-Path $PSScriptRoot 'Novora.Update.Packager/Novora.Update.Packager.csproj') -c Release --nologo
  if ($LASTEXITCODE -ne 0) { throw 'Could not build the real update packager fixture executable.' }
  Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Novora.Update.Packager/bin/Release/net10.0/Novora.Update.Packager.exe') -Destination (Join-Path $stage 'updater/NovoraUpdater.exe')
  [IO.File]::WriteAllText($keyFile, $rsa.ExportPkcs8PrivateKeyPem())
  $trust = @{ repository = 'PikaNova/Novora'; authorBaseUrl = 'https://update.novorahub.top/'; publicKeyPem = $rsa.ExportSubjectPublicKeyInfoPem() } | ConvertTo-Json
  [IO.File]::WriteAllText($trustFile, $trust)
  $setup = Join-Path $root 'Novora-Setup-2.8.6.exe'
  $notes = Join-Path $root 'notes.md'
  [IO.File]::WriteAllText($setup, 'unsigned fixture installer; Authenticode is not required')
  [IO.File]::WriteAllText($notes, '# Fixture release notes')
  $arguments = @{ Stage = $stage; SetupFile = $setup; Output = $output; MinimumVersion = '2.8.5'; NotesFile = $notes; SigningKeyFile = $keyFile }
  & (Join-Path $PSScriptRoot 'build-distribution.ps1') @arguments
  dotnet run --project (Join-Path $PSScriptRoot 'Novora.Update.Tests/Novora.Update.Tests.csproj') -c Release -- --distribution-assets $output $trustFile '2.8.5'
  if ($LASTEXITCODE -ne 0) { throw 'Distribution assets were rejected by their real manifest consumers.' }

  # Actual failure boundaries: do not call a partial build a complete distribution.
  [IO.File]::WriteAllText($keyFile, $rsa.ExportSubjectPublicKeyInfoPem())
  $arguments.Output = Join-Path $root 'public-only-key'
  $rejected = $false
  try { & (Join-Path $PSScriptRoot 'build-distribution.ps1') @arguments }
  catch { $rejected = $_.Exception.Message -like '*usable RSA private key*' }
  Assert-Distribution $rejected 'A matching public key must not pass distribution signing preflight.'
  Assert-Distribution (-not (Test-Path -LiteralPath $arguments.Output)) 'Public-only signing failure must happen before copying or building any distribution assets.'
  [IO.File]::WriteAllText($keyFile, $otherKey.ExportPkcs8PrivateKeyPem())
  $arguments.Output = Join-Path $root 'mismatched-key'
  $rejected = $false
  try { & (Join-Path $PSScriptRoot 'build-distribution.ps1') @arguments }
  catch { $rejected = $_.Exception.Message -like '*does not match*' }
  Assert-Distribution $rejected 'An installer with a different verification key must not get signed distribution assets.'
  Assert-Distribution (-not (Test-Path -LiteralPath (Join-Path $arguments.Output 'distribution-index.json'))) 'Rejected packaging must not write a completion marker.'
  [IO.File]::WriteAllText($keyFile, $rsa.ExportPkcs8PrivateKeyPem())
  Remove-Item -LiteralPath (Join-Path $stage 'updater/NovoraUpdateHelper.exe')
  $arguments.Output = Join-Path $root 'incomplete-stage'
  $rejected = $false
  try { & (Join-Path $PSScriptRoot 'build-distribution.ps1') @arguments }
  catch { $rejected = $_.Exception.Message -like '*Incomplete installer stage*' }
  Assert-Distribution $rejected 'Missing mandatory component files must fail instead of uploading an incomplete set.'

  foreach ($workflow in @('build-release-installer.yml', 'windows-app-update.yml')) {
    $lines = Get-Content -LiteralPath (Join-Path $PSScriptRoot ".github/workflows/$workflow")
    for ($i = 0; $i -lt $lines.Count; $i++) {
      if ($lines[$i] -notmatch '^        run: \|$') { continue }
      $body = [Collections.Generic.List[string]]::new()
      for ($i++; $i -lt $lines.Count; $i++) {
        if ($lines[$i].Trim().Length -eq 0) { $body.Add(''); continue }
        if (-not $lines[$i].StartsWith('          ')) { $i--; break }
        $body.Add($lines[$i].Substring(10))
      }
      $errors = $null
      [Management.Automation.Language.Parser]::ParseInput(($body -join "`n"), [ref]$null, [ref]$errors) | Out-Null
      Assert-Distribution ($errors.Count -eq 0) "Workflow PowerShell parse failed: $workflow $errors"
    }
  }
  $workflow = Get-Content -LiteralPath (Join-Path $PSScriptRoot '.github/workflows/windows-app-update.yml') -Raw
  Assert-Distribution ($workflow.Contains('uses: ./.github/workflows/build-release-installer.yml') -and $workflow.Contains('include_update_assets: true')) 'Application update workflow must consume the complete distribution build.'
  $passed = $true
  Write-Host 'PASS: complete distribution, matching installer key, offline assets, all component manifests, incomplete-stage rejection and workflow entry points.'
} finally {
  $rsa.Dispose()
  $otherKey.Dispose()
  if (Test-Path -LiteralPath $keyFile) { Remove-Item -LiteralPath $keyFile -Force }
  $resolved = [IO.Path]::GetFullPath($root)
  $tempPrefix = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
  if ($passed -and $resolved.StartsWith($tempPrefix, [StringComparison]::OrdinalIgnoreCase) -and
      [IO.Path]::GetFileName($resolved) -like 'novora-distribution-fixture-*') {
    Remove-Item -LiteralPath $resolved -Recurse -Force
  } elseif (-not $passed) { Write-Host "Failed fixture retained without private keys: $root" }
}
