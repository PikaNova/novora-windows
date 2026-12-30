#requires -Version 5.1
$ErrorActionPreference = 'Stop'
$hklm = [Microsoft.Win32.RegistryKey]::OpenBaseKey('LocalMachine', 'Registry64')
try {
  $key = $hklm.CreateSubKey('SOFTWARE\NovoraInstallerPrerequisiteRestart', 'Default', 'Volatile')
  if ($null -eq $key) { throw 'Could not record the prerequisite restart.' }
  $key.Dispose()
} finally { $hklm.Dispose() }
