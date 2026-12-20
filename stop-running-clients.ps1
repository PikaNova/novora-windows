[CmdletBinding()]
param(
  [Parameter(Mandatory = $true)][string]$InstallRoot,
  [switch]$CheckOnly,
  [ValidateRange(1, 30)][int]$GraceSeconds = 8
)
$ErrorActionPreference = 'Stop'
$prefix = [IO.Path]::GetFullPath($InstallRoot).TrimEnd('\') + '\'
$names = @('NovoraLauncher.exe', 'NovoraTray.exe')
function Get-NovoraRunningClients {
  @(Get-CimInstance Win32_Process -ErrorAction Stop | Where-Object {
    $_.Name -in $names -and $_.ExecutablePath -and
      [IO.Path]::GetFullPath([string]$_.ExecutablePath).StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)
  })
}
$targets = @(Get-NovoraRunningClients)
if ($CheckOnly) {
  if ($targets.Count -gt 0) { exit 10 }
  exit 0
}
foreach ($target in $targets) {
  try {
    $process = Get-Process -Id ([int]$target.ProcessId) -ErrorAction Stop
    if (-not $process.HasExited) { [void]$process.CloseMainWindow() }
    $process.Dispose()
  } catch { }
}
$deadline = (Get-Date).AddSeconds($GraceSeconds)
do {
  Start-Sleep -Milliseconds 250
  $remaining = @(Get-NovoraRunningClients)
} while ($remaining.Count -gt 0 -and (Get-Date) -lt $deadline)
if ($remaining.Count -gt 0) {
  foreach ($target in $remaining) {
    & (Join-Path $env:SystemRoot 'System32\taskkill.exe') /PID ([string]$target.ProcessId) /T /F | Out-Null
  }
  Start-Sleep -Milliseconds 500
  $remaining = @(Get-NovoraRunningClients)
}
if ($remaining.Count -gt 0) { exit 1 }
exit 0