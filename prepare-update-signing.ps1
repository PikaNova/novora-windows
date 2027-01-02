#requires -Version 7.0
[CmdletBinding()]
param(
  [Parameter(Mandatory)][string]$TrustFile,
  [string]$SigningKeyFile
)
$ErrorActionPreference = 'Stop'
$rsa = [Security.Cryptography.RSA]::Create()
try {
  # Read the secret from the environment, never a command-line argument or script output.
  $pem = $env:UPDATE_SIGNING_KEY
  if ([string]::IsNullOrWhiteSpace($pem)) { throw 'NOVORA_UPDATE_SIGNING_KEY_PEM is empty.' }
  $pem = $pem.Trim().Replace('\r\n', "`n").Replace('\n', "`n").Replace('\r', "`n")
  $blocks = [regex]::Matches($pem, '-----BEGIN (?<label>[A-Z0-9 ]+)-----\s*(?<body>.*?)\s*-----END \k<label>-----', [Text.RegularExpressions.RegexOptions]::Singleline)
  $privateBlocks = @($blocks | Where-Object { $_.Groups['label'].Value -in @('PRIVATE KEY', 'RSA PRIVATE KEY') })
  if ($privateBlocks.Count -gt 1) { throw 'NOVORA_UPDATE_SIGNING_KEY_PEM contains multiple private keys. Supply exactly one signing identity.' }
  if ($privateBlocks.Count -eq 1) {
    $selected = $privateBlocks[0]
  } elseif ($SigningKeyFile) {
    throw 'NOVORA_UPDATE_SIGNING_KEY_PEM must contain an unencrypted RSA private key (PRIVATE KEY or RSA PRIVATE KEY). A public key cannot sign a complete distribution.'
  } else {
    # Public-only trust remains valid for the existing installer-only candidate workflows.
    $publicBlocks = @($blocks | Where-Object { $_.Groups['label'].Value -in @('PUBLIC KEY', 'RSA PUBLIC KEY') })
    if ($publicBlocks.Count -ne 1) { throw 'NOVORA_UPDATE_SIGNING_KEY_PEM must contain one RSA private key or one unambiguous public key for an installer-only candidate.' }
    $selected = $publicBlocks[0]
  }
  $body = $selected.Groups['body'].Value -replace '\s', ''
  if ($body -notmatch '^[A-Za-z0-9+/]+={0,2}$') { throw 'NOVORA_UPDATE_SIGNING_KEY_PEM has an invalid PEM key body.' }
  $lines = [Collections.Generic.List[string]]::new()
  for ($offset = 0; $offset -lt $body.Length; $offset += 64) {
    $lines.Add($body.Substring($offset, [Math]::Min(64, $body.Length - $offset)))
  }
  $label = $selected.Groups['label'].Value
  $normalized = "-----BEGIN $label-----`n$($lines -join "`n")`n-----END $label-----"
  try { $rsa.ImportFromPem($normalized) }
  catch { throw 'NOVORA_UPDATE_SIGNING_KEY_PEM does not contain an importable RSA key.' }
  if ($SigningKeyFile -and $rsa.KeySize -lt 2048) { throw 'Update signing requires an RSA private key of at least 2048 bits.' }
  $publicKey = $rsa.ExportSubjectPublicKeyInfoPem()
  if ($privateBlocks.Count -eq 1) {
    $verifier = [Security.Cryptography.RSA]::Create()
    try {
      $probe = [Text.Encoding]::UTF8.GetBytes('Novora update signing preflight')
      $verifier.ImportFromPem($publicKey)
      try { $signature = $rsa.SignData($probe, [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pkcs1) }
      catch { throw 'NOVORA_UPDATE_SIGNING_KEY_PEM could not sign the preflight data. A usable RSA private key is required.' }
      if (-not $verifier.VerifyData($probe, $signature, [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pkcs1)) {
        throw 'Update signing preflight verification failed.'
      }
    } finally { $verifier.Dispose() }
  }
  # Write no files until key selection, import and required signing checks have passed.
  $utf8 = [Text.UTF8Encoding]::new($false)
  if ($SigningKeyFile) { [IO.File]::WriteAllText($SigningKeyFile, $normalized, $utf8) }
  $trust = [ordered]@{ repository = 'PikaNova/Novora'; authorBaseUrl = 'https://update.novorahub.top/'; publicKeyPem = $publicKey }
  [IO.File]::WriteAllText($TrustFile, ($trust | ConvertTo-Json -Depth 4), $utf8)
  if ($privateBlocks.Count -eq 1) { Write-Host 'Update signing preflight passed: RSA private key selected; signing and verification succeeded.' }
  else { Write-Host 'Update public-key trust prepared for an installer-only candidate; no signing key was written.' }
} finally {
  $rsa.Dispose()
  $env:UPDATE_SIGNING_KEY = ''
}
