[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$failures = New-Object System.Collections.Generic.List[string]

function Read-ProjectFile {
  param([string]$RelativePath)
  $path = Join-Path $root $RelativePath
  if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
    $failures.Add("Missing file: $RelativePath")
    return $null
  }
  return Get-Content -LiteralPath $path -Raw
}

function Require-Match {
  param([string]$Text, [string]$Pattern, [string]$Description)
  if ($null -eq $Text -or $Text -notmatch $Pattern) {
    $failures.Add("$Description (pattern: $Pattern)")
  }
}

function Require-File {
  param([string]$RelativePath)
  $path = Join-Path $root $RelativePath
  if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
    $failures.Add("Missing built payload file: $RelativePath")
  } elseif ((Get-Item -LiteralPath $path).Length -le 0) {
    $failures.Add("Built payload file is empty: $RelativePath")
  }
}

function Assert-Set {
  param([string]$Name, [string[]]$Actual, [string[]]$Expected)
  $actualSet = @($Actual | Sort-Object -Unique)
  $expectedSet = @($Expected | Sort-Object -Unique)
  if (Compare-Object -ReferenceObject $expectedSet -DifferenceObject $actualSet) {
    $failures.Add("$Name mismatch. Expected: $($expectedSet -join ', '); actual: $($actualSet -join ', ')")
  }
}

$project = Read-ProjectFile 'Novora.ControlCenter\Novora.ControlCenter.csproj'
$xaml = Read-ProjectFile 'Novora.ControlCenter\MainWindow.xaml'
$hostSource = Read-ProjectFile 'Novora.ControlCenter\MainWindow.xaml.cs'
$updatesView = Read-ProjectFile 'Novora.ControlCenter\UpdateSessionController.cs'
$bridge = Read-ProjectFile 'controlcenter-web\src\bridge.ts'
$app = Read-ProjectFile 'controlcenter-web\src\App.tsx'
$payloadIndex = Read-ProjectFile 'Novora.ControlCenter\Web\index.html'

Require-Match $project '<UseWPF>\s*true\s*</UseWPF>' 'WPF Control Center project host'
Require-Match $project '<PackageReference\s+Include="Microsoft\.Web\.WebView2"' 'WebView2 package reference'
Require-Match $xaml 'xmlns:wv2="clr-namespace:Microsoft\.Web\.WebView2\.Wpf;assembly=Microsoft\.Web\.WebView2\.Wpf"' 'WPF WebView2 namespace'
Require-Match $xaml '<wv2:WebView2\b' 'WPF WebView2 control'
Require-Match $hostSource 'CoreWebView2Environment\.CreateAsync' 'WebView2 environment initialization'
Require-Match $hostSource 'EnsureCoreWebView2Async' 'WebView2 control initialization'
Write-Output 'WPF/WebView2 host PASS'

$expectedPages = @('overview', 'setup', 'settings', 'updates', 'logs', 'backups', 'about')
$pageTypeMatch = [regex]::Match($bridge, 'export type ControlCenterPage = (?<value>[^;]+);')
$pageTypeValues = @()
if ($pageTypeMatch.Success) {
  $pageTypeValues = @([regex]::Matches($pageTypeMatch.Groups['value'].Value, "'([^']+)'") | ForEach-Object { $_.Groups[1].Value })
} else {
  $failures.Add('React page type declaration is missing')
}
Assert-Set 'ControlCenterPage source union' $pageTypeValues $expectedPages

$navItems = @([regex]::Matches($app, "id:\s*'([^']+)'") | ForEach-Object { $_.Groups[1].Value })
Assert-Set 'React navigation items' $navItems $expectedPages
$pageComponents = @{
  overview = 'Overview'; setup = 'Setup'; settings = 'Settings'; updates = 'Updates'
  logs = 'Logs'; backups = 'Backups'; about = 'About'
}
foreach ($page in $expectedPages) {
  $component = $pageComponents[$page]
  Require-Match $app "function\s+$component\s*\(" "React page component: $page"
  Require-Match $app "\b${page}:\s*<$component\b" "React page render mapping: $page"
}
Write-Output 'React seven-page source PASS'

Require-Match $xaml 'x:Name="StartupOverlay"' 'Startup overlay declaration'
Require-Match $xaml 'x:Name="WebViewFailurePanel"[\s\S]{0,400}AutomationProperties\.Name="控制中心界面加载失败"' 'Stable accessible WebView failure diagnostic panel'
Require-Match $hostSource 'WebMessageReceived\s*\+=' 'Host WebView message receiver'
Require-Match $hostSource 'PostWebMessageAsJson' 'Host state bridge message'
$webLayout = [regex]::Match($hostSource, '(?s)private\s+void\s+ApplyWebLayout\s*\(bool\s+embedded\)\s*\{(?<body>.*?)\n\s*\}')
if (-not $webLayout.Success -or
    $webLayout.Groups['body'].Value -notmatch 'StartupOverlay\.Visibility\s*=\s*embedded\s*\|\|\s*fallback\s*\?\s*Visibility\.Collapsed\s*:\s*Visibility\.Visible' -or
    $webLayout.Groups['body'].Value -notmatch 'WebViewFailurePanel\.Visibility\s*=\s*fallback\s*\?\s*Visibility\.Visible\s*:\s*Visibility\.Collapsed' -or
    $webLayout.Groups['body'].Value -notmatch 'WebViewSurface\.Visibility\s*=\s*embedded\s*\?\s*Visibility\.Visible\s*:\s*Visibility\.Collapsed') {
  $failures.Add('Startup, successful WebView, and failure diagnostic layouts must remain mutually exclusive')
}
Require-Match $xaml 'x:Name="WebViewSurface"[^>]*Visibility="Collapsed"' 'Legacy WPF business page tree is removed from the host shell'
$startupGate = [regex]::Match($hostSource, '(?s)private\s+void\s+CompleteWebViewStartupIfReady\s*\(\)\s*\{(?<body>.*?)\n\s*\}')
if (-not $startupGate.Success -or
    $startupGate.Groups['body'].Value -notmatch '!webViewNavigationSucceeded\s*\|\|\s*!webPageReady\s*\|\|\s*webViewFailed' -or
    $startupGate.Groups['body'].Value -notmatch 'ApplyWebLayout\(true\)') {
  $failures.Add('WebView startup must wait for successful navigation and React ready before revealing the UI')
}
Require-Match $hostSource 'messageType\s*==\s*"ready"[\s\S]{0,220}webPageReady\s*=\s*true' 'React ready message activates the startup gate'
Require-Match $hostSource 'ShowWebViewFallback\s*\(' 'Explicit WebView failure fallback'
Require-Match $bridge 'window\.chrome\?\.webview' 'React WebView bridge handle'
Require-Match $bridge 'postMessage\(' 'React-to-host bridge send'
Require-Match $app 'webview\?\.addEventListener\(' 'React bridge state listener'
Require-Match $app 'webview\.postMessage\(\{\s*type:\s*[''\"]ready' 'React bridge ready signal'
Require-Match $bridge 'updateCancel' 'React update cancellation action contract'
Require-Match $app 'updateCancel' 'React update cancellation control'
Require-Match $hostSource 'case\s*"updateCancel"' 'Host update cancellation dispatch'
Require-Match $updatesView 'UpdateSessionState' 'Structured update session state DTO'
Require-Match $updatesView 'operationPhase' 'Explicit update operation phase source'
Require-Match $updatesView 'cancellation is \{ IsCancellationRequested: false \}' 'Cancellation state follows the active operation token'
Require-Match $updatesView 'progressIndeterminate' 'Unknown-length update progress has an explicit state'
Require-Match $updatesView 'PublishWebState\(\)' 'Update progress publishes immediately to the WebView bridge'
Require-Match $hostSource 'updates\.HostService' 'Windows update host service boundary'
Require-Match $hostSource 'updates\.HostService\s*=\s*new UpdateHostService\(CanInstallUpdateAsync\)' 'Update install readiness is owned by the host service'
Require-Match $updatesView 'HostService\.CanInstallAsync\(\)' 'Update page uses the host service for install readiness'
Require-Match $xaml 'x:Name="WebViewSurface"[^>]*Visibility="Collapsed"' 'WebView host surface is hidden during the first frame'
Require-Match $updatesView 'public sealed class UpdateSessionController : IDisposable' 'Update workflow is a headless controller'
Require-Match $hostSource 'updates = new UpdateSessionController\(\)' 'Main window creates the update controller'
Require-Match $hostSource 'updates\.Start\(\)' 'Main window starts the update controller'
Require-Match $hostSource 'updates\.Dispose\(\)' 'Main window disposes the update controller'
if ($xaml -match '<local:UpdatesView\b' -or (Test-Path (Join-Path $root 'Novora.ControlCenter\UpdatesView.xaml'))) {
  $failures.Add('Legacy update page XAML must be removed')
}
if ($updatesView -match 'InitializeComponent|RoutedEventArgs|SetResourceReference|Window\.GetWindow|\bUserControl\b') {
  $failures.Add('Update controller must not depend on WPF page controls or routed events')
}
if ($xaml -match '<ScrollViewer\b|x:Name="OverviewPage"|x:Name="SettingsPage"|x:Name="LogsPage"|x:Name="BackupsPage"|x:Name="AboutPage"') {
  $failures.Add('MainWindow must not contain legacy WPF business page controls')
}
Require-Match $hostSource 'ControlCenterSettingsState' 'Structured settings state model'
Require-Match $hostSource 'private Dictionary<string, bool\?> ReadWebOptions\(\)[\s\S]{0,700}settingsState\.' 'Web settings state is sourced from the host DTO'
Require-Match $hostSource 'ControlCenterLogState' 'Structured log state model'
Require-Match $hostSource 'private void ApplyWebLogOptions\(JsonElement root\)[\s\S]{0,1800}logState\.' 'Web log options are sourced into host state'
Require-Match $hostSource 'ControlCenterBackupState' 'Structured backup state model'
Require-Match $hostSource 'backups = new[\s\S]{0,700}backupState\.' 'Web backup state is sourced from the host DTO'
Require-Match $hostSource 'aboutStatus|aboutSnapshot\?\.' 'About state is sourced from the host model'
Require-Match $hostSource 'ControlCenterOperationState' 'Structured operation state model'
Require-Match $hostSource 'operation = operationState\.Busy[\s\S]{0,300}operationState\.' 'Web operation state is sourced from the host DTO'
Require-Match $hostSource 'case\s+"settingsApply":\s+ApplyWebOptions\(root\);\s+_ = ApplySettingsCommandAsync\(\)' 'Settings action uses a direct host command'
Require-Match $hostSource 'case\s+"setupNext":\s+ApplyWebOptions\(root\);\s+WizardNextCommand\(\)' 'Setup navigation uses a direct host command'
Require-Match $hostSource 'case\s+"backupCreate":\s+_ = CreateBackupCommandAsync\(\)' 'Backup creation uses a direct host command'
Require-Match $hostSource 'case\s+"backupValidate":\s+_ = SelectedBackupAsync\(' 'Backup validation uses a direct host command'
Require-Match $hostSource 'case\s+"stop":\s+_ = StopServiceCommandAsync\(\)' 'Service stop uses a direct host command'
Require-Match $hostSource 'case\s+"exportDiagnosis":\s+_ = ExportDiagnosisCommandAsync\(\)' 'Diagnosis export uses a direct host command'
Require-Match $hostSource 'case\s+"logExport":\s+_ = ExportLogCommandAsync\(\)' 'Log export uses a direct host command'
Require-Match $hostSource 'case\s+"aboutCopy":\s+CopyAboutCommand\(\)' 'About copy uses a direct host command'
Require-Match $updatesView 'public void WebCheck\(\)\s*=>\s*_ = CheckCommandAsync\(\)' 'Web update check uses a direct host command'
Require-Match $updatesView 'public void WebDownload\(\)\s*=>\s*_ = DownloadCommandAsync\(\)' 'Web update download uses a direct host command'
Require-Match $updatesView 'public void WebInstall\(\)\s*=>\s*_ = InstallCommandAsync\(\)' 'Web update install uses a direct host command'
Require-Match $updatesView 'public void WebLater\(\)\s*=>\s*LaterCommand\(\)' 'Web update later action uses a direct host command'
Require-Match $updatesView 'public void WebSetup\(\)\s*=>\s*_ = SetupCommandAsync\(\)' 'Web full setup download uses a direct host command'
Require-Match $updatesView 'public void WebImport\(\)\s*=>\s*_ = ImportCommandAsync\(\)' 'Web offline import uses a direct host command'
Require-Match $updatesView 'public void WebCancel\(\)\s*=>\s*CancelCommand\(\)' 'Web update cancellation uses a direct host command'
Require-Match $updatesView 'public void WebHistory\(\)\s*=>\s*HistoryCommand\(\)' 'Web update history uses a direct host command'
Require-Match $updatesView 'public void WebClearCache\(\)\s*=>\s*_ = ClearCacheCommandAsync\(\)' 'Web update cache cleanup uses a direct host command'
Write-Output 'Startup overlay/WebView bridge PASS'

if ($payloadIndex) {
  Require-Match $payloadIndex '<div\s+id="root"\s*>' 'Built Web root mount'
  $scriptMatch = [regex]::Match($payloadIndex, '<script[^>]+src="([^"]+\.js)"')
  $styleMatch = [regex]::Match($payloadIndex, '<link[^>]+href="([^"]+\.css)"')
  if ($scriptMatch.Success) {
    Require-File ('Novora.ControlCenter\Web\' + $scriptMatch.Groups[1].Value.Replace('/', '\'))
  } else {
    $failures.Add('Built Web index does not reference a JavaScript payload')
  }
  if ($styleMatch.Success) {
    Require-File ('Novora.ControlCenter\Web\' + $styleMatch.Groups[1].Value.Replace('/', '\'))
  } else {
    $failures.Add('Built Web index does not reference a CSS payload')
  }
}
Write-Output 'Built static Web payload PASS'

if ($failures.Count -gt 0) {
  Write-Error ("CONTROL CENTER HOST BOUNDARY: FAIL`n - " + ($failures -join "`n - "))
  exit 1
}

Write-Output 'CONTROL CENTER HOST BOUNDARY: PASS'
