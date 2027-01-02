#requires -Version 7.0
# Materialize Inno's actual [Files] rules, then execute launch-setup's real
# pre-worker path. Only protected-file ACL creation is adapted to plain fixture I/O.
# No worker, services, registry, tasks, UAC or installed instance is touched.
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
function Assert-Layout([bool]$Condition, [string]$Message) {
  if (-not $Condition) { throw $Message }
}
$root = Join-Path ([IO.Path]::GetTempPath()) ('novora-inno-layout-' + [Guid]::NewGuid().ToString('N'))
$oldBundle = $env:DOTNET_BUNDLE_EXTRACT_BASE_DIR
New-Item -ItemType Directory -Path $root | Out-Null
try {
  $stage = Join-Path $root 'stage'
  foreach ($name in @('updater\NovoraUpdater.exe', 'desktop\NovoraLauncher.exe', 'runtime\node.exe', 'runtime\postgres\bin\postgres.exe', 'vc_redist.x64.exe', 'webview2-runtime-installer.exe', 'payload-files.json')) {
    $file = Join-Path $stage $name
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $file) | Out-Null
    [IO.File]::WriteAllText($file, 'fixture')
  }
  Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'launch-setup.ps1') -Destination $stage
  [IO.File]::WriteAllText((Join-Path $stage 'payload-hashes.json'), '{"format":1,"targetProduct":"PikaNova/Novora","version":"9.8.7","buildId":"012345abcdef","files":[]}')
  $inno = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'Novora.iss'))
  $section = [regex]::Match($inno, '(?ms)^\[Files\]\s*$(.*?)^\[').Groups[1].Value
  Assert-Layout ($section.Length -gt 0) 'Inno [Files] section missing.'
  $firstRuntime = $section.IndexOf('Source: "{#PayloadDir}\vc_redist.x64.exe"')
  foreach ($script in @('install-preflight.ps1', 'stop-running-clients.ps1', 'prepare-attempt-directory.ps1', 'require-runtime-restart.ps1')) {
    $index = $section.IndexOf('Source: "' + $script + '"')
    Assert-Layout ($index -ge 0 -and $index -lt $firstRuntime) "Preparation script is behind a runtime: $script"
  }
  foreach ($runtime in @('vc_redist.x64.exe', 'webview2-runtime-installer.exe')) {
    $line = @($section -split '\r?\n' | Where-Object { $_.Contains('Source: "{#PayloadDir}\' + $runtime + '"') })
    Assert-Layout ($line.Count -eq 1 -and $line[0] -match 'Flags: dontcopy solidbreak') "Runtime must start a separate solid block: $runtime"
  }
  $rules = foreach ($line in ($section -split '\r?\n')) {
    if ([string]::IsNullOrWhiteSpace($line) -or $line.TrimStart().StartsWith(';')) { continue }
    $fields = @{}
    foreach ($field in ($line -split ';')) {
      $pair = $field.Trim() -split ':', 2
      Assert-Layout ($pair.Count -eq 2) "Unsupported Inno field: $field"
      $fields[$pair[0]] = $pair[1].Trim().Trim('"')
    }
    if (($fields.Flags -split '\s+') -contains 'dontcopy') { continue }
    # Conditional payload release would recreate the missing-upgrade-entry bug.
    Assert-Layout (-not $fields.ContainsKey('Check')) "Payload rule must serve every setup mode: $line"
    Assert-Layout ($fields.Source.StartsWith('{#PayloadDir}\')) "Unexpected non-payload installed rule: $line"
    Assert-Layout ($fields.DestDir.StartsWith('{code:GetAttemptRoot}')) "Payload escaped attempt directory: $line"
    $fields
  }
  Assert-Layout (@($rules).Count -eq 1) 'Complete payload must have exactly one installed representation.'
  foreach ($scene in @(
    @{ Kind = 'fresh'; Mode = 'Setup' },
    @{ Kind = 'existing'; Mode = 'Resume' },
    @{ Kind = 'existing'; Mode = 'Repair' }
  )) {
    foreach ($isSilent in @($false, $true)) {
      $attempt = Join-Path $root ('data\Updates\attempt-' + $scene.Mode + '-' + $isSilent)
      $copied = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
      foreach ($rule in $rules) {
        $source = $rule.Source.Replace('{#PayloadDir}', $stage)
        $destination = $rule.DestDir.Replace('{code:GetAttemptRoot}', $attempt)
        $base = Split-Path -Parent $source
        $recursive = ($rule.Flags -split '\s+') -contains 'recursesubdirs'
        foreach ($file in (Get-ChildItem -Path $source -File -Recurse:$recursive)) {
          $relative = [IO.Path]::GetRelativePath($base, $file.FullName)
          $target = Join-Path $destination $relative
          Assert-Layout ($copied.Add($target)) "Duplicate installed representation: $target"
          New-Item -ItemType Directory -Force -Path (Split-Path -Parent $target) | Out-Null
          Copy-Item -LiteralPath $file.FullName -Destination $target
        }
      }
      $expected = @(Get-ChildItem -LiteralPath $stage -File -Recurse)
      Assert-Layout ($copied.Count -eq $expected.Count) 'Incomplete staged inventory.'
      foreach ($file in $expected) {
        $target = Join-Path $attempt ([IO.Path]::GetRelativePath($stage, $file.FullName))
        Assert-Layout ([Convert]::ToBase64String([IO.File]::ReadAllBytes($file.FullName)) -ceq [Convert]::ToBase64String([IO.File]::ReadAllBytes($target))) "Staged bytes differ: $target"
      }
      # Run the production entry up to (not including) Start-Process. This reads
      # the staged manifest and produces the real handoff and worker arguments.
      & {
        $tokens = $null; $errors = $null
        $entry = Join-Path $attempt 'launch-setup.ps1'
        $ast = [Management.Automation.Language.Parser]::ParseFile($entry, [ref]$tokens, [ref]$errors)
        Assert-Layout ($errors.Count -eq 0) 'Staged launch entry does not parse.'
        foreach ($name in @('Write-LocalInstallHandoff', 'Write-InstallTrace', 'Quote-WindowsArgument')) {
          $definition = $ast.Find({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $name }, $true)
          . ([scriptblock]::Create($definition.Extent.Text))
        }
        function Write-ProtectedHandoffFile([string]$Path, [string]$Content) { [IO.File]::WriteAllText($Path, $Content) }
        $InstallRoot = Join-Path $root 'program'
        $DataRoot = Join-Path $root 'data'
        $AttemptRoot = $attempt
        $Version = '9.8.7'; $InstallKind = $scene.Kind; $Mode = $scene.Mode
        $Silent = [switch]$isSilent
        $ExpectedManifestSha256 = (Get-FileHash -LiteralPath (Join-Path $attempt 'payload-hashes.json') -Algorithm SHA256).Hash
        $script:InstallTracePath = Join-Path $root 'handoff.log'
        $script:InstallParentPid = 0
        New-Item -ItemType Directory -Path ($attempt + '-bundle') | Out-Null
        $main = @($ast.EndBlock.Statements | Where-Object { $_ -is [Management.Automation.Language.TryStatementAst] })[-1]
        $preWorker = [Collections.Generic.List[string]]::new()
        foreach ($statement in $main.Body.Statements) {
          if ($statement -is [Management.Automation.Language.AssignmentStatementAst] -and $statement.Left.Extent.Text -eq '$process') { break }
          $preWorker.Add($statement.Extent.Text)
        }
        . ([scriptblock]::Create($preWorker -join "`n"))
        $record = Get-Content -LiteralPath (Join-Path ($attempt + '-bundle') 'install-handoff.json') -Raw | ConvertFrom-Json
        $expectedMode = if ($Mode -eq 'Repair') { '--offline-repair' } elseif ($isSilent) { '--offline-full-install' } else { '--full-install-ui' }
        Assert-Layout ($arguments[0] -eq $expectedMode -and $arguments -contains $record.attemptId) 'Worker mode/attempt handoff mismatch.'
        Assert-Layout ($record.operation -eq $(if ($Mode -eq 'Repair') { 'repair' } else { 'full-install' }) -and $record.silent -eq $isSilent) 'Confirmation mode/operation mismatch.'
        Assert-Layout ($record.manifestSha256 -ieq $ExpectedManifestSha256 -and [IO.File]::Exists($updater)) 'Manifest/updater unavailable at handoff.'
      }
      Write-Host "PASS: $($scene.Kind)/$($scene.Mode), silent=${isSilent}: identical complete inventory and executable pre-worker handoff"
    }
  }
  Write-Host 'INNO PAYLOAD LAYOUT SMOKE PASS (6 paths; fixture ACL writer, no worker launched)'
} finally {
  $env:DOTNET_BUNDLE_EXTRACT_BASE_DIR = $oldBundle
  $resolved = [IO.Path]::GetFullPath($root)
  $prefix = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\') + '\'
  if (-not $resolved.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase) -or [IO.Path]::GetFileName($resolved) -notmatch '^novora-inno-layout-[a-f0-9]{32}$') { throw 'Unsafe fixture cleanup path.' }
  Remove-Item -LiteralPath $resolved -Recurse -Force
}
