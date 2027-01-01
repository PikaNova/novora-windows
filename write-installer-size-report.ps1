#requires -Version 7.0
[CmdletBinding()]
param(
  [Parameter(Mandatory=$true)][string]$StageRoot,
  [Parameter(Mandatory=$true)][string]$OutputRoot,
  [string]$InstallerPath
)
$ErrorActionPreference = 'Stop'
$stage = (Resolve-Path -LiteralPath $StageRoot).Path.TrimEnd('\', '/')
$output = [IO.Path]::GetFullPath($OutputRoot).TrimEnd('\', '/')
if ($output.Equals($stage, [StringComparison]::OrdinalIgnoreCase) -or
    $output.StartsWith($stage + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
  throw 'Installer size reports must be written outside StageRoot to preserve manifests and buildId.'
}

# Every staged file belongs to exactly one category. Desktop includes its host/UI
# and self-contained .NET dependencies; WebView2 measures the offline runtime installer.
$definitions = [ordered]@{
  application = 'Application: dist/, server-build/, node_modules/, package files, service host, runtime/node.exe'
  postgresql = 'PostgreSQL: runtime/postgres/'
  webview2 = 'WebView2: webview2-runtime-installer.exe'
  desktop = 'Desktop dependencies: desktop/ (host, UI, tray, .NET), vc_redist.x64.exe'
  maintenance = 'Maintenance tools: updater/, stable root launchers, root PowerShell helpers, database-migrations/'
  other = 'Other: manifests, signatures, build info, icons and remaining files'
}
$files = @(foreach ($file in Get-ChildItem -LiteralPath $stage -File -Recurse -Force) {
  $relative = [IO.Path]::GetRelativePath($stage, $file.FullName).Replace('\', '/')
  $category = switch -Regex ($relative) {
    '^runtime/postgres/' { 'postgresql'; break }
    '^webview2-runtime-installer\.exe$' { 'webview2'; break }
    '^(desktop/|vc_redist\.x64\.exe$)' { 'desktop'; break }
    '^((dist|server-build|node_modules)/|package(-lock)?\.json$|NovoraServiceHost\.exe$|runtime/node\.exe$)' { 'application'; break }
    '^(updater/|database-migrations/|Novora(Recovery|Uninstall|Launcher)\.exe$|[^/]+\.ps1$)' { 'maintenance'; break }
    default { 'other' }
  }
  [pscustomobject]@{ path = $relative; bytes = [long]$file.Length; category = $category }
})
$files = @($files | Sort-Object -Property @{ Expression = 'bytes'; Descending = $true }, path)
[long]$stageBytes = 0
foreach ($file in $files) { $stageBytes += $file.bytes }
$categories = @(foreach ($key in $definitions.Keys) {
  $members = @($files | Where-Object category -eq $key)
  [long]$bytes = 0
  foreach ($file in $members) { $bytes += $file.bytes }
  [ordered]@{
    name = $key
    description = $definitions[$key]
    fileCount = $members.Count
    bytes = $bytes
    largestFiles = @($members | Select-Object -First 5 -Property path, bytes)
  }
})
$installer = $null
$exeBytes = $null
if (-not [string]::IsNullOrWhiteSpace($InstallerPath)) {
  $exe = Get-Item -LiteralPath $InstallerPath
  if ($exe.PSIsContainer -or $exe.Extension -ne '.exe') { throw 'InstallerPath must be an installer EXE file.' }
  $exeBytes = [long]$exe.Length
  $installer = [ordered]@{ name = $exe.Name; bytes = $exeBytes }
}
$report = [ordered]@{
  format = 1
  generatedAtUtc = [DateTime]::UtcNow.ToString('o')
  stageBytes = $stageBytes
  stageFileCount = $files.Count
  exeBytes = $exeBytes
  installer = $installer
  categories = $categories
  largestFiles = @($files | Select-Object -First 10 -Property path, bytes)
}

function Format-Size([long]$Bytes) { '{0:N2} MiB ({1} bytes)' -f ($Bytes / 1MB), $Bytes }
$lines = [Collections.Generic.List[string]]::new()
$lines.Add('# Installer size report')
$lines.Add('')
$lines.Add("Generated UTC: $($report.generatedAtUtc)")
$lines.Add('')
$lines.Add("Stage: $(Format-Size $stageBytes); $($files.Count) files.")
$lines.Add($(if ($installer) { "Installer: $($installer.name) - $(Format-Size $exeBytes)." } else { 'Installer: not built (exeBytes is null).' }))
$lines.Add('')
$lines.Add('Categories measure uncompressed staged bytes, not contributions to the compressed EXE. Download caches and stale archives outside stage are excluded.')
$lines.Add('')
$lines.Add('| Category | Files | Bytes | MiB |')
$lines.Add('| --- | ---: | ---: | ---: |')
foreach ($category in $categories) {
  $lines.Add(('| {0} | {1} | {2} | {3:N2} |' -f $category.name, $category.fileCount, $category.bytes, ($category.bytes / 1MB)))
}
foreach ($category in $categories) {
  $lines.Add('')
  $lines.Add("## $($category.name)")
  $lines.Add('')
  $lines.Add($category.description)
  $lines.Add('')
  if ($category.fileCount -eq 0) { $lines.Add('No staged files.'); continue }
  $lines.Add('Largest files (up to 5):')
  foreach ($file in $category.largestFiles) {
    $lines.Add(('- `{0}` - {1}' -f $file.path, (Format-Size $file.bytes)))
  }
}
$lines.Add('')
$lines.Add('## Largest staged files (up to 10)')
$lines.Add('')
foreach ($file in $report.largestFiles) {
  $lines.Add(('- `{0}` - {1}' -f $file.path, (Format-Size $file.bytes)))
}
New-Item -ItemType Directory -Force -Path $output | Out-Null
$jsonPath = Join-Path $output 'installer-size-report.json'
$markdownPath = Join-Path $output 'installer-size-report.md'
[IO.File]::WriteAllText($jsonPath, ($report | ConvertTo-Json -Depth 6), [Text.UTF8Encoding]::new($false))
[IO.File]::WriteAllText($markdownPath, ($lines -join "`n") + "`n", [Text.UTF8Encoding]::new($false))
Write-Host "Installer size reports written to $jsonPath and $markdownPath"
