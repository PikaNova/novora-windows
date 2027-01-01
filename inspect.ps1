[CmdletBinding()]
param([string]$InstallRoot = "$env:ProgramFiles\Novora", [string]$DataRoot = "$env:ProgramData\Novora")
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'operation-progress.ps1')
$warnings = @()
function Write-InspectionProgress([int]$Current, [int]$Total, [string]$Message) {
  try { [Console]::Error.WriteLine("NOVORA_INSPECT_PROGRESS|$Current|$Total|$Message") } catch { }
}
$inspectionTotal = 7
Write-InspectionProgress 0 $inspectionTotal '正在启动检查脚本'
function Read-ServiceConfig([string]$Name) {
  try {
    $item = Get-CimInstance Win32_Service -Filter "Name='$Name'" -ErrorAction Stop
    if (-not $item) { return @{ state = '未安装'; startMode = 'Unknown'; pid = 0; recovery = '未知' } }
    $recovery = '未知'
    try {
      $key = Get-ItemProperty -LiteralPath "HKLM:\SYSTEM\CurrentControlSet\Services\$Name" -ErrorAction Stop
      if ($key.FailureActions) {
        $bytes = [byte[]]$key.FailureActions
        if ($bytes.Length -ge 20) {
          $count = [BitConverter]::ToUInt32($bytes, 12)
          $offset = [BitConverter]::ToUInt32($bytes, 16)
          $enabled = $false
          for ($index = 0; $index -lt $count -and ($offset + $index * 8 + 8) -le $bytes.Length; $index++) {
            if ([BitConverter]::ToUInt32($bytes, ($offset + $index * 8)) -eq 1) { $enabled = $true }
          }
          $recovery = if ($enabled) { '已启用' } else { '未启用' }
        }
      } else { $recovery = '未启用' }
    } catch { }
    return @{ state = $item.State; startMode = $item.StartMode; pid = $item.ProcessId; recovery = $recovery }
  } catch { return @{ state = '无法读取'; startMode = 'Unknown'; pid = 0; recovery = '未知' } }
}
Write-InspectionProgress 1 $inspectionTotal '正在读取 Windows 服务状态'
$firewall = '未知'
$lanAccess = $null
$rules = $null
try {
  $rules = @(Get-NetFirewallRule -DisplayName 'Novora LAN Server' -ErrorAction Stop)
} catch {
  # 定向查询在规则不存在时抛 NotFound，这属于“未配置”；只有真正读不到才记为警告。
  if ($_.CategoryInfo.Category -eq 'ObjectNotFound') { $rules = @() } else { $warnings += '无法读取防火墙，请以管理员身份检查。' }
}
if ($null -ne $rules) {
  if (-not $rules.Count) { $firewall = '未配置'; $lanAccess = $false }
  else {
    $lanAccess = [bool]($rules | Where-Object { $_.Enabled -eq 'True' -and $_.Action -eq 'Allow' -and $_.Direction -eq 'Inbound' })
    $firewall = ($rules | ForEach-Object {
      $ports = $_ | Get-NetFirewallPortFilter
      $addresses = $_ | Get-NetFirewallAddressFilter
      "启用=$($_.Enabled); 操作=$($_.Action); 配置=$($_.Profile); 端口=$($ports.LocalPort -join ','); 来源=$($addresses.RemoteAddress -join ',')"
    }) -join [Environment]::NewLine
  }
}
Write-InspectionProgress 2 $inspectionTotal '正在读取防火墙规则'
$state = $null
try { $state = Get-Content -LiteralPath (Join-Path $DataRoot 'config\windows-initialized.json') -Raw | ConvertFrom-Json } catch { }
Write-InspectionProgress 3 $inspectionTotal '正在读取初始化记录'
$backupSchedule = '未知'
$backupDaily = $null
$task = $null
try {
  $task = @(Get-ScheduledTask -TaskName 'Novora Daily Backup' -ErrorAction Stop)
} catch {
  if ($_.CategoryInfo.Category -eq 'ObjectNotFound') { $task = @() } else { $warnings += '无法读取自动备份计划。' }
}
if ($null -ne $task) {
  $backupDaily = [bool]($task -and $task.State -ne 'Disabled')
  $backupSchedule = if ($task) { "$($task.State) · $($task.Triggers.StartBoundary -join ', ')" } else { '未配置' }
}
Write-InspectionProgress 4 $inspectionTotal '正在读取自动备份计划'
$applicationRoot = $InstallRoot
$activePath = Join-Path $InstallRoot 'active-version.json'
if (Test-Path -LiteralPath $activePath -PathType Leaf) {
  try {
    $active = [IO.File]::ReadAllText($activePath) | ConvertFrom-Json
    if (-not (Test-NovoraActiveVersionPointer $active)) { throw '活动版本指针无效。' }
    if ([string]$active.directory -ne '.') {
      $candidate = [IO.Path]::GetFullPath((Join-Path $InstallRoot ([string]$active.directory).Replace('/', '\')))
      $installPrefix = [IO.Path]::GetFullPath($InstallRoot).TrimEnd('\') + '\'
      if (-not $candidate.StartsWith($installPrefix, [StringComparison]::OrdinalIgnoreCase) -or -not (Test-Path -LiteralPath $candidate -PathType Container)) { throw '活动版本目录不存在。' }
      $applicationRoot = $candidate
    }
  } catch { $warnings += '活动版本目录无法读取，请检查 active-version.json。' }
}
Write-InspectionProgress 5 $inspectionTotal '正在定位活动版本与运行时'
$postgresRoot = Get-NovoraPostgresRoot $InstallRoot
# The service host is part of the active version payload. Keep legacy root installs working when no active pointer exists.
$files = @(
  @{ name = 'NovoraServiceHost.exe'; path = (Join-Path $applicationRoot 'NovoraServiceHost.exe'); required = $true },
  @{ name = 'runtime\node.exe'; path = (Join-Path $InstallRoot 'runtime\node.exe'); required = $true },
  @{ name = 'runtime\postgres\bin\initdb.exe'; path = (Join-Path $postgresRoot 'bin\initdb.exe'); required = $true },
  @{ name = 'runtime\postgres\bin\pg_ctl.exe'; path = (Join-Path $postgresRoot 'bin\pg_ctl.exe'); required = $true },
  @{ name = 'runtime\postgres\bin\psql.exe'; path = (Join-Path $postgresRoot 'bin\psql.exe'); required = $true },
  @{ name = 'runtime\postgres\bin\pg_dump.exe'; path = (Join-Path $postgresRoot 'bin\pg_dump.exe'); required = $true },
  @{ name = 'runtime\postgres\bin\pg_restore.exe'; path = (Join-Path $postgresRoot 'bin\pg_restore.exe'); required = $true },
  @{ name = 'server-build\server\serve.js'; path = (Join-Path $applicationRoot 'server-build\server\serve.js'); required = $true },
  @{ name = 'dist\index.html'; path = (Join-Path $applicationRoot 'dist\index.html'); required = $true },
  @{ name = 'initialize.ps1'; path = (Join-Path $InstallRoot 'initialize.ps1'); required = $true },
  @{ name = 'operation-progress.ps1'; path = (Join-Path $InstallRoot 'operation-progress.ps1'); required = $true },
  @{ name = 'provision-services.ps1'; path = (Join-Path $InstallRoot 'provision-services.ps1'); required = $true },
  @{ name = 'backup.ps1'; path = (Join-Path $InstallRoot 'backup.ps1'); required = $true },
  @{ name = 'tray\NovoraTray.exe'; path = (Join-Path (Get-NovoraClientRoot $InstallRoot) 'tray\NovoraTray.exe'); required = $false }
)
Write-InspectionProgress 6 $inspectionTotal '正在检查运行文件并整理结果'
[ordered]@{
  service = (Read-ServiceConfig 'Novora')
  database = (Read-ServiceConfig 'NovoraPostgreSQL')
  firewall = $firewall
  lanAccess = $lanAccess
  backupDaily = $backupDaily
  backupSchedule = $backupSchedule
  trayStartup = (Test-Path -LiteralPath (Join-Path ([Environment]::GetFolderPath('Startup')) 'Novora 托盘.lnk'))
  desktopShortcut = (Test-Path -LiteralPath (Join-Path ([Environment]::GetFolderPath('Desktop')) 'Novora.lnk'))
  startMenuShortcut = (Test-Path -LiteralPath (Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\Novora\Novora.lnk'))
  initialized = [bool]($state -and $state.completed)
  files = @($files | ForEach-Object { @{ name = $_.name; exists = (Test-Path -LiteralPath $_.path -PathType Leaf); required = $_.required } })
  warnings = $warnings
} | ConvertTo-Json -Depth 6 -Compress
