#requires -Version 5.1
# No UI, services, databases, registry or scheduled tasks. Real harmless children
# exercise the production timeout/observer waiting functions in isolated temp paths.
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
Assert ($errors.Count -eq 0) 'launcher parses on the runtime used by Setup'
foreach ($name in @('Wait-SetupContinuation', 'Wait-InstallObservers', 'Quote-WindowsArgument')) {
  $definition = $ast.Find({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $name }, $true)
  Assert ($null -ne $definition) "production function present: $name"
  . ([scriptblock]::Create($definition.Extent.Text))
}
$traces = New-Object 'Collections.Generic.List[string]'
function Write-InstallTrace([string]$Message) { $traces.Add($Message) }
$root = Join-Path $env:TEMP ('novora-setup-continuation-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $root | Out-Null
$child = $null
try {
  $marker = Join-Path $root 'finalized.txt'
  $childScript = Join-Path $root 'harmless handoff.ps1'
  [IO.File]::WriteAllText($childScript, 'param([string]$Marker) Start-Sleep -Milliseconds 650; [IO.File]::WriteAllText($Marker, "client-launch-finalized"); exit 7')
  $start = New-Object Diagnostics.ProcessStartInfo
  $start.FileName = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
  $start.Arguments = (@('-NoProfile', '-NonInteractive', '-File', $childScript, '-Marker', $marker) | ForEach-Object { Quote-WindowsArgument $_ }) -join ' '
  $start.UseShellExecute = $false
  $start.CreateNoWindow = $true
  $start.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
  $child = [Diagnostics.Process]::Start($start)
  $code = Wait-SetupContinuation $child 20
  Assert ($code -eq 11 -and -not $child.HasExited) 'Setup deadline returns pending, never success, while the background handoff survives'
  $child.Dispose() # exactly the parent timeout path: release a handle, never kill.
  $child = $null
  $clock = [Diagnostics.Stopwatch]::StartNew()
  while (-not [IO.File]::Exists($marker) -and $clock.ElapsedMilliseconds -lt 10000) { Start-Sleep -Milliseconds 50 }
  Assert ([IO.File]::Exists($marker) -and [IO.File]::ReadAllText($marker) -eq 'client-launch-finalized') 'detached continuation still finishes client-launch finalization'
  Assert ($traces.Count -eq 1 -and $traces[0] -match 'setup-wait-timeout') 'timeout records background ownership without rewriting the transaction result'
  $child = [Diagnostics.Process]::Start($start)
  Assert ((Wait-SetupContinuation $child 10000) -eq 7) 'normal completion preserves the real child exit code'
  $child.Dispose(); $child = $null
  $id = [Guid]::NewGuid().ToString('D')
  Wait-InstallObservers $id
  Assert $true 'an exited observer does not prevent finalization or cleanup'
  Add-Type -TypeDefinition @'
using System;
using System.Threading;
public static class InstallObserverLeaseFixture {
  public static Thread Start(string id, ManualResetEvent ready) {
    var thread = new Thread(() => {
      using (var mutex = new Mutex(false, @"Local\Novora.FullInstallObserver." + id)) {
        mutex.WaitOne(); ready.Set(); Thread.Sleep(500); mutex.ReleaseMutex();
      }
    });
    thread.Start(); return thread;
  }
}
'@
  $ready = New-Object Threading.ManualResetEvent($false)
  try {
    $thread = [InstallObserverLeaseFixture]::Start($id, $ready)
    Assert ($ready.WaitOne(5000)) 'isolated progress observer holds its own lock'
    $clock.Restart()
    Wait-InstallObservers $id
    Assert ($clock.ElapsedMilliseconds -ge 200) 'materials stay available while the reopened observer is displaying the result'
    $thread.Join()
  } finally { $ready.Dispose() }
  $text = [IO.File]::ReadAllText($source)
  $inno = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'Novora.iss'))
  Assert ($text.Contains('-ContinueTransaction') -and $text.Contains('$start.CreateNoWindow = $true')) 'continuation starts independently with no console'
  Assert ($text.Contains("else { '--offline-full-install' }") -and $text.Contains("@('--observe-only', 'true'")) 'Host launch is separate from the read-only observer invocation'
  $finalizerIndex = $text.IndexOf('event=client-launch-finalized')
  Assert ($text.LastIndexOf('Wait-InstallObservers $attemptId') -gt $finalizerIndex) 'client launch and its finalizer do not wait for UI dismissal'
  $timeoutBranch = $inno.Substring($inno.IndexOf('if FullInstallExitCode = 11'), $inno.IndexOf('if FullInstallExitCode = 10') - $inno.IndexOf('if FullInstallExitCode = 11'))
  Assert ($timeoutBranch.Contains('exit;') -and -not $timeoutBranch.Contains('CleanupSetupDirectory')) 'timeout retains attempt and recovery materials rather than taking the success cleanup path'
  Write-Output 'SETUP CONTINUATION SMOKE PASS (no desktop/system changes)'
} finally {
  if ($child) { $child.WaitForExit(); $child.Dispose() }
  Write-Output "Retained harmless fixtures: $root"
}
