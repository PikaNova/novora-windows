#requires -Version 7.0
# Disposable keys only; never reads release secrets or changes installed software.
$ErrorActionPreference = 'Stop'
function Assert-Signing([bool]$Condition, [string]$Message) {
  if (-not $Condition) { throw $Message }
}
$root = Join-Path ([IO.Path]::GetTempPath()) ('novora-signing-fixture-' + [guid]::NewGuid().ToString('N'))
$savedSecret = [Environment]::GetEnvironmentVariable('UPDATE_SIGNING_KEY')
$fixtureKey = [Security.Cryptography.RSA]::Create(2048)
try {
  $private = $fixtureKey.ExportPkcs8PrivateKeyPem()
  $public = $fixtureKey.ExportSubjectPublicKeyInfoPem()
  $cases = @(
    @{ Name = 'pkcs8'; Pem = $private; Label = 'PRIVATE KEY' },
    @{ Name = 'pkcs1'; Pem = $fixtureKey.ExportRSAPrivateKeyPem(); Label = 'RSA PRIVATE KEY' },
    @{ Name = 'escaped-newlines'; Pem = $private.Replace("`n", '\n'); Label = 'PRIVATE KEY' },
    @{ Name = 'public-before-private'; Pem = $public + "`n" + $private; Label = 'PRIVATE KEY' },
    @{ Name = 'private-before-public'; Pem = $private + "`n" + $public; Label = 'PRIVATE KEY' },
    @{ Name = 'public-only-signing'; Pem = $public; Error = '*must contain an unencrypted RSA private key*' },
    @{ Name = 'multiple-private-keys'; Pem = $private + "`n" + $private; Error = '*multiple private keys*' },
    @{ Name = 'public-only-candidate'; Pem = $public; Candidate = $true }
  )
  foreach ($case in $cases) {
    $directory = Join-Path $root $case.Name
    New-Item -ItemType Directory -Path $directory -Force | Out-Null
    $trustFile = Join-Path $directory 'trust.json'
    $keyFile = Join-Path $directory 'signing.pem'
    $arguments = @{ TrustFile = $trustFile }
    if (-not $case.Candidate) { $arguments.SigningKeyFile = $keyFile }
    $env:UPDATE_SIGNING_KEY = $case.Pem
    $failure = ''
    $messages = @()
    try { $messages = @(& (Join-Path $PSScriptRoot 'prepare-update-signing.ps1') @arguments 6>&1) }
    catch { $failure = $_.Exception.Message }
    Assert-Signing ([string]::IsNullOrEmpty($env:UPDATE_SIGNING_KEY)) "Secret environment not cleared: $($case.Name)"
    Assert-Signing (($messages -join "`n") -notmatch '-----BEGIN ') "PEM leaked into output: $($case.Name)"
    if ($case.Error) {
      Assert-Signing ($failure -like $case.Error) "Wrong rejection for $($case.Name): $failure"
      Assert-Signing (-not (Test-Path -LiteralPath $keyFile) -and -not (Test-Path -LiteralPath $trustFile)) "Rejected key wrote signing or trust files: $($case.Name)"
      continue
    }
    Assert-Signing (-not $failure) "Valid key rejected for $($case.Name): $failure"
    $trust = Get-Content -LiteralPath $trustFile -Raw | ConvertFrom-Json
    Assert-Signing ($trust.publicKeyPem -ceq $public -and $trust.repository -eq 'PikaNova/Novora') "Wrong trust identity: $($case.Name)"
    Assert-Signing (-not ([IO.File]::ReadAllText($trustFile).Contains('PRIVATE KEY'))) 'Private key entered installer trust.'
    if ($case.Candidate) {
      Assert-Signing (-not (Test-Path -LiteralPath $keyFile)) 'Public-only installer candidate wrote a signing key.'
      continue
    }
    $selected = [IO.File]::ReadAllText($keyFile)
    Assert-Signing ($selected.StartsWith("-----BEGIN $($case.Label)-----") -and -not $selected.Contains('BEGIN PUBLIC KEY')) "Wrong PEM block persisted: $($case.Name)"
    $signer = [Security.Cryptography.RSA]::Create()
    try {
      $signer.ImportFromPem($selected)
      $probe = [Text.Encoding]::UTF8.GetBytes('Disposable persisted signing-key check')
      $signature = $signer.SignData($probe, [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pkcs1)
      Assert-Signing ($fixtureKey.VerifyData($probe, $signature, [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pkcs1)) "Persisted key cannot sign: $($case.Name)"
    } finally { $signer.Dispose() }
  }
  Write-Host 'PASS: private PEM formats, escaped newlines, public/private ordering, public-only and ambiguous-key rejection, secret clearing and installer-only compatibility.'
} finally {
  $fixtureKey.Dispose()
  [Environment]::SetEnvironmentVariable('UPDATE_SIGNING_KEY', $savedSecret)
  $resolved = [IO.Path]::GetFullPath($root)
  $tempPrefix = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
  if ($resolved.StartsWith($tempPrefix, [StringComparison]::OrdinalIgnoreCase) -and
      [IO.Path]::GetFileName($resolved) -match '^novora-signing-fixture-[0-9a-f]{32}$' -and (Test-Path -LiteralPath $resolved)) {
    Remove-Item -LiteralPath $resolved -Recurse -Force
  }
}
