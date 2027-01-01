# System-operation model only. The real uninstall.ps1 owns ordering, errors and shortcut/file removal.
$script:FixtureRoot = [IO.Path]::GetFullPath($env:NOVORA_UNINSTALL_FIXTURE_ROOT)
function Write-FixtureEvent([string]$Action) {
  $journal = Get-Content -LiteralPath (Join-Path $env:NOVORA_UNINSTALL_ATTEMPT_DIR 'maintenance-transaction.json') -Raw | ConvertFrom-Json
  if ($journal.CurrentStage -ne 'stop-system-entries') { throw 'Script executed outside coordinator stage.' }
  $mutex = New-Object Threading.Mutex($false, 'Global\Novora.DatabaseMaintenance')
  $acquired = $false
  try { try { $acquired = $mutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $acquired = $true }; if ($acquired) { throw 'Coordinator lock not held during system operation.' } }
  finally { if ($acquired) { $mutex.ReleaseMutex() }; $mutex.Dispose() }
  Add-Content -LiteralPath (Join-Path $script:FixtureRoot 'system-events.txt') -Value $Action
}
function Assert-FixturePath([string]$Path) {
  if (-not [IO.Path]::GetFullPath($Path).StartsWith($script:FixtureRoot + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'System operation escaped fixture root.' }
}
function Assert-NovoraUpdateReady([string]$InstallRoot, [switch]$AllowUninstall) { Assert-FixturePath $InstallRoot; Write-FixtureEvent 'precheck' }
function Get-NovoraServiceHostPath([string]$InstallRoot, [switch]$Registered) { Assert-FixturePath $InstallRoot; return (Join-Path $InstallRoot 'NovoraServiceHost.exe') }
function Assert-NovoraServicePath([string]$Name, [string]$Executable, [string]$Data) { Assert-FixturePath $Executable; Assert-FixturePath $Data; Write-FixtureEvent "validate:$Name" }
function Get-Service { param([string]$Name) if (Test-Path -LiteralPath (Join-Path $script:FixtureRoot ('service-' + $Name))) { return [pscustomobject]@{ Status = (Get-Content -LiteralPath (Join-Path $script:FixtureRoot ('service-' + $Name)) -Raw).Trim() } } }
function Request-NovoraService([string]$Name, [string]$Action) {
  Write-FixtureEvent "service-${Action}:$Name"
  if (Test-Path -LiteralPath (Join-Path $script:FixtureRoot 'fail-stop')) { throw 'fixture service stop failure' }
  Set-Content -LiteralPath (Join-Path $script:FixtureRoot ('service-' + $Name)) -Value 'Stopped'
}
function Invoke-NovoraNative([string]$FilePath, [string[]]$Arguments) {
  Write-FixtureEvent ('native:' + ($Arguments -join ':'))
  if ([IO.Path]::GetFileName($FilePath) -ne 'sc.exe' -or $Arguments[0] -ne 'delete' -or $Arguments[1] -notin @('Novora', 'NovoraPostgreSQL')) { throw 'Unexpected native system operation' }
  $path = Join-Path $script:FixtureRoot ('service-' + $Arguments[1])
  if (Test-Path -LiteralPath $path) {
    if ((Get-Content -LiteralPath $path -Raw).Trim() -ne 'Stopped') { throw 'Service deleted before stop' }
    Remove-Item -LiteralPath $path -Force
  }
  return [pscustomobject]@{ ExitCode = 0 }
}
function Get-Process { param($Name) @() }
function Get-CimInstance { param($ClassName, $Filter) @() }
function Stop-Process { [CmdletBinding()] param([Parameter(ValueFromPipeline=$true)]$InputObject, [int]$Id, [switch]$Force) process { if ($InputObject -or $Id) { throw 'No fixture process may be terminated.' } } }
function Get-NetFirewallRule { param($DisplayName) if (Test-Path -LiteralPath (Join-Path $script:FixtureRoot 'firewall')) { [pscustomobject]@{ DisplayName = $DisplayName } } }
function Remove-NetFirewallRule { param($DisplayName) Write-FixtureEvent "firewall:$DisplayName"; Remove-Item -LiteralPath (Join-Path $script:FixtureRoot 'firewall') -Force }
function Get-ScheduledTask { param($TaskName) if (Test-Path -LiteralPath (Join-Path $script:FixtureRoot 'backup-task')) { [pscustomobject]@{ TaskName = $TaskName } } }
function Unregister-ScheduledTask { param($TaskName, [switch]$Confirm) Write-FixtureEvent "task:$TaskName"; Remove-Item -LiteralPath (Join-Path $script:FixtureRoot 'backup-task') -Force }
