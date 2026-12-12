[CmdletBinding()]
param([Parameter(Mandatory = $true)][string]$MaintenanceExe)
$ErrorActionPreference = 'Stop'
$root = Join-Path $env:TEMP ('novora-maintenance-check-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $root | Out-Null
$runner = Join-Path $root 'fixture-runner.ps1'
$progress = @'
param([string]$InstallRoot, [string]$DataRoot, [switch]$Headless, [switch]$LockAlreadyHeld, [switch]$Silent)
function Write-FixtureProgress([string]$Stage, [string]$Item, [string]$Status = 'running', [int]$Current = 0, [int]$Total = 0) {
  $event = @{ stage = $Stage; item = $Item; status = $Status; current = $Current; total = $Total; elapsedSeconds = $Current; timeoutSeconds = 30; bytesCurrent = $Current * 1024; bytesTotal = $Total * 1024; filesCurrent = $Current; filesTotal = $Total; message = ''; healthAttempt = 0; healthRemainingSeconds = 0; lastResponse = '' } | ConvertTo-Json -Compress
  $tmp = "$env:NOVORA_PROGRESS_FILE.tmp"
  [IO.File]::WriteAllText($tmp, $event, (New-Object Text.UTF8Encoding($false)))
  Move-Item -LiteralPath $tmp -Destination $env:NOVORA_PROGRESS_FILE -Force
}
Write-FixtureProgress 'deploy' 'fixture deployment' running 0 3
Start-Sleep -Milliseconds 1200
Write-FixtureProgress 'deploy' 'fixture deployment' running 2 3
Start-Sleep -Milliseconds 1200
Write-FixtureProgress 'deploy' 'fixture deployment' succeeded 3 3
'@
[IO.File]::WriteAllText($runner, $progress, (New-Object Text.UTF8Encoding($true)))
function Invoke-Maintenance([string[]]$Arguments) {
  $startInfo = New-Object Diagnostics.ProcessStartInfo
  $startInfo.FileName = $MaintenanceExe
  $startInfo.UseShellExecute = $false
  $startInfo.CreateNoWindow = $true
  $quotedArguments = @($Arguments | ForEach-Object {
    if ($_ -match '\s') { '"' + $_.Replace('"', '\"') + '"' } else { $_ }
  })
  $startInfo.Arguments = [string]::Join(' ', $quotedArguments)
  $started = [Diagnostics.Process]::Start($startInfo)
  $started.WaitForExit()
  return $started.ExitCode
}
try {
  $exitCode = Invoke-Maintenance @('--silent','--runner',$runner,'--install-root',$root,'--data-root',$root,'--','--TargetVersion','2.8.4')
  if ($exitCode -ne 0) { throw "Maintenance host did not propagate a successful runner exit code: $exitCode" }
  Write-Output 'PASS: maintenance host consumes structured progress and propagates success'

  $childProgress = $progress.Replace("Write-FixtureProgress 'deploy' 'fixture deployment' succeeded 3 3", @"
`$childScript = Join-Path `$DataRoot 'fixture-child.ps1'
`$childPidPath = Join-Path `$DataRoot 'fixture-child.pid'
[IO.File]::WriteAllText(`$childScript, "[IO.File]::WriteAllText('$childPidPath', [string]`$PID); Start-Sleep -Seconds 30", (New-Object Text.UTF8Encoding(`$false)))
`$child = Start-Process powershell.exe -ArgumentList @('-NoProfile','-NonInteractive','-File',`$childScript) -PassThru -WindowStyle Hidden
[IO.File]::WriteAllText(`$childPidPath, [string]`$child.Id, (New-Object Text.UTF8Encoding(`$false)))
for (`$attempt = 0; `$attempt -lt 20 -and -not (Test-Path -LiteralPath `$childPidPath); `$attempt++) { Start-Sleep -Milliseconds 100 }
Write-FixtureProgress 'deploy' 'fixture deployment' succeeded 3 3
"@)
  [IO.File]::WriteAllText($runner, $childProgress, (New-Object Text.UTF8Encoding($true)))
  $exitCode = Invoke-Maintenance @('--silent','--runner',$runner,'--install-root',$root,'--data-root',$root,'--','--TargetVersion','2.8.4')
  if ($exitCode -ne 0) { throw "Maintenance host rejected a successful runner with a live child: $exitCode" }
  $childPid = [int][IO.File]::ReadAllText((Join-Path $root 'fixture-child.pid'))
  if (-not (Get-Process -Id $childPid -ErrorAction SilentlyContinue)) { throw 'Maintenance host killed a child after a successful runner exit.' }
  Stop-Process -Id $childPid -Force -ErrorAction SilentlyContinue
  Write-Output 'PASS: successful runner with a live child remains successful and preserves the child'

  [IO.File]::WriteAllText($runner, $progress.Replace("Start-Sleep -Milliseconds 1200", 'Start-Sleep -Seconds 120'), (New-Object Text.UTF8Encoding($true)))
  $exitCode = Invoke-Maintenance @('--silent','--timeout-seconds','60','--runner',$runner,'--install-root',$root,'--data-root',$root,'--','--TargetVersion','2.8.4')
  if ($exitCode -eq 0) { throw 'Maintenance host did not fail a timed-out runner.' }
  Write-Output 'PASS: maintenance host terminates a timed-out runner with a nonzero exit code'
} finally {
  Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
}
