#requires -Version 7.0
# Pure packaging fixtures: no builds, downloads, services, registry, or scheduled tasks.
$ErrorActionPreference = 'Stop'
$repo = $PSScriptRoot
function Assert-Contract([bool]$Condition, [string]$Message) {
  if (-not $Condition) { throw $Message }
}
function Read-Ast([string]$Path) {
  $tokens = $null; $errors = $null
  $ast = [Management.Automation.Language.Parser]::ParseFile($Path, [ref]$tokens, [ref]$errors)
  Assert-Contract ($errors.Count -eq 0) "PowerShell parse failed: $Path $errors"
  return $ast
}
function Get-Fragment($Ast, [string]$Start, [string]$End) {
  $statements = @($Ast.EndBlock.Statements)
  $first = @($statements | Where-Object { $_.Extent.Text.StartsWith($Start) })
  $last = @($statements | Where-Object { $_.Extent.Text.StartsWith($End) })
  Assert-Contract ($first.Count -ge 1 -and $last.Count -eq 1) "Cannot locate production fragment: $Start -> $End"
  return [scriptblock]::Create($Ast.Extent.Text.Substring($first[0].Extent.StartOffset, $last[0].Extent.EndOffset - $first[0].Extent.StartOffset))
}
function Get-WorkflowScripts([string]$Text) {
  $lines = $Text -split '\r?\n'
  for ($i = 0; $i -lt $lines.Count; $i++) {
    if ($lines[$i] -notmatch '^        run: (.*)$') { continue }
    if ($Matches[1] -ne '|') { $Matches[1]; continue }
    $body = [Collections.Generic.List[string]]::new()
    for ($i++; $i -lt $lines.Count; $i++) {
      if ($lines[$i].Trim().Length -eq 0) { $body.Add(''); continue }
      if (-not $lines[$i].StartsWith('          ')) { $i--; break }
      $body.Add($lines[$i].Substring(10))
    }
    $body -join "`n"
  }
}
$buildAst = Read-Ast (Join-Path $repo 'build.ps1')
$deployAst = Read-Ast (Join-Path $repo 'deploy-staged-payload.ps1')
Read-Ast (Join-Path $repo 'validate-installer-payload.ps1') | Out-Null
$manifestBlock = Get-Fragment $buildAst '$payloadFiles =' 'if ($FullInstallSigningKeyFile)'
$consumerBlock = Get-Fragment $deployAst '$names =' '$versionDirectory ='
$recoveryAst = Read-Ast (Join-Path $repo 'install-recovery.ps1')
$resolver = $recoveryAst.Find({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Resolve-NovoraPayloadFile' }, $true)
. ([scriptblock]::Create($resolver.Extent.Text))
$publishFunction = $buildAst.Find({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Publish-NovoraStableSingleFile' }, $true)
. ([scriptblock]::Create($publishFunction.Extent.Text))
$fixture = Join-Path ([IO.Path]::GetTempPath()) ('novora-packaging-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $fixture | Out-Null
try {
  $OutputRoot = $fixture
  $stage = Join-Path $fixture 'stage'
  $releaseVersion = '9.8.7'
  $databaseMigration = [ordered]@{ mode = 'none'; scripts = @() }
  $FullInstallSigningKeyFile = $null
  New-Item -ItemType Directory -Path $stage | Out-Null
  $files = [ordered]@{
    'package.json' = '{"version":"9.8.7"}'
    'package-lock.json' = '{}'
    'dist\Z.txt' = 'upper-case sort fixture'
    'dist\a.txt' = 'lower-case sort fixture'
    'server-build\server\serve.js' = 'server fixture'
    'node_modules\sample\index.js' = 'dependency fixture'
    'NovoraServiceHost.exe' = 'MZservice fixture'
    'NovoraRecovery.exe' = 'MZrecovery fixture'
    'NovoraUninstall.exe' = 'MZuninstall fixture'
    'runtime\node.exe' = 'MZruntime fixture'
    'launch-setup.ps1' = 'handoff fixture'
    'updater\NovoraUpdater.exe' = 'MZupdater fixture'
    'NovoraLauncher.exe' = 'MZshim fixture'
    'desktop\NovoraLauncher.exe' = 'MZdesktop fixture'
    'desktop\tray\NovoraTray.exe' = 'MZtray fixture'
    'desktop\Web\index.html' = 'desktop ui fixture'
  }
  foreach ($entry in $files.GetEnumerator()) {
    $path = Join-Path $stage $entry.Key
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $path) | Out-Null
    [IO.File]::WriteAllText($path, $entry.Value)
  }
  # Execute the real manifest producer and the real deployment identity consumer.
  . $manifestBlock
  $builtId = $buildId
  $manifestPath = Join-Path $stage 'payload-files.json'
  . $consumerBlock
  Assert-Contract ($buildId -ceq $builtId) 'Builder and deployment consumer disagree on buildId.'
  Assert-Contract ($applicationNames -contains 'desktop\NovoraLauncher.exe' -and $applicationNames -contains 'desktop\tray\NovoraTray.exe') 'Desktop clients missing from immutable build identity.'
  Assert-Contract ($applicationNames -notcontains 'NovoraLauncher.exe') 'Stable desktop shim entered application identity.'
  foreach ($name in @('NovoraRecovery.exe', 'NovoraUninstall.exe')) {
    Assert-Contract ($applicationNames -notcontains $name) "Stable tool entered versioned application: $name"
  }
  & (Join-Path $repo 'validate-installer-payload.ps1') -StageRoot $stage
  $classification = $deployAst.Find({ param($n) $n -is [Management.Automation.Language.AssignmentStatementAst] -and $n.Left.Extent.Text -eq '$isApplicationFile' }, $true)
  $destinationAst = $deployAst.Find({ param($n) $n -is [Management.Automation.Language.AssignmentStatementAst] -and $n.Left.Extent.Text -eq '$destination' -and $n.Right.Extent.Text.StartsWith('if ($isApplicationFile)') }, $true)
  $install = Join-Path $fixture 'install'
  foreach ($name in @('NovoraRecovery.exe', 'NovoraUninstall.exe')) {
    . ([scriptblock]::Create($classification.Extent.Text + "`n" + $destinationAst.Extent.Text))
    Assert-Contract ($destination -eq (Join-Path $install $name)) "Consumer does not deploy $name at stable root."
  }
  # Missing launch entry used to break upgrade handoff before the worker ran.
  Remove-Item -LiteralPath (Join-Path $stage 'launch-setup.ps1')
  $rejected = $false
  try { & (Join-Path $repo 'validate-installer-payload.ps1') -StageRoot $stage }
  catch { $rejected = $_.Exception.Message -like '*Missing staged handoff entry: launch-setup.ps1*' }
  Assert-Contract $rejected 'Payload missing launch-setup.ps1 was accepted.'

  # Exercise both stable publishers without running dotnet; reject any sidecar output.
  function dotnet {
    Assert-Contract ($args -contains '--self-contained' -and $args -contains 'true' -and $args -contains 'PublishSingleFile=true' -and $args -contains 'IncludeNativeLibrariesForSelfExtract=true') 'Stable publish is not self-contained/single-file.'
    $publishRoot = $args[[Array]::IndexOf($args, '-o') + 1]
    [IO.File]::WriteAllText((Join-Path $publishRoot $script:expectedExe), 'MZpublish fixture')
    if ($script:emitSidecar) { [IO.File]::WriteAllText((Join-Path $publishRoot 'unexpected.dll'), 'sidecar') }
    $global:LASTEXITCODE = 0
  }
  foreach ($script:expectedExe in @('NovoraRecovery.exe', 'NovoraUninstall.exe')) {
    $script:emitSidecar = $false
    Publish-NovoraStableSingleFile (Join-Path $stage 'package.json') $script:expectedExe (Join-Path $fixture "published\$script:expectedExe") 'fixture'
  }
  $script:emitSidecar = $true
  $rejected = $false
  try { Publish-NovoraStableSingleFile (Join-Path $stage 'package.json') $script:expectedExe (Join-Path $fixture 'rejected.exe') 'fixture' }
  catch { $rejected = $_.Exception.Message -like '*unexpected output*' }
  Assert-Contract $rejected 'Stable publish accepted a DLL dependency.'

  # Named parameter binding is executed, not inferred from matching workflow text.
  $stub = Join-Path $fixture 'build.ps1'
  $stubCode = @('[CmdletBinding()]', 'param([string]$SourceRoot, [string]$OutputRoot, [string]$SourceRepository, [string]$UpdateTrustFile, [string]$FullInstallSigningKeyFile)', '[IO.File]::WriteAllText((Join-Path $PSScriptRoot "build-invoked.txt"), "fixture")', '$global:LASTEXITCODE = 0', '[pscustomobject]$PSBoundParameters') -join "`n"
  [IO.File]::WriteAllText($stub, $stubCode)
  Copy-Item -LiteralPath (Join-Path $repo 'prepare-update-signing.ps1') -Destination $fixture
  $distributionStub = @'
param($Stage, $SetupFile, $Output, $MinimumVersion, $NotesFile, $SigningKeyFile)
$signer = [Security.Cryptography.RSA]::Create()
$verifier = [Security.Cryptography.RSA]::Create()
try {
  $signer.ImportFromPem([IO.File]::ReadAllText($SigningKeyFile))
  $trust = Get-Content -LiteralPath (Join-Path $env:RUNNER_TEMP 'novora-updater-trust.json') -Raw | ConvertFrom-Json
  $verifier.ImportFromPem($trust.publicKeyPem)
  $probe = [Text.Encoding]::UTF8.GetBytes('Workflow signing handoff fixture')
  $signature = $signer.SignData($probe, [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pkcs1)
  if (-not $verifier.VerifyData($probe, $signature, [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pkcs1)) { throw 'Workflow passed mismatched signing and trust files.' }
  [IO.File]::WriteAllText((Join-Path $PSScriptRoot 'distribution-invoked.txt'), 'fixture')
} finally { $signer.Dispose(); $verifier.Dispose() }
'@
  [IO.File]::WriteAllText((Join-Path $fixture 'build-distribution.ps1'), $distributionStub)
  $source = 'source path with spaces'
  $output = 'output path with spaces'
  $trustFile = 'trust path with spaces'
  $fullInstallKeyFile = 'key path with spaces'
  New-Item -ItemType Directory -Path (Join-Path $fixture 'novora-source') | Out-Null
  $savedEnvironment = @{}
  foreach ($key in @('SOURCE_REPOSITORY', 'SOURCE_VERSION', 'RUNNER_TEMP', 'UPDATE_SIGNING_KEY', 'FULL_INSTALL_SIGNING_KEY', 'INCLUDE_UPDATE_ASSETS')) {
    $savedEnvironment[$key] = [Environment]::GetEnvironmentVariable($key)
  }
  $workflowKey = [Security.Cryptography.RSA]::Create(2048)
  try {
    foreach ($workflow in @('build-test-installer.yml', 'build-release-installer.yml')) {
      $text = [IO.File]::ReadAllText((Join-Path $repo ".github/workflows/$workflow"))
      $scripts = @(Get-WorkflowScripts $text)
      foreach ($code in $scripts) {
        Assert-Contract (-not $code.Contains('${{')) "Actions expression interpolated into shell: $workflow"
        $tokens = $null; $errors = $null
        [Management.Automation.Language.Parser]::ParseInput($code, [ref]$tokens, [ref]$errors) | Out-Null
        Assert-Contract ($errors.Count -eq 0) "Workflow shell parse failed: $workflow $errors"
      }
      $buildCode = @($scripts | Where-Object { $_.Contains('$buildArgs =') })[0]
      $match = [regex]::Match($buildCode, '(?s)\$buildArgs =.*?& \.\\build\.ps1 @buildArgs')
      Assert-Contract $match.Success "Missing build splat: $workflow"
      Push-Location $fixture
      try {
        foreach ($hasUpdateKey in @($false, $true)) {
          foreach ($hasFullInstallKey in @($false, $true)) {
            $env:SOURCE_REPOSITORY = if ($workflow -eq 'build-test-installer.yml') { 'PikaNova/Novora-future' } else { 'PikaNova/Novora' }
            $bound = & ([scriptblock]::Create($match.Value))
            Assert-Contract ($bound.SourceRoot -ceq $source -and $bound.OutputRoot -ceq $output -and $bound.SourceRepository -ceq $env:SOURCE_REPOSITORY) "Named arguments bound incorrectly: $workflow"
            Assert-Contract (($null -ne $bound.UpdateTrustFile) -eq $hasUpdateKey -and ($null -ne $bound.FullInstallSigningKeyFile) -eq $hasFullInstallKey) "Optional signing binding incorrect: $workflow"
          }
        }
        $env:RUNNER_TEMP = $fixture
        $env:UPDATE_SIGNING_KEY = ''
        $env:FULL_INSTALL_SIGNING_KEY = ''
        $env:INCLUDE_UPDATE_ASSETS = 'false'
        $unsigned = & ([scriptblock]::Create($buildCode))
        Assert-Contract ($unsigned.SourceRoot -eq (Join-Path $fixture 'novora-source') -and $unsigned.SourceRepository -eq $env:SOURCE_REPOSITORY -and $null -eq $unsigned.UpdateTrustFile -and $null -eq $unsigned.FullInstallSigningKeyFile) "Unsigned candidate blocked: $workflow"
        $isRelease = $workflow -eq 'build-release-installer.yml'
        $env:INCLUDE_UPDATE_ASSETS = if ($isRelease) { 'true' } else { 'false' }
        $env:SOURCE_VERSION = '9.8.7'
        $env:UPDATE_SIGNING_KEY = $workflowKey.ExportSubjectPublicKeyInfoPem() + "`n" + $workflowKey.ExportPkcs8PrivateKeyPem()
        $signed = & ([scriptblock]::Create($buildCode))
        Assert-Contract ($null -ne $signed.UpdateTrustFile) "Workflow failed to consume paired PEM blocks: $workflow"
        Assert-Contract ((Test-Path -LiteralPath (Join-Path $fixture 'distribution-invoked.txt')) -eq $isRelease) "Wrong distribution workflow branch: $workflow"
        if ($isRelease) {
          Remove-Item -LiteralPath (Join-Path $fixture 'build-invoked.txt')
          $env:UPDATE_SIGNING_KEY = $workflowKey.ExportSubjectPublicKeyInfoPem()
          $rejected = $false
          try { & ([scriptblock]::Create($buildCode)) | Out-Null }
          catch { $rejected = $_.Exception.Message -like '*must contain an unencrypted RSA private key*' }
          Assert-Contract ($rejected -and -not (Test-Path -LiteralPath (Join-Path $fixture 'build-invoked.txt'))) 'Public-only complete distribution must fail before installer compilation.'
        }
        $env:INCLUDE_UPDATE_ASSETS = 'false'
        $env:UPDATE_SIGNING_KEY = $workflowKey.ExportSubjectPublicKeyInfoPem()
        $candidate = & ([scriptblock]::Create($buildCode))
        Assert-Contract ($null -ne $candidate.UpdateTrustFile) "Public-only installer candidate blocked: $workflow"
        foreach ($temporary in @('novora-update-signing.pem', 'novora-updater-trust.json')) {
          Assert-Contract (-not (Test-Path -LiteralPath (Join-Path $fixture $temporary))) "Temporary signing material was not cleaned: $workflow"
        }
      } finally { Pop-Location }
      Assert-Contract ($text.Contains('-StageRoot artifacts/windows/stage') -and -not $text.Contains('installer-payload.zip')) "Missing direct-stage validation or retired archive uploaded: $workflow"
      if ($workflow -eq 'build-test-installer.yml') {
        Assert-Contract ($text.Contains("if: inputs.source_repository == 'PikaNova/Novora'") -and $text.Contains("if: inputs.source_repository == 'PikaNova/Novora-future'") -and $text.Contains('token: ${{ secrets.NOVORA_SOURCE_TOKEN }}')) 'Test checkout public/future selection or token was lost.'
      } else {
        Assert-Contract ($text.Contains('repository: PikaNova/Novora') -and -not $text.Contains('Novora-future') -and -not $text.Contains('source_repository:')) 'Release checkout is not fixed to public Novora.'
      }
    }
  } finally {
    $workflowKey.Dispose()
    foreach ($key in $savedEnvironment.Keys) { [Environment]::SetEnvironmentVariable($key, $savedEnvironment[$key]) }
  }
  Write-Host "PASS: buildId $builtId matches deploy; stable root deployment and missing-handoff rejection; single-file publishers/sidecar rejection; both workflow ASTs, named parameter binding, unsigned/public-only candidates, paired-key signing handoff and pre-build public-only rejection."
} finally {
  $resolvedFixture = [IO.Path]::GetFullPath($fixture)
  $tempPrefix = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\') + '\'
  if (-not $resolvedFixture.StartsWith($tempPrefix, [StringComparison]::OrdinalIgnoreCase) -or [IO.Path]::GetFileName($resolvedFixture) -notmatch '^novora-packaging-[0-9a-f]{32}$') { throw 'Unsafe fixture cleanup path.' }
  Remove-Item -LiteralPath $resolvedFixture -Recurse -Force
}
