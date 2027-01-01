#requires -Version 5.1
[CmdletBinding(DefaultParameterSetName='Prepare')]
param(
  [Parameter(Mandatory=$true)][string]$DataRoot,
  [Parameter(Mandatory=$true,ParameterSetName='Prepare')][string]$AttemptRoot,
  [Parameter(ParameterSetName='Prepare')][string]$BundleExtractRoot,
  [Parameter(ParameterSetName='CheckPending')][string]$InstallRoot,
  [Parameter(ParameterSetName='CheckPending')][string]$TargetVersion,
  [Parameter(Mandatory=$true,ParameterSetName='CheckPending')][switch]$CheckPendingInitialization
)
$ErrorActionPreference = 'Stop'

if ($PSCmdlet.ParameterSetName -eq 'CheckPending') {
  # Advisory only; this branch never creates staging, resumes, or commits anything.
  $config = Join-Path $DataRoot 'config'
  $state = Join-Path $config 'windows-install-state.json'
  $hasRecovery = [IO.File]::Exists((Join-Path $config 'windows-install-recovery.json'))
  if ([IO.File]::Exists($state)) {
    try { $pending = [IO.File]::ReadAllText($state) | ConvertFrom-Json }
    catch { if ($hasRecovery) { exit 1 } }
  }
  # ProgramData is shared even when the operator selects a different program path.
  if ($hasRecovery -and $pending.phase -in @('awaiting-initialization', 'initialization-health-starting', 'initialization-verified') -and
      $pending.pendingInstallRoot -and
      $pending.pendingDataRoot -ieq [IO.Path]::GetFullPath($DataRoot).TrimEnd('\')) { exit 10 }
  # A prior fresh transaction can have program files or none at all. Let the
  # verified Updater, not the presence of a Launcher, decide whether it can resume.
  $maintenance = Join-Path $config 'maintenance-transaction.json'
  if ($InstallRoot -and $TargetVersion -and [IO.File]::Exists($maintenance)) {
    try { $journal = [IO.File]::ReadAllText($maintenance) | ConvertFrom-Json }
    catch { exit 1 }
    $retryable = $journal.Status -in @('Running','RecoveryRequired','RollingBack','RolledBack') -or
      ($journal.Status -eq 'Succeeded' -and 'rollback-interrupted-full-install' -in $journal.CompletedStages)
    if ($journal.PlanId -eq 'full-install-fresh' -and $retryable -and
        $journal.Checkpoint.InstallRoot -ieq [IO.Path]::GetFullPath($InstallRoot).TrimEnd('\') -and
        $journal.Checkpoint.DataRoot -ieq [IO.Path]::GetFullPath($DataRoot).TrimEnd('\')) {
      if ($journal.TargetVersion -cne $TargetVersion) { exit 1 }
      exit 11
    }
  }
  exit 0
}

$admins = 'S-1-5-32-544'
$trusted = @('S-1-5-18', $admins)
$users = 'S-1-5-32-545'
$sidType = [Security.Principal.SecurityIdentifier]
$rights = [Security.AccessControl.FileSystemRights]
# Include generic ACE masks; inherited defaults normally arrive expanded into file rights.
$structuralRights = [int][Security.AccessControl.FileSystemRights]'Delete,DeleteSubdirectoriesAndFiles,ChangePermissions,TakeOwnership' -bor 0x10000000
$rootMutationRights = $structuralRights -bor [int]$rights::Write -bor 0x40000000
$currentUser = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value

function New-ProtectedDirectorySecurity([switch]$AdminOnly) {
  $security = New-Object Security.AccessControl.DirectorySecurity
  $security.SetAccessRuleProtection($true, $false)
  $security.SetOwner($sidType::new($admins))
  $identities = $trusted
  if (-not $AdminOnly) { $identities += 'S-1-5-11' }
  foreach ($sid in $identities) {
    $access = if ($sid -in $trusted) { 'FullControl' } else { 'ReadAndExecute' }
    $security.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
      $sidType::new($sid), $access, 'ContainerInherit,ObjectInherit', 'None', 'Allow'))
  }
  return $security
}

function Get-DirectoryRules($Acl) {
  $raw = [Security.AccessControl.RawSecurityDescriptor]::new($Acl.GetSecurityDescriptorBinaryForm(), 0)
  if ($null -eq $raw.DiscretionaryAcl) { throw 'Install staging requires a directory DACL.' }
  $rules = $Acl.GetAccessRules($true, $true, $sidType)
  if ($rules.Count -ne $raw.DiscretionaryAcl.Count) { throw 'Install staging has an unsupported directory DACL.' }
  return $rules
}

function Assert-StableParent($Acl) {
  $parentTrusted = $trusted + @('S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464') # TrustedInstaller
  if ($Acl.GetOwner($sidType).Value -notin $parentTrusted) {
    throw 'An ancestor of install staging is not owned by SYSTEM, Administrators, or TrustedInstaller.'
  }
  foreach ($rule in (Get-DirectoryRules $Acl)) {
    if ($rule.AccessControlType -eq 'Allow' -and $rule.IdentityReference.Value -notin $parentTrusted -and
        -not ($rule.PropagationFlags -band [Security.AccessControl.PropagationFlags]::InheritOnly) -and
        ([int]$rule.FileSystemRights -band $structuralRights)) {
      throw 'An untrusted identity can replace an ancestor of install staging or its children.'
    }
  }
}

function Protect-LegacyDataRootAcl([Security.AccessControl.DirectorySecurity]$Acl) {
  $owner = $Acl.GetOwner($sidType).Value
  $legacyOwner = $owner -eq $currentUser -and $owner -notin $trusted
  if (-not $legacyOwner -and $owner -notin $trusted) {
    throw 'Install data root has an untrusted owner.'
  }
  $creatorCount = 0
  $hasUsersWrite = $false
  foreach ($rule in (Get-DirectoryRules $Acl)) {
    if ($rule.AccessControlType -ne 'Allow' -or $rule.IdentityReference.Value -in $trusted -or
        ($rule.PropagationFlags -band [Security.AccessControl.PropagationFlags]::InheritOnly) -or
        -not ([int]$rule.FileSystemRights -band $rootMutationRights)) { continue }

    if ($legacyOwner -and $rule.IdentityReference.Value -eq $owner -and $rule.IsInherited -and
        $rule.FileSystemRights -eq $rights::FullControl -and $rule.InheritanceFlags -eq 'None' -and
        $rule.PropagationFlags -eq 'None') {
      $creatorCount++
    } elseif ($rule.IdentityReference.Value -eq $users -and $rule.IsInherited -and
              $rule.FileSystemRights -eq $rights::Write -and $rule.InheritanceFlags -eq 'ContainerInherit' -and
              $rule.PropagationFlags -eq 'None' -and -not $hasUsersWrite) {
      $hasUsersWrite = $true
    } else {
      throw 'Install data root has an unrecognized write or replacement permission.'
    }
  }
  if ($legacyOwner -and $creatorCount -ne 1) {
    throw 'Install data root does not match the legacy ProgramData creator ACL.'
  }
  if (-not $legacyOwner -and -not $hasUsersWrite) { return $false }

  # Freeze ProgramData inheritance on this object. Keep each descendant grant,
  # but remove the creator's self-only grant and make Users Write descendants-only.
  $raw = [Security.AccessControl.RawSecurityDescriptor]::new($Acl.GetSecurityDescriptorBinaryForm(), 0)
  $dacl = $raw.DiscretionaryAcl
  for ($i = $dacl.Count - 1; $i -ge 0; $i--) {
    $ace = $dacl[$i]
    if ($ace.AceType -eq 'AccessAllowed') {
      if ($legacyOwner -and $ace.SecurityIdentifier.Value -eq $owner -and
          $ace.AceFlags -eq 'Inherited' -and $ace.AccessMask -eq [int]$rights::FullControl) {
        $dacl.RemoveAce($i)
        continue
      }
      if ($hasUsersWrite -and $ace.SecurityIdentifier.Value -eq $users -and
          $ace.AceFlags -eq 'ContainerInherit,Inherited' -and $ace.AccessMask -eq [int]$rights::Write) {
        $ace.AceFlags = [Security.AccessControl.AceFlags]([int]$ace.AceFlags -bor [int][Security.AccessControl.AceFlags]::InheritOnly)
      }
    }
    $ace.AceFlags = [Security.AccessControl.AceFlags]([int]$ace.AceFlags -band (0xff -bxor [int][Security.AccessControl.AceFlags]::Inherited))
  }
  $raw.SetFlags([Security.AccessControl.ControlFlags]([int]$raw.ControlFlags -bor [int][Security.AccessControl.ControlFlags]::DiscretionaryAclProtected))
  if ($legacyOwner) { $raw.Owner = $sidType::new($admins) }
  $binary = New-Object byte[] $raw.BinaryLength
  $raw.GetBinaryForm($binary, 0)
  $Acl.SetSecurityDescriptorBinaryForm($binary, 'Owner,Access')
  return $true
}

function Assert-StagingAcl($Acl, $Expected, [switch]$AdminOnly) {
  $owners = if ($AdminOnly) { @($admins) } else { $trusted }
  # Ignore SDDL auto-inheritance bookkeeping, but require the complete protected ACE list.
  if ($Acl.GetOwner($sidType).Value -notin $owners -or -not $Acl.AreAccessRulesProtected -or
      ($Acl.GetSecurityDescriptorSddlForm('Access') -replace '^D:[^(]*', '') -cne
      ($Expected.GetSecurityDescriptorSddlForm('Access') -replace '^D:[^(]*', '')) {
    throw 'An existing install staging directory does not have the protected installer ACL.'
  }
}

$data = [IO.Path]::GetFullPath($DataRoot).TrimEnd('\')
$updates = Join-Path $data 'Updates'
$attempt = [IO.Path]::GetFullPath($AttemptRoot).TrimEnd('\')
if ((Split-Path -Parent $attempt) -ine $updates -or (Split-Path -Leaf $attempt) -notmatch '^attempt-\d+\.\d+\.\d+-[0-9]+-[0-9]+$') {
  throw 'Invalid full-install attempt path.'
}
if ($BundleExtractRoot) {
  $bundle = [IO.Path]::GetFullPath($BundleExtractRoot).TrimEnd('\')
  if ($bundle -ine "$attempt-bundle") {
    throw 'The .NET extraction directory must be the sibling named after this install attempt plus -bundle.'
  }
}
if (-not ([Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)) {
  throw 'Install staging requires an elevated administrator.'
}

Add-Type -TypeDefinition @"
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

public static class NovoraStagingDirectories
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint shareMode, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out AttributeTag info, uint size);

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTag { internal uint Attributes; internal uint Tag; }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes {
        internal int Size;
        internal IntPtr Descriptor;
        internal int InheritHandle;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateDirectory(string path, ref SecurityAttributes security);

    [DllImport("advapi32.dll")]
    private static extern int GetSecurityInfo(SafeFileHandle handle, int type, uint information,
        IntPtr owner, IntPtr group, IntPtr dacl, IntPtr sacl, out IntPtr descriptor);

    [DllImport("advapi32.dll")]
    private static extern int SetSecurityInfo(SafeFileHandle handle, int type, uint information,
        byte[] owner, IntPtr group, byte[] dacl, IntPtr sacl);

    [DllImport("advapi32.dll")]
    private static extern int GetSecurityDescriptorLength(IntPtr descriptor);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    public static SafeFileHandle Open(string path, bool changeSecurity)
    {
        const uint ReadControlAndAttributes = 0x20080;
        const uint WriteDacAndOwner = 0xC0000;
        const uint OpenDirectoryWithoutFollowingLink = 0x02200000;
        // No FILE_SHARE_DELETE: pin each ancestor before opening its child.
        var handle = CreateFile(path, ReadControlAndAttributes | (changeSecurity ? WriteDacAndOwner : 0),
            3, IntPtr.Zero, 3, OpenDirectoryWithoutFollowingLink, IntPtr.Zero);
        try
        {
            if (handle.IsInvalid) throw new Win32Exception();
            AssertPlainDirectory(handle);
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    public static void AssertPlainDirectory(SafeFileHandle handle)
    {
        AttributeTag info;
        if (!GetFileInformationByHandleEx(handle, 9, out info, 8)) throw new Win32Exception();
        if ((info.Attributes & 0x410) != 0x10)
            throw new System.IO.IOException("Install staging must not traverse a reparse point or non-directory.");
    }

    public static byte[] ReadAcl(SafeFileHandle handle)
    {
        IntPtr descriptor;
        int code = GetSecurityInfo(handle, 1, 5, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out descriptor);
        if (code != 0) throw new Win32Exception(code);
        try
        {
            var bytes = new byte[GetSecurityDescriptorLength(descriptor)];
            Marshal.Copy(descriptor, bytes, 0, bytes.Length);
            return bytes;
        }
        finally { LocalFree(descriptor); }
    }

    public static void SetProtectedAcl(SafeFileHandle handle, byte[] owner, byte[] dacl)
    {
        const uint ProtectedOwnerAndDacl = 0x80000005;
        int code = SetSecurityInfo(handle, 1, ProtectedOwnerAndDacl, owner, IntPtr.Zero, dacl, IntPtr.Zero);
        if (code != 0) throw new Win32Exception(code);
    }

    public static bool Create(string path, byte[] descriptor)
    {
        var pinned = GCHandle.Alloc(descriptor, GCHandleType.Pinned);
        try
        {
            var security = new SecurityAttributes { Size = Marshal.SizeOf(typeof(SecurityAttributes)), Descriptor = pinned.AddrOfPinnedObject() };
            if (CreateDirectory(path, ref security)) return true;
            int error = Marshal.GetLastWin32Error();
            if (error == 183) return false; // ERROR_ALREADY_EXISTS
            throw new Win32Exception(error);
        }
        finally { pinned.Free(); }
    }
}
"@

function Read-PinnedAcl($Pin) {
  $acl = New-Object Security.AccessControl.DirectorySecurity
  $binary = [NovoraStagingDirectories]::ReadAcl($Pin)
  $raw = [Security.AccessControl.RawSecurityDescriptor]::new($binary, 0)
  if ($null -eq $raw.DiscretionaryAcl) { throw 'Install staging requires a directory DACL.' }
  $acl.SetSecurityDescriptorBinaryForm($binary, 'Owner,Access')
  return $acl
}

function Lock-StableAncestors([string]$ChildPath) {
  $ancestors = @()
  $ancestor = Split-Path -Parent $ChildPath
  while ($ancestor) {
    $ancestors = @($ancestor) + $ancestors
    $ancestor = Split-Path -Parent $ancestor
  }
  foreach ($path in $ancestors) {
    $pin = [NovoraStagingDirectories]::Open($path, $false)
    $pins.Add($pin)
    Assert-StableParent (Read-PinnedAcl $pin)
  }
}

$expected = New-ProtectedDirectorySecurity
$descriptor = $expected.GetSecurityDescriptorBinaryForm()
$pins = New-Object 'System.Collections.Generic.List[Microsoft.Win32.SafeHandles.SafeFileHandle]'
try {
  Lock-StableAncestors $data
  # config contains the shared recovery journal. Legacy ProgramData inheritance
  # grants Users CreateFiles/CreateDirectories on config itself, even after the
  # data root was secured. Normalize both directory objects before handoff;
  # retain descendant grants and never recursively reset existing data ACLs.
  foreach ($path in @($data, (Join-Path $data 'config'))) {
    $null = [NovoraStagingDirectories]::Create($path, $descriptor)
    $directoryPin = [NovoraStagingDirectories]::Open($path, $true)
    $pins.Add($directoryPin)
    $directoryAcl = Read-PinnedAcl $directoryPin
    if (Protect-LegacyDataRootAcl $directoryAcl) {
      $raw = [Security.AccessControl.RawSecurityDescriptor]::new($directoryAcl.GetSecurityDescriptorBinaryForm(), 0)
      $ownerBytes = New-Object byte[] $raw.Owner.BinaryLength
      $daclBytes = New-Object byte[] $raw.DiscretionaryAcl.BinaryLength
      $raw.Owner.GetBinaryForm($ownerBytes, 0)
      $raw.DiscretionaryAcl.GetBinaryForm($daclBytes, 0)
      [NovoraStagingDirectories]::SetProtectedAcl($directoryPin, $ownerBytes, $daclBytes)
      if (Protect-LegacyDataRootAcl (Read-PinnedAcl $directoryPin)) {
        throw "Install maintenance directory ACL was not protected: $path"
      }
    }
    # Pin and recheck the same object before opening its children.
    [NovoraStagingDirectories]::AssertPlainDirectory($directoryPin)
  }

  $null = [NovoraStagingDirectories]::Create($updates, $descriptor)
  $updatesPin = [NovoraStagingDirectories]::Open($updates, $false)
  $pins.Add($updatesPin)
  Assert-StagingAcl (Read-PinnedAcl $updatesPin) $expected
  if ($bundle) {
    $bundleAcl = New-ProtectedDirectorySecurity -AdminOnly
    if (-not [NovoraStagingDirectories]::Create($bundle, $bundleAcl.GetSecurityDescriptorBinaryForm())) {
      throw 'The .NET bundle extraction directory already exists; use a new install attempt.'
    }
    $pin = [NovoraStagingDirectories]::Open($bundle, $false)
    $pins.Add($pin)
    Assert-StagingAcl (Read-PinnedAcl $pin) $bundleAcl -AdminOnly
  }
  if (-not [NovoraStagingDirectories]::Create($attempt, $descriptor)) { throw 'Install attempt already exists.' }
  $attemptPin = [NovoraStagingDirectories]::Open($attempt, $false)
  $pins.Add($attemptPin)
  Assert-StagingAcl (Read-PinnedAcl $attemptPin) $expected
} finally {
  $pins.Reverse()
  foreach ($pin in $pins) { $pin.Dispose() }
}
