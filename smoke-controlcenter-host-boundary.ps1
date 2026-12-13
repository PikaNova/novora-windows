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
$updatesView = Read-ProjectFile 'Novora.ControlCenter\UpdatesView.xaml.cs'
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
Require-Match $xaml 'x:Name="WebViewFailurePanel"[\s\S]{0,400}AutomationProperties\.Name="&#x63A7;&#x5236;&#x4E2D;&#x5FC3;&#x754C;&#x9762;&#x52A0;&#x8F7D;&#x5931;&#x8D25;"' 'Stable accessible WebView failure diagnostic panel'
Require-Match $hostSource 'WebMessageReceived\s*\+=' 'Host WebView message receiver'
Require-Match $hostSource 'PostWebMessageAsJson' 'Host state bridge message'
$webLayout = [regex]::Match($hostSource, '(?s)private\s+void\s+ApplyWebLayout\s*\(bool\s+embedded\)\s*\{(?<body>.*?)\n\s*\}')
if (-not $webLayout.Success -or
    $webLayout.Groups['body'].Value -notmatch 'StartupOverlay\.Visibility\s*=\s*embedded\s*\|\|\s*fallback\s*\?\s*Visibility\.Collapsed\s*:\s*Visibility\.Visible' -or
    $webLayout.Groups['body'].Value -notmatch 'WebViewFailurePanel\.Visibility\s*=\s*fallback\s*\?\s*Visibility\.Visible\s*:\s*Visibility\.Collapsed' -or
    $webLayout.Groups['body'].Value -notmatch 'LegacyContent\.Visibility\s*=\s*embedded\s*\?\s*Visibility\.Visible\s*:\s*Visibility\.Collapsed') {
  $failures.Add('Startup, successful WebView, and failure diagnostic layouts must remain mutually exclusive')
}
$diagnosticPages = [regex]::Match($hostSource, '(?s)private\s+void\s+ShowDiagnosticPage\s*\(\)\s*\{(?<body>.*?)\n\s*\}')
if (-not $diagnosticPages.Success -or
    $diagnosticPages.Groups['body'].Value -notmatch 'OverviewPage\.Visibility\s*=\s*Visibility\.Collapsed' -or
    $diagnosticPages.Groups['body'].Value -notmatch 'SettingsPage\.Visibility\s*=\s*Visibility\.Collapsed' -or
    $diagnosticPages.Groups['body'].Value -notmatch 'UpdatesPage\.Visibility\s*=\s*Visibility\.Collapsed' -or
    $diagnosticPages.Groups['body'].Value -notmatch 'LogsPage\.Visibility\s*=\s*Visibility\.Collapsed' -or
    $diagnosticPages.Groups['body'].Value -notmatch 'BackupsPage\.Visibility\s*=\s*Visibility\.Collapsed' -or
    $diagnosticPages.Groups['body'].Value -notmatch 'AboutPage\.Visibility\s*=\s*Visibility\.Collapsed') {
  $failures.Add('Legacy WPF business pages must stay hidden after WebView success or failure')
}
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
Require-Match $hostSource 'UpdatesPanel\.HostService' 'Windows update host service boundary'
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
