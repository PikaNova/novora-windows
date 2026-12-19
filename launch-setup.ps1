[CmdletBinding()]
param(
  [Parameter(Mandatory = $true)][string]$InstallRoot,
  [Parameter(Mandatory = $true)][string]$StagingRoot,
  [Parameter(Mandatory = $true)][string]$DataRoot,
  [Parameter(Mandatory = $true)][string]$Version,
  [Parameter(Mandatory = $true)][ValidateSet('fresh', 'existing')][string]$InstallKind,
  [Parameter(Mandatory = $true)][ValidateSet('Setup', 'Resume')][string]$Mode,
  [int]$SetupProcessId = 0,
  [switch]$Silent,
  [switch]$Continue
)
$ErrorActionPreference = 'Stop'

function Quote-WindowsArgument([string]$Value) {
  $builder = New-Object Text.StringBuilder
  [void]$builder.Append('"')
  $slashes = 0
  foreach ($character in $Value.ToCharArray()) {
    if ($character -eq '\') { $slashes++; continue }
    if ($character -eq '"') {
      [void]$builder.Append('\' * (2 * $slashes + 1))
      [void]$builder.Append('"')
    } else {
      [void]$builder.Append('\' * $slashes)
      [void]$builder.Append($character)
    }
    $slashes = 0
  }
  [void]$builder.Append('\' * (2 * $slashes))
  [void]$builder.Append('"')
  return $builder.ToString()
}

function Show-InstallError([string]$Message) {
  if (-not $Silent) {
    Add-Type -AssemblyName PresentationFramework
    [System.Windows.MessageBox]::Show($Message, 'Novora 安装未完成', 'OK', 'Error') | Out-Null
  }
}

try {
  $installPath = [IO.Path]::GetFullPath($InstallRoot).TrimEnd('\')
  $stagePath = [IO.Path]::GetFullPath($StagingRoot).TrimEnd('\')
  $stageParent = [IO.Path]::GetFullPath((Join-Path $installPath '.novora-staging')).TrimEnd('\')
  if (-not $stagePath.StartsWith($stageParent + '\', [StringComparison]::OrdinalIgnoreCase) -or
      [IO.Path]::GetDirectoryName($stagePath) -ne $stageParent -or
      -not (Test-Path -LiteralPath $stagePath -PathType Container)) {
    throw '安装暂存目录无效，文件已保留。请重新运行安装器。'
  }

  if ($SetupProcessId -gt 0) {
    try {
      $setup = [Diagnostics.Process]::GetProcessById($SetupProcessId)
      $setup.WaitForExit()
      $setup.Dispose()
    } catch [ArgumentException] { }
  }

  $updater = Join-Path $stagePath 'updater\NovoraUpdater.exe'
  if (-not (Test-Path -LiteralPath $updater -PathType Leaf)) { throw "暂存安装包缺少更新程序：$updater" }
  $arguments = @('--offline-full-install', '--install-root', $installPath, '--data-root', [IO.Path]::GetFullPath($DataRoot),
    '--staging-root', $stagePath, '--version', $Version, '--install-kind', $InstallKind)
  if ($Silent) { $arguments += @('--silent', 'true') }
  $argumentLine = ($arguments | ForEach-Object { Quote-WindowsArgument ([string]$_) }) -join ' '
  $identity = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
  if ($identity.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    $process = Start-Process -FilePath $updater -ArgumentList $argumentLine -WorkingDirectory $stagePath -PassThru -Wait
  } else {
    $process = Start-Process -FilePath $updater -ArgumentList $argumentLine -WorkingDirectory $stagePath -Verb RunAs -PassThru -Wait
  }
  if ($process.ExitCode -ne 0) { throw "完整安装事务失败（退出码 $($process.ExitCode)）。暂存与恢复材料已保留；请查看 ProgramData\Novora\logs 后重试。" }

  $resultPath = Join-Path $stagePath 'updater\result.json'
  if (-not (Test-Path -LiteralPath $resultPath) -or -not (Get-Content -LiteralPath $resultPath -Raw | ConvertFrom-Json).ok) {
    throw '更新程序未确认完整安装成功。暂存与恢复材料已保留。'
  }

  Remove-Item -LiteralPath $stagePath -Recurse -Force
  if (Test-Path -LiteralPath $stagePath) { throw '安装成功，但暂存目录清理失败；请手动重试清理。' }

  if ($Mode -eq 'Resume') {
    . (Join-Path $installPath 'operation-progress.ps1')
    $identity = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
    $administrator = $identity.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    $launcher = Join-Path $installPath 'NovoraLauncher.exe'
    $trayStarted = Start-NovoraUserInterface -Target $launcher -Arguments '--tray-host' -WorkingDirectory $installPath
    $centerStarted = Start-NovoraUserInterface -Target $launcher -WorkingDirectory $installPath
    if ($administrator) {
      if (-not $trayStarted -or -not $centerStarted) { Write-Warning '找不到当前交互用户的桌面 Shell，请从桌面快捷方式重新启动。' }
      exit $(if ($trayStarted -and $centerStarted) { 0 } else { 1 })
    }
    if (-not $trayStarted) { Start-Process -FilePath $launcher -ArgumentList '--tray-host' -WorkingDirectory $installPath }
    if (-not $centerStarted) { Start-Process -FilePath $launcher -WorkingDirectory $installPath }
    exit 0
  }

  $identity = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
  $launcher = Join-Path $installPath 'NovoraLauncher.exe'
  if ($identity.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    $session = (Get-Process -Id $PID).SessionId
    $shell = Get-Process -Name explorer -ErrorAction SilentlyContinue | Where-Object { $_.SessionId -eq $session } | Select-Object -First 1
    if (-not $shell) { throw '找不到当前桌面会话；安装已完成，请从桌面快捷方式启动 Novora。' }
    $shortcutPath = Join-Path ([IO.Path]::GetTempPath()) 'Novora-Windows-Setup.lnk'
    $wshell = New-Object -ComObject WScript.Shell
    $shortcut = $wshell.CreateShortcut($shortcutPath)
    $shortcut.TargetPath = $launcher
    $shortcut.Arguments = '--windows-setup'
    $shortcut.WorkingDirectory = $installPath
    $shortcut.Save()
    [Runtime.InteropServices.Marshal]::ReleaseComObject($shortcut) | Out-Null
    [Runtime.InteropServices.Marshal]::ReleaseComObject($wshell) | Out-Null
    Start-Process -FilePath "$env:SystemRoot\explorer.exe" -ArgumentList ('"' + $shortcutPath + '"')
  } else {
    Start-Process -FilePath $launcher -ArgumentList '--windows-setup' -WorkingDirectory $installPath
  }
} catch {
  Show-InstallError $_.Exception.Message
  exit 1
}
