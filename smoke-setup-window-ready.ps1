#requires -Version 7.0
# Exercise the real readiness producer/consumer without opening or hiding windows.
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
function Assert([bool]$Condition, [string]$Message) {
  if (-not $Condition) { throw $Message }
  Write-Output "PASS: $Message"
}
$source = Join-Path $PSScriptRoot 'launch-setup.ps1'
$errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($source, [ref]$null, [ref]$errors)
Assert ($errors.Count -eq 0) 'launch script parses'
$definition = $ast.Find({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Wait-InstallWindowReady' }, $true)
. ([scriptblock]::Create($definition.Extent.Text))
$traces = [Collections.Generic.List[string]]::new()
function Write-InstallTrace([string]$Message) { $traces.Add($Message) }
$windowSource = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'Novora.Updater\FullInstallWindow.xaml.cs'))
$method = [regex]::Match($windowSource, '(?s)    private static void NotifySetupWindowReady\(\).*?(?=    public static int Run)').Value
Assert (-not [string]::IsNullOrWhiteSpace($method)) 'readiness producer exists'
Add-Type -TypeDefinition ("using System; using System.Threading; using System.Diagnostics; public static class SetupReadyFixture { public static void Signal() { NotifySetupWindowReady(); } " + $method + " }")
$oldEvent = $env:NOVORA_SETUP_WINDOW_READY_EVENT
$ready = $null
$self = [Diagnostics.Process]::GetCurrentProcess()
$exited = $null
try {
  $env:NOVORA_SETUP_WINDOW_READY_EVENT = $null
  [SetupReadyFixture]::Signal()
  $name = 'Local\Novora.SetupWindowReady.' + [Guid]::NewGuid().ToString('D')
  $ready = [Threading.EventWaitHandle]::new($false, [Threading.EventResetMode]::ManualReset, $name)
  Assert (-not (Wait-InstallWindowReady $self $ready 100)) 'no rendered acknowledgement keeps Inno visible'
  $env:NOVORA_SETUP_WINDOW_READY_EVENT = $name
  [SetupReadyFixture]::Signal()
  Assert (Wait-InstallWindowReady $self $ready 1000) 'rendered acknowledgement allows handoff'
  [void]$ready.Reset()
  $exited = Start-Process -FilePath "$env:SystemRoot\System32\cmd.exe" -ArgumentList '/c exit 0' -WindowStyle Hidden -PassThru
  $exited.WaitForExit()
  Assert (-not (Wait-InstallWindowReady $exited $ready 1000)) 'failed or early-exited child never hides Inno'
  Assert (($traces -match 'window-ready').Count -eq 1 -and ($traces -match 'window-not-ready').Count -eq 2) 'readiness, timeout and early exit are logged'
  # Compile the three production ProcessStartInfo initializers, then exercise a
  # harmless child that checks its own console handle and preserves a failure code.
  $program = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'Novora.Updater\Program.cs'))
  $initializers = @([regex]::Matches($program, 'new ProcessStartInfo\(powershell\)\s*\{[^}]*\}') | ForEach-Object Value)
  Assert ($initializers.Count -eq 3) 'install, repair and rollback launch policies are covered'
  $factory = 'using System.Diagnostics; public static class SetupPowerShellFixture { public static ProcessStartInfo[] Create(string powershell, string attemptRoot) { var invocation = new { AttemptRoot = attemptRoot }; return new [] { ' + ($initializers -join ', ') + ' }; } }'
  Add-Type -TypeDefinition $factory
  $starts = [SetupPowerShellFixture]::Create("$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe", $env:TEMP)
  foreach ($start in $starts) {
    Assert ($start.CreateNoWindow -and -not $start.UseShellExecute -and $start.WindowStyle -eq 'Hidden') 'background PowerShell starts without a console'
  }
  $command = @'
Add-Type -TypeDefinition 'using System; using System.Runtime.InteropServices; public static class ConsoleProbe { [DllImport("kernel32.dll")] public static extern IntPtr GetConsoleWindow(); }'
if ([ConsoleProbe]::GetConsoleWindow() -ne [IntPtr]::Zero) { exit 1 }
[Console]::Out.WriteLine('hidden-child-output')
[Console]::Error.WriteLine('hidden-child-error')
exit 7
'@
  $start = $starts[0]
  $start.RedirectStandardOutput = $true
  $start.RedirectStandardError = $true
  $start.Arguments = '-NoProfile -NonInteractive -EncodedCommand ' + [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($command))
  $child = [Diagnostics.Process]::Start($start)
  try {
    $output = $child.StandardOutput.ReadToEnd()
    $errorOutput = $child.StandardError.ReadToEnd()
    $child.WaitForExit()
    Assert ($child.ExitCode -eq 7 -and $output.Contains('hidden-child-output') -and $errorOutput.Contains('hidden-child-error')) 'hidden child has no console and retains stdout, stderr and exit code'
  } finally { $child.Dispose() }
  Write-Output 'SETUP WINDOW READY SMOKE PASS (no desktop interaction)'
} finally {
  $env:NOVORA_SETUP_WINDOW_READY_EVENT = $oldEvent
  if ($ready) { $ready.Dispose() }
  if ($exited) { $exited.Dispose() }
  $self.Dispose()
}
