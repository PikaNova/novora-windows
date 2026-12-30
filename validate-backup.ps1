[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$BackupFile, [string]$InstallRoot = "$env:ProgramFiles\Novora", [string]$DataRoot = "$env:ProgramData\Novora", [switch]$ProtectionEvidence)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot "operation-progress.ps1")
. (Join-Path $PSScriptRoot 'install-database-common.ps1')
Write-NovoraProgress -Stage validation -Item "检查备份归档结构"
$target = (Get-NovoraProtectionDump $BackupFile $DataRoot).FullName
if ($ProtectionEvidence) {
  Read-NovoraProtectionEvidence $target $DataRoot | ConvertTo-Json -Depth 5 -Compress
  return
}
$pgRestore = Join-Path (Get-NovoraPostgresRoot $InstallRoot) 'bin\pg_restore.exe'
if (-not (Test-Path -LiteralPath $pgRestore)) { throw '找不到内置 pg_restore.exe。' }
& $pgRestore --list $target *> $null
if ($LASTEXITCODE -ne 0) { throw "备份无法读取，pg_restore 退出码 $LASTEXITCODE。" }
Write-Output "备份结构正常：$([IO.Path]::GetFileName($target))"
