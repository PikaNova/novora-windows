[CmdletBinding()]
param(
  [string]$InstallRoot = "$env:ProgramFiles\Novora",
  [string]$DataRoot = "$env:ProgramData\Novora",
  [switch]$PurgeData,
  [string]$DesktopPath,
  [string]$StartupPath,
  [switch]$LockAlreadyHeld,
  [string]$SystemFixture
)
$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot 'operation-progress.ps1')
$UninstallResidue = @()
function Get-NovoraRemovalReason {
  param($Failure)
  # Win32 codes survive locale differences: 5 = access denied, 32/33 = file or region locked.
  for ($exception = $Failure.Exception; $null -ne $exception; $exception = $exception.InnerException) {
    switch ($exception.HResult -band 0xFFFF) {
      5 { return '权限不足' }
      32 { return '文件被占用' }
      33 { return '文件被占用' }
    }
  }
  return ($Failure.Exception.Message -split '\r?\n' | Select-Object -First 1)
}
function Remove-NovoraUninstallPath {
  param([string]$Description, [string]$LiteralPath, [switch]$Recurse)
  if (-not (Test-Path -LiteralPath $LiteralPath)) { return }
  $failure = $null
  try { Remove-Item -LiteralPath $LiteralPath -Force -Recurse:$Recurse -ErrorAction Stop } catch { $failure = $_ }
  if (-not (Test-Path -LiteralPath $LiteralPath)) { return }
  $reason = if ($failure) { Get-NovoraRemovalReason $failure } else { '删除后路径仍存在，可能有进程持有句柄' }
  $script:UninstallResidue += "$Description（$LiteralPath）未能删除：$reason"
}
# Direct script calls hand off; only the Coordinator-owned child may perform system removal.
if (-not $LockAlreadyHeld) {
  if (-not $DesktopPath) { $DesktopPath = [Environment]::GetFolderPath('Desktop') }
  if (-not $StartupPath) { $StartupPath = [Environment]::GetFolderPath('Startup') }
  $arguments = @('--offline-uninstall', '--install-root', $InstallRoot, '--data-root', $DataRoot,
    '--desktop-path', $DesktopPath, '--startup-path', $StartupPath)
  if ($PurgeData) { $arguments += @('--purge-data', 'true') }
  & (Join-Path $InstallRoot 'NovoraUninstall.exe') @arguments
  if ($LASTEXITCODE -ne 0) { throw '稳定卸载入口准备失败。' }
  exit 10 # Handoff is not the final uninstall result.
}
if ($PurgeData) { throw '数据删除只允许由 Coordinator 的独立阶段执行。' }
# LockAlreadyHeld is a handoff contract, not permission to create a second removal pipeline.
$probe = New-Object Threading.Mutex($false, 'Global\Novora.DatabaseMaintenance')
$acquired = $false
try {
  try { $acquired = $probe.WaitOne(0) } catch [Threading.AbandonedMutexException] { $acquired = $true }
  if ($acquired) { throw '卸载系统入口只能在 Coordinator 持有维护锁时执行。' }
} finally { if ($acquired) { $probe.ReleaseMutex() }; $probe.Dispose() }
$request = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'uninstall-request.json') -Raw | ConvertFrom-Json
$journal = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'maintenance-transaction.json') -Raw | ConvertFrom-Json
if ($request.installRoot -ne [IO.Path]::GetFullPath($InstallRoot).TrimEnd('\') -or
    $request.dataRoot -ne [IO.Path]::GetFullPath($DataRoot).TrimEnd('\') -or
    $journal.Status -ne 'Running' -or $journal.CurrentStage -ne 'stop-system-entries' -or
    $journal.Checkpoint.AttemptId -ne $request.attemptId -or
    $journal.Checkpoint.AttemptRoot -ne $PSScriptRoot) { throw '卸载脚本与 Coordinator 的固定请求或执行阶段不匹配。' }

if ($SystemFixture) {
  if (-not $env:NOVORA_UNINSTALL_FIXTURE_ROOT -or
      [IO.Path]::GetFullPath($SystemFixture) -ne (Join-Path $env:NOVORA_UNINSTALL_FIXTURE_ROOT 'system-fixture.ps1') -or
      -not (Test-Path -LiteralPath (Join-Path $env:NOVORA_UNINSTALL_FIXTURE_ROOT 'fixture.marker'))) { throw '无效的隔离系统 fixture。' }
  . $SystemFixture
}
Assert-NovoraUpdateReady $InstallRoot -AllowUninstall
Get-NovoraServiceHostPath $InstallRoot -Registered | Out-Null
$postgresRoot = Join-Path $InstallRoot 'runtime\postgres'
if (-not (Test-Path -LiteralPath (Join-Path $postgresRoot 'bin\pg_ctl.exe') -PathType Leaf)) { $postgresRoot = Join-Path $InstallRoot 'postgres' }
Assert-NovoraServicePath NovoraPostgreSQL (Join-Path $postgresRoot 'bin\pg_ctl.exe') (Join-Path $DataRoot 'postgres-data')
Write-NovoraProgress -Stage uninstall -Item '停止 Novora 服务与独立数据库'
$serviceName = "Novora"
$postgresServiceName = "NovoraPostgreSQL"
$logDirectory = Join-Path $PSScriptRoot 'logs'
New-Item -ItemType Directory -Force -Path $logDirectory | Out-Null
try { Start-Transcript -Path (Join-Path $logDirectory 'uninstall.log') -Append | Out-Null } catch { }
$installPrefix = [IO.Path]::GetFullPath($InstallRoot).TrimEnd('\') + '\'
Get-Process -Name NovoraTray, NovoraLauncher -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($installPrefix, [StringComparison]::OrdinalIgnoreCase) } | Stop-Process -Force -ErrorAction Stop
$desktop = if ($DesktopPath) { [IO.Path]::GetFullPath($DesktopPath) } else { [Environment]::GetFolderPath('Desktop') }
$startup = if ($StartupPath) { [IO.Path]::GetFullPath($StartupPath) } else { [Environment]::GetFolderPath('Startup') }
$startMenu = if ($SystemFixture) { Join-Path $env:NOVORA_UNINSTALL_FIXTURE_ROOT 'start-menu' } else { Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\Novora' }
if (Get-Service -Name $serviceName -ErrorAction SilentlyContinue) {
  Request-NovoraService $serviceName stop
}
if (Get-Service -Name $postgresServiceName -ErrorAction SilentlyContinue) {
  Request-NovoraService $postgresServiceName stop
}
$deadline = (Get-Date).AddSeconds(30)
while ((Get-Date) -lt $deadline) {
  $novoraState = (Get-Service -Name $serviceName -ErrorAction SilentlyContinue).Status
  $postgresState = (Get-Service -Name $postgresServiceName -ErrorAction SilentlyContinue).Status
  if (($null -eq $novoraState -or $novoraState -eq 'Stopped') -and ($null -eq $postgresState -or $postgresState -eq 'Stopped')) { break }
  Write-NovoraProgress -Stage uninstall -Item "等待服务停止" -TimeoutSeconds 30
  Start-Sleep -Milliseconds 500
}

if (($novoraState -and $novoraState -ne 'Stopped') -or ($postgresState -and $postgresState -ne 'Stopped')) { throw '服务停止超时，未移除服务或数据库文件。' }
Write-NovoraProgress -Stage uninstall -Item '移除服务注册与系统入口'
foreach ($name in @($serviceName, $postgresServiceName)) {
  $deleted = Invoke-NovoraNative "$env:SystemRoot\System32\sc.exe" @('delete', $name)
  if ($deleted.ExitCode -notin @(0,1060)) { throw "服务 $name 移除失败（代码 $($deleted.ExitCode)）。" }
}

# 清理可能脱离 Windows 服务树运行的内嵌 Node.js/PostgreSQL 进程。
# 只匹配安装目录下的可执行文件或命令行，避免影响机器上的其它开发环境。
$installPrefix = ([IO.Path]::GetFullPath($InstallRoot)).TrimEnd('\') + '\'
Get-CimInstance Win32_Process -Filter "Name = 'NovoraServiceHost.exe' OR Name = 'node.exe' OR Name = 'postgres.exe' OR Name = 'pg_ctl.exe'" -ErrorAction SilentlyContinue |
  Where-Object {
    ($_.ExecutablePath -and ([IO.Path]::GetFullPath($_.ExecutablePath)).StartsWith($installPrefix, [StringComparison]::OrdinalIgnoreCase)) -or
    ($_.CommandLine -and $_.CommandLine.IndexOf($InstallRoot, [StringComparison]::OrdinalIgnoreCase) -ge 0)
  } |
  ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
$processDeadline = (Get-Date).AddSeconds(15)
while ((Get-Date) -lt $processDeadline) {
  $remaining = @(Get-CimInstance Win32_Process -Filter "Name = 'NovoraServiceHost.exe' OR Name = 'node.exe' OR Name = 'postgres.exe' OR Name = 'pg_ctl.exe' OR Name = 'NovoraLauncher.exe' OR Name = 'NovoraTray.exe'" -ErrorAction SilentlyContinue |
    Where-Object {
      ($_.ExecutablePath -and ([IO.Path]::GetFullPath($_.ExecutablePath)).StartsWith($installPrefix, [StringComparison]::OrdinalIgnoreCase)) -or
      ($_.CommandLine -and $_.CommandLine.IndexOf($InstallRoot, [StringComparison]::OrdinalIgnoreCase) -ge 0)
    })
  if ($remaining.Count -eq 0) { break }
  $remaining | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
  Start-Sleep -Milliseconds 500
}
if ($remaining.Count -gt 0) { throw '内嵌进程停止超时，未进入程序删除阶段。' }
# 系统入口阶段结束前关闭日志；事务日志保存在外部 attempt，不属于数据删除范围。
try { Stop-Transcript | Out-Null } catch { }
if (Get-NetFirewallRule -DisplayName "Novora LAN Server" -ErrorAction SilentlyContinue) {
  try { Remove-NetFirewallRule -DisplayName "Novora LAN Server" -ErrorAction Stop }
  catch { $script:UninstallResidue += "防火墙规则 Novora LAN Server 未能删除：$(Get-NovoraRemovalReason $_)" }
}
if (Get-ScheduledTask -TaskName 'Novora Daily Backup' -ErrorAction SilentlyContinue) {
  try { Unregister-ScheduledTask -TaskName 'Novora Daily Backup' -Confirm:$false -ErrorAction Stop }
  catch { $script:UninstallResidue += "计划任务 Novora Daily Backup 未能删除：$(Get-NovoraRemovalReason $_)" }
}
foreach ($shortcut in @((Join-Path $desktop 'Novora.lnk'), (Join-Path $startup 'Novora 托盘.lnk'), (Join-Path $startMenu 'Novora.lnk'), (Join-Path $startMenu 'Novora 托盘.lnk'))) {
  Remove-NovoraUninstallPath '快捷方式' $shortcut
}
if ((Test-Path -LiteralPath $startMenu) -and @(Get-ChildItem -LiteralPath $startMenu -Force).Count -eq 0) { Remove-NovoraUninstallPath '开始菜单目录' $startMenu }
if ($UninstallResidue.Count) {
  foreach ($entry in $UninstallResidue) { Write-Warning "卸载残留：$entry" }
  $detail = "Novora 服务与系统入口已移除，但有 $($UninstallResidue.Count) 项残留（文件被占用或权限不足）：$($UninstallResidue -join '；')。请关闭占用程序后，从保留的卸载入口继续原事务。"
  Write-Warning $detail
  # 升级流程只把进度快照里的失败原因显示给操作员，退出码本身没有细节。
  Write-NovoraProgress -Stage uninstall -Item '移除服务注册与系统入口' -Status failed -Message $detail
  exit 1
}
Write-NovoraProgress -Stage uninstall -Item '系统入口已移除，继续受管文件删除阶段'
Write-Host 'Novora 系统入口移除阶段完成。'
