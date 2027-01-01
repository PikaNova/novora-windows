#requires -Version 5.1
[CmdletBinding()]
param([switch]$Live)
$ErrorActionPreference = 'Stop'

function Require([bool]$Condition, [string]$Message) {
  if (-not $Condition) { throw $Message }
}

function Require-Failure([scriptblock]$Action, [string]$Message) {
  try { & $Action | Out-Null } catch {
    Require ($_.Exception.Message -like "*$Message*") "Expected '$Message', got '$($_.Exception.Message)'."
    return
  }
  throw "Expected failure: $Message"
}

$scriptPath = Join-Path $PSScriptRoot 'prepare-attempt-directory.ps1'
$tokens = $errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($scriptPath, [ref]$tokens, [ref]$errors)
Require ($errors.Count -eq 0) ($errors -join '; ')
# Exercise exactly the production policy without entering the privileged filesystem path.
foreach ($statement in $ast.EndBlock.Statements) {
  if ($statement.Extent.Text.StartsWith('$data =')) { break }
  . ([scriptblock]::Create($statement.Extent.Text))
}

function Acl-FromSddl([string]$Sddl) {
  $acl = New-Object Security.AccessControl.DirectorySecurity
  $acl.SetSecurityDescriptorSddlForm($Sddl, 'Owner,Access')
  return $acl
}

# The captured fixture contains allow entries with no NoPropagateInherit.
# Windows can materialize redundant inherited ACEs during ACL persistence, so
# compare the union of rights per identity and application scope, plus owner.
function Fixture-AccessSignature($Acl) {
  $grants = @{}
  foreach ($rule in (Get-DirectoryRules $Acl)) {
    Require ($rule.AccessControlType -eq 'Allow' -and
      -not ($rule.PropagationFlags -band [Security.AccessControl.PropagationFlags]::NoPropagateInherit)) 'Unexpected fixture ACL policy.'
    $scopes = @()
    if (-not ($rule.PropagationFlags -band [Security.AccessControl.PropagationFlags]::InheritOnly)) { $scopes += 'self' }
    if ($rule.InheritanceFlags -band [Security.AccessControl.InheritanceFlags]::ContainerInherit) { $scopes += 'directories' }
    if ($rule.InheritanceFlags -band [Security.AccessControl.InheritanceFlags]::ObjectInherit) { $scopes += 'files' }
    foreach ($scope in $scopes) {
      $key = $rule.IdentityReference.Value + '|' + $scope
      $grants[$key] = [int]$grants[$key] -bor [int]$rule.FileSystemRights
    }
  }
  $entries = @($Acl.GetOwner($sidType).Value)
  $entries += @($grants.Keys | Sort-Object | ForEach-Object { $_ + '|' + $grants[$_] })
  return $entries -join "`n"
}

$programDataRules = "(A;OICIID;FA;;;SY)(A;OICIID;FA;;;BA)(A;ID;FA;;;$currentUser)(A;OICIIOID;GA;;;CO)(A;OICIID;0x1200a9;;;BU)(A;CIID;0x116;;;BU)"
$legacySddl = "O:$($currentUser)D:AI$programDataRules"
$legacy = Acl-FromSddl $legacySddl
Require (Protect-LegacyDataRootAcl $legacy) 'The observed legacy ProgramData ACL should be migrated.'
Require ($legacy.GetOwner($sidType).Value -eq $admins -and $legacy.AreAccessRulesProtected) 'The old user still controls the root or may regain control through inheritance.'
Require (-not (Protect-LegacyDataRootAcl $legacy)) 'The protected legacy ACL should be accepted without rewriting.'
$remaining = @(Get-DirectoryRules $legacy)
Require (@($remaining | Where-Object { $_.IdentityReference.Value -eq $currentUser }).Count -eq 0) 'The old creator grant was retained.'
Require (@($remaining | Where-Object { $_.IdentityReference.Value -eq $users -and $_.FileSystemRights -eq $rights::Write -and
  $_.InheritanceFlags -eq 'ContainerInherit' -and $_.PropagationFlags -eq 'InheritOnly' }).Count -eq 1) 'The existing Users write grant should apply to descendants only.'
Require (@($remaining | Where-Object { $_.IdentityReference.Value -eq 'S-1-3-0' -and $_.PropagationFlags -eq 'InheritOnly' }).Count -eq 1) 'Creator-owner inheritance for existing data was lost.'

# Exact config DACL reported by the Windows 2.8.5 VM. Only the inherited
# Users Write-on-directory ACE should become descendant-only.
$configSddl = 'O:BAD:AI(A;ID;FA;;;BA)(A;OICIIOID;GA;;;CO)(A;OICIID;FA;;;SY)(A;OICIIOID;FA;;;BA)(A;OICIID;0x1200a9;;;BU)(A;CIID;DCLCRPCR;;;BU)'
$configPolicy = Acl-FromSddl $configSddl
Require (Protect-LegacyDataRootAcl $configPolicy) 'The observed config ACL should be migrated.'
Require ($configPolicy.AreAccessRulesProtected) 'Config should not inherit a new root write grant.'
Require (-not (Protect-LegacyDataRootAcl $configPolicy)) 'Config ACL migration must be idempotent.'
Require (@(Get-DirectoryRules $configPolicy | Where-Object {
  $_.AccessControlType -eq 'Allow' -and $_.IdentityReference.Value -notin $trusted -and
  -not ($_.PropagationFlags -band [Security.AccessControl.PropagationFlags]::InheritOnly) -and
  ([int]$_.FileSystemRights -band $rootMutationRights)
}).Count -eq 0) 'Config still permits non-admin directory mutation.'
Require (@(Get-DirectoryRules $configPolicy | Where-Object {
  $_.IdentityReference.Value -eq $users -and $_.FileSystemRights -eq $rights::Write -and
  $_.InheritanceFlags -eq 'ContainerInherit' -and $_.PropagationFlags -eq 'InheritOnly'
}).Count -eq 1) 'Config descendant permissions were not preserved.'

Require-Failure { Protect-LegacyDataRootAcl (Acl-FromSddl ($legacySddl -replace '\(A;ID;FA;', '(A;;FA;')) } 'unrecognized write'
Require-Failure { Protect-LegacyDataRootAcl (Acl-FromSddl ($legacySddl -replace "O:$currentUser", 'O:BU')) } 'untrusted owner'
Require-Failure { Assert-StableParent (Acl-FromSddl 'O:BAD:P(A;;FA;;;BA)(A;;0x40;;;BU)') } 'replace an ancestor'
Require-Failure { Assert-StableParent (Acl-FromSddl 'O:BAD:P(A;;FA;;;BA)(A;;GA;;;BU)') } 'replace an ancestor'
$defaultDrive = Acl-FromSddl 'O:S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464D:PAI(A;;LC;;;AU)(A;OICIIO;SDGXGWGR;;;AU)(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1200a9;;;BU)'
Assert-StableParent $defaultDrive
$drivePath = [IO.Path]::GetPathRoot($env:ProgramData)
foreach ($path in @($drivePath, $env:ProgramData)) {
  $actual = Get-Acl -LiteralPath $path
  Assert-StableParent $actual
  Write-Host ("Actual ancestor {0} passed: {1} ACEs." -f $path, @(Get-DirectoryRules $actual).Count)
}
$stagingAcl = New-ProtectedDirectorySecurity
$bundleAcl = New-ProtectedDirectorySecurity -AdminOnly
Assert-StagingAcl $stagingAcl $stagingAcl
Assert-StagingAcl $bundleAcl $bundleAcl -AdminOnly
Require-Failure { Assert-StagingAcl $stagingAcl $bundleAcl -AdminOnly } 'protected installer ACL'
Require-Failure { Assert-StagingAcl (Acl-FromSddl "O:$($currentUser)D:P(A;OICI;FA;;;BA)") $stagingAcl } 'protected installer ACL'
Write-Host 'ACL policy passed: legacy creator grant, preserved inheritance, untrusted owner/write and admin-only bundle.'

# Exercise the Win32 interop without requiring elevation: the temporary directory
# belongs to this user and is never treated as a trusted installer directory.
$native = $ast.EndBlock.Statements | Where-Object { $_.Extent.Text.StartsWith('Add-Type -TypeDefinition') }
. ([scriptblock]::Create($native.Extent.Text))
$probe = Join-Path ([IO.Path]::GetTempPath()) ('novora-acl-probe-' + [guid]::NewGuid().ToString('N'))
$probeCreated = $false
try {
  $probeAcl = Acl-FromSddl "O:$($currentUser)D:P(A;OICI;FA;;;$currentUser)"
  $probeCreated = [NovoraStagingDirectories]::Create($probe, $probeAcl.GetSecurityDescriptorBinaryForm())
  Require $probeCreated 'The ACL probe could not be created.'
  Require (-not [NovoraStagingDirectories]::Create($probe, $probeAcl.GetSecurityDescriptorBinaryForm())) 'The atomic create reused the existing ACL probe.'
  $pin = [NovoraStagingDirectories]::Open($probe, $true)
  try {
    $binary = [NovoraStagingDirectories]::ReadAcl($pin)
    $before = [Security.AccessControl.RawSecurityDescriptor]::new($binary, 0)
    Require ($before.GetSddlForm('Owner,Access') -eq $probeAcl.GetSecurityDescriptorSddlForm('Owner,Access')) 'Handle-based ACL read changed the directory ACEs.'
    $newDacl = $before.DiscretionaryAcl
    $ownerBytes = New-Object byte[] $before.Owner.BinaryLength
    $daclBytes = New-Object byte[] $newDacl.BinaryLength
    $before.Owner.GetBinaryForm($ownerBytes, 0)
    $newDacl.GetBinaryForm($daclBytes, 0)
    [NovoraStagingDirectories]::SetProtectedAcl($pin, $ownerBytes, $daclBytes)
    $after = [Security.AccessControl.RawSecurityDescriptor]::new([NovoraStagingDirectories]::ReadAcl($pin), 0)
    $beforeAces = $before.GetSddlForm('Owner,Access') -replace 'D:[^(]*', 'D:'
    $afterAces = $after.GetSddlForm('Owner,Access') -replace 'D:[^(]*', 'D:'
    Require ($beforeAces -ceq $afterAces -and
      ($after.ControlFlags -band [Security.AccessControl.ControlFlags]::DiscretionaryAclProtected)) 'Handle-based ACL write changed the directory ACEs or lost protection.'
  } finally { $pin.Dispose() }

  $junction = Join-Path $probe 'junction'
  New-Item -ItemType Junction -Path $junction -Target ([IO.Path]::GetTempPath().TrimEnd('\')) | Out-Null
  try {
    Require-Failure { [NovoraStagingDirectories]::Open($junction, $false) } 'must not traverse a reparse point'
  } finally { [IO.Directory]::Delete($junction) }
} finally {
  if ($probeCreated) { [IO.Directory]::Delete($probe) }
}
foreach ($path in @($drivePath, $env:ProgramData)) {
  $pin = [NovoraStagingDirectories]::Open($path, $false)
  try {
    $binary = [NovoraStagingDirectories]::ReadAcl($pin)
    $raw = [Security.AccessControl.RawSecurityDescriptor]::new($binary, 0)
    $actual = New-Object Security.AccessControl.DirectorySecurity
    $actual.SetSecurityDescriptorBinaryForm($binary, 'Owner,Access')
    Assert-StableParent $actual
    Require ($raw.DiscretionaryAcl.Count -eq @(Get-DirectoryRules $actual).Count) "Raw/managed ACL count differed for $path."
  } finally { $pin.Dispose() }
}
Write-Host 'Native directory probe passed: atomic create, handle ACL read/write, no-follow junction guard and live ancestor ACLs.'

if (-not $Live) {
  Write-Host 'Elevated filesystem fixture not run; use -Live from an elevated Windows PowerShell 5.1 in an isolated environment.'
  return
}
Require (([Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())).IsInRole(
  [Security.Principal.WindowsBuiltInRole]::Administrator)) 'The live ACL fixture requires an elevated administrator.'
$fixture = Join-Path "$env:SystemDrive\" ('novora-acl-fixture-' + [guid]::NewGuid().ToString('N'))
$data = Join-Path $fixture 'Novora'
$updates = Join-Path $data 'Updates'
$attempt = Join-Path $updates 'attempt-1.0.0-1-1'
$bundle = "$attempt-bundle"
$fixtureCreated = $false
try {
  $parentAcl = Acl-FromSddl 'O:BAD:P(A;OICIIO;GA;;;CO)(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1200a9;;;BU)(A;CI;0x116;;;BU)'
  $fixtureCreated = [NovoraStagingDirectories]::Create($fixture, $parentAcl.GetSecurityDescriptorBinaryForm())
  Require $fixtureCreated 'Fixture already exists.'
  # Fixture-only raw assignment preserves the captured INHERITED_ACE flags.
  # SetSecurityInfo normalizes those into explicit grants on protected DACLs,
  # so it cannot initialize this legacy input. Production still uses its normal
  # pinned, propagating SetSecurityInfo path for the actual migration.
  Add-Type -TypeDefinition @"
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
public static class NovoraLegacyAclFixture {
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetKernelObjectSecurity(SafeFileHandle handle, uint info, byte[] descriptor);
    public static void Set(SafeFileHandle handle, byte[] descriptor) {
        if (!SetKernelObjectSecurity(handle, 0x80000005, descriptor)) throw new Win32Exception();
    }
}
"@
  function Set-FixtureSnapshot([string]$Path, [string]$Sddl) {
    $pin = [NovoraStagingDirectories]::Open($Path, $true)
    try { [NovoraLegacyAclFixture]::Set($pin, (Acl-FromSddl $Sddl).GetSecurityDescriptorBinaryForm()) }
    finally { $pin.Dispose() }
  }
  Require ([NovoraStagingDirectories]::Create($data, $stagingAcl.GetSecurityDescriptorBinaryForm())) 'Legacy data fixture already exists.'
  Set-FixtureSnapshot $data $legacySddl
  $rootBefore = Get-Acl -LiteralPath $data
  Write-Host ('Live legacy root path: ' + $data + ' ACL: ' + $rootBefore.Sddl)
  Require ($rootBefore.GetOwner($sidType).Value -eq $currentUser -and
    @((Get-DirectoryRules $rootBefore) | Where-Object { $_.IsInherited -and $_.IdentityReference.Value -eq $users -and
      $_.FileSystemRights -eq $rights::Write -and $_.InheritanceFlags -eq 'ContainerInherit' }).Count -eq 1) ('The fixture did not create the observed legacy root: ' + $rootBefore.Sddl)

  $config = Join-Path $data 'config'
  Require ([NovoraStagingDirectories]::Create($config, $stagingAcl.GetSecurityDescriptorBinaryForm())) 'Legacy config fixture already exists.'
  Set-FixtureSnapshot $config $configSddl
  $childBefore = Get-Acl -LiteralPath $config
  Write-Host ('Live legacy config ACL: ' + $childBefore.Sddl)
  Set-Content -LiteralPath (Join-Path $config 'keep.txt') -Value 'keep'
  $fileBefore = Get-Acl -LiteralPath (Join-Path $config 'keep.txt')
  $business = New-Item -ItemType Directory -Path (Join-Path $data 'business')
  $businessBefore = Get-Acl -LiteralPath $business.FullName
  # Use an independent PS 5.1 process to cover the same entry point as Setup.
  $ps = Join-Path $PSHOME 'powershell.exe'
  & $ps -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $scriptPath -DataRoot $data -AttemptRoot $attempt -BundleExtractRoot $bundle
  Require ($LASTEXITCODE -eq 0) 'The live legacy staging attempt failed.'
  Assert-StagingAcl (Get-Acl -LiteralPath $updates) $stagingAcl
  Assert-StagingAcl (Get-Acl -LiteralPath $attempt) $stagingAcl
  Assert-StagingAcl (Get-Acl -LiteralPath $bundle) $bundleAcl -AdminOnly
  Require (-not (Protect-LegacyDataRootAcl (Get-Acl -LiteralPath $data))) 'Live data root is still mutable by the legacy owner.'
  Require ((Get-Content -LiteralPath (Join-Path $config 'keep.txt')) -eq 'keep') 'Existing data changed.'
  $childAfter = Get-Acl -LiteralPath $config
  Require (-not (Protect-LegacyDataRootAcl $childAfter) -and $childAfter.AreAccessRulesProtected) 'Config still has legacy directory mutation rights.'
  $fileAfter = Get-Acl -LiteralPath (Join-Path $config 'keep.txt')
  Write-Host ('Config file ACL before: ' + $fileBefore.Sddl + ' after: ' + $fileAfter.Sddl)
  Require ((Fixture-AccessSignature $fileAfter) -ceq (Fixture-AccessSignature $fileBefore)) 'Existing config file permissions changed.'
  $businessAfter = Get-Acl -LiteralPath $business.FullName
  Write-Host ('Business directory ACL before: ' + $businessBefore.Sddl + ' after: ' + $businessAfter.Sddl)
  Require ((Fixture-AccessSignature $businessAfter) -ceq (Fixture-AccessSignature $businessBefore)) 'Unrelated business directory permissions changed.'
  foreach ($rule in (Get-DirectoryRules $childBefore)) {
    if ($rule.IdentityReference.Value -eq $currentUser -and $rule.FileSystemRights -eq $rights::FullControl -and
        $rule.InheritanceFlags -eq 'None') { continue } # The old creator's self-only grant is retired.
    $propagation = if ($rule.IdentityReference.Value -eq $users -and $rule.FileSystemRights -eq $rights::Write) {
      [Security.AccessControl.PropagationFlags]::InheritOnly
    } else { $rule.PropagationFlags }
    $match = @(Get-DirectoryRules $childAfter | Where-Object {
      $_.IdentityReference -eq $rule.IdentityReference -and $_.FileSystemRights -eq $rule.FileSystemRights -and
      $_.InheritanceFlags -eq $rule.InheritanceFlags -and $_.PropagationFlags -eq $propagation -and
      $_.AccessControlType -eq $rule.AccessControlType })
    Require ($match.Count -ge 1) 'A preserved config ACL rule was lost.'
  }
  # Exercise the actual C# recovery consumer against the migrated directory,
  # not only an equivalent PowerShell rights mask. No task is registered.
  $consumer = New-Item -ItemType Directory -Path (Join-Path $fixture 'AclConsumer')
  $coreProject = [Security.SecurityElement]::Escape((Join-Path $PSScriptRoot 'Novora.MaintenanceCore\Novora.MaintenanceCore.csproj'))
  @"
<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0-windows</TargetFramework><ImplicitUsings>enable</ImplicitUsings></PropertyGroup><ItemGroup><ProjectReference Include="$coreProject" /></ItemGroup></Project>
"@ | Set-Content -LiteralPath (Join-Path $consumer.FullName 'AclConsumer.csproj') -Encoding utf8
  @"
using Novora.MaintenanceCore;
MaintenancePathSecurity.ValidateDirectoryTree(args[0]);
var journal = Path.Combine(args[0], "maintenance-transaction.json");
File.WriteAllText(journal, "{}");
MaintenancePathSecurity.ValidateFile(journal);
Console.WriteLine("PASS: real recovery ACL consumer accepts migrated config and journal");
"@ | Set-Content -LiteralPath (Join-Path $consumer.FullName 'Program.cs') -Encoding utf8
  & dotnet run --project (Join-Path $consumer.FullName 'AclConsumer.csproj') -c Release -- $config
  Require ($LASTEXITCODE -eq 0) 'The actual recovery consumer rejected migrated config.'
  & $ps -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $scriptPath -DataRoot $data -AttemptRoot $attempt *> $null
  Require ($LASTEXITCODE -ne 0) 'The installer reused an existing attempt.'
  # Use an untouched attempt name and a pre-created bundle directory to isolate
  # the bundle rejection from the separate existing-attempt rejection.
  $nextAttempt = Join-Path $updates 'attempt-1.0.0-1-2'
  $nextBundle = "$nextAttempt-bundle"
  Require ([NovoraStagingDirectories]::Create($nextBundle, $bundleAcl.GetSecurityDescriptorBinaryForm())) 'Bundle rejection fixture already exists.'
  & $ps -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $scriptPath -DataRoot $data -AttemptRoot $nextAttempt -BundleExtractRoot $nextBundle *> $null
  Require ($LASTEXITCODE -ne 0 -and -not (Test-Path -LiteralPath $nextAttempt)) 'The installer reused an existing bundle directory.'

  $otherData = Join-Path $fixture 'OtherData'
  $unsafeUpdates = Join-Path $otherData 'Updates'
  Require ([NovoraStagingDirectories]::Create($otherData, $stagingAcl.GetSecurityDescriptorBinaryForm())) 'Unsafe Updates fixture already exists.'
  Require ([NovoraStagingDirectories]::Create($unsafeUpdates, $probeAcl.GetSecurityDescriptorBinaryForm())) 'Unsafe Updates fixture was not created.'
  $unsafeBefore = (Get-Acl -LiteralPath $unsafeUpdates).GetSecurityDescriptorSddlForm('Owner,Access')
  & $ps -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $scriptPath -DataRoot $otherData -AttemptRoot (Join-Path $unsafeUpdates 'attempt-1.0.0-1-3') *> $null
  Require ($LASTEXITCODE -ne 0 -and (Get-Acl -LiteralPath $unsafeUpdates).GetSecurityDescriptorSddlForm('Owner,Access') -eq $unsafeBefore) 'The installer adopted or changed untrusted Updates.'
} catch {
  Write-Host ('Live ACL fixture failed: ' + ($_ | Out-String))
  throw
} finally {
  if ($fixtureCreated) {
    $resolved = (Resolve-Path -LiteralPath $fixture).ProviderPath
    Require ($resolved -eq $fixture -and (Split-Path -Parent $resolved) -eq "$env:SystemDrive\" -and
      (Split-Path -Leaf $resolved) -match '^novora-acl-fixture-[a-f0-9]{32}$') 'Refusing to remove a path outside the ACL fixture.'
    Remove-Item -LiteralPath $resolved -Recurse -Force
  }
}
Write-Host 'Elevated legacy ACL fixture passed.'
