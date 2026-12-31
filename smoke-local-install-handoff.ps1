#requires -Version 5.1
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $env:TEMP ('novora-local-handoff-' + [Guid]::NewGuid().ToString('N'))))
New-Item -ItemType Directory -Path $root | Out-Null
$project = Join-Path $root 'LocalHandoffSmoke.csproj'
$updater = [Security.SecurityElement]::Escape((Join-Path $PSScriptRoot 'Novora.Updater'))
$update = [Security.SecurityElement]::Escape((Join-Path $PSScriptRoot 'Novora.Update\Novora.Update.csproj'))
@"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0-windows</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>
  <ItemGroup>
    <Compile Include="$updater\LocalInstallHandoff.cs;$updater\AttemptDirectory.cs;$updater\PayloadManifest.cs;$updater\UpdateInvocation.cs;$updater\FullInstallWindowModel.cs;$updater\OperationProgressDetails.cs;$updater\InstallStageCatalog.cs;$updater\OfflineInstallResult.cs" />
    <ProjectReference Include="$update" />
  </ItemGroup>
</Project>
"@ | Set-Content -LiteralPath $project -Encoding utf8
# Exercise the production JSON producer, not just hand-written C# fixtures.
# Only file publication is replaced: this contract check needs no privileged ACL changes.
$launcher = Join-Path $PSScriptRoot 'launch-setup.ps1'
$tokens = $null
$parseErrors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($launcher, [ref]$tokens, [ref]$parseErrors)
if ($parseErrors.Count) { throw 'launch-setup.ps1 failed to parse.' }
$writer = $ast.Find({ param($node)
  $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Write-LocalInstallHandoff'
}, $true)
if ($null -eq $writer) { throw 'Production handoff writer was not found.' }
. ([scriptblock]::Create($writer.Extent.Text))
function Write-ProtectedHandoffFile([string]$Path, [string]$Content) {
  [IO.File]::WriteAllText($Path, $Content, [Text.UTF8Encoding]::new($false))
}
$Version = '2.8.6'
$install = Join-Path $root 'Program Files\Novora'
$data = Join-Path $root 'ProgramData\Novora'
$attempt = Join-Path $data 'Updates\attempt-2.8.6-fixture'
New-Item -ItemType Directory -Path $attempt | Out-Null
$manifestPath = Join-Path $attempt 'payload-hashes.json'
[IO.File]::WriteAllText($manifestPath, '{"format":1,"targetProduct":"PikaNova/Novora","version":"2.8.6","buildId":"0123456789ab","files":[]}')
$ExpectedManifestSha256 = (Get-FileHash -LiteralPath $manifestPath -Algorithm SHA256).Hash
foreach ($case in @(
    @{ Name = 'interactive-fresh'; Mode = 'Setup'; Kind = 'fresh'; Silent = $false },
    @{ Name = 'interactive-existing'; Mode = 'Setup'; Kind = 'existing'; Silent = $false },
    @{ Name = 'silent-fresh'; Mode = 'Setup'; Kind = 'fresh'; Silent = $true },
    @{ Name = 'silent-repair'; Mode = 'Repair'; Kind = 'existing'; Silent = $true })) {
  $Mode = $case.Mode
  $InstallKind = $case.Kind
  $Silent = [switch]$case.Silent
  $bundle = Join-Path $root $case.Name
  New-Item -ItemType Directory -Path $bundle | Out-Null
  Write-LocalInstallHandoff -BundlePath $bundle -InstallPath $install -DataPath $data -AttemptPath $attempt | Out-Null
}
# Exercise real progress publication with and without the new full-install binding.
. (Join-Path $PSScriptRoot 'operation-progress.ps1')
$previousProgress = $env:NOVORA_PROGRESS_FILE
$previousAttempt = $env:NOVORA_ATTEMPT_ID
try {
  $env:NOVORA_ATTEMPT_ID = 'a3d962f4-c882-4b2c-984a-2d9526caf179'
  $env:NOVORA_PROGRESS_FILE = Join-Path $root 'bound-progress.json'
  Write-NovoraProgress -Stage preflight -Item 'database-ok' -Status succeeded -CheckId database-connection -CheckState succeeded
  Write-NovoraProgress -Stage preflight -Item 'production-preflight' -Status succeeded -FilesCurrent 0 -FilesTotal 12
  $env:NOVORA_ATTEMPT_ID = $null
  $env:NOVORA_PROGRESS_FILE = Join-Path $root 'unbound-progress.json'
  Write-NovoraProgress -Stage preflight -Item 'legacy-preflight' -Status succeeded
} finally {
  $env:NOVORA_PROGRESS_FILE = $previousProgress
  $env:NOVORA_ATTEMPT_ID = $previousAttempt
}
@'
using System.Security.AccessControl;
using System.Text.Json;
using Novora.Updater;

static void Pass(string name) => Console.WriteLine("PASS: " + name);
static void Reject<T>(Action action, string name) where T : Exception
{
    try { action(); }
    catch (T) { Pass(name); return; }
    throw new Exception("Expected rejection: " + name);
}

var temp = Path.GetFullPath(args[0]);
var data = Path.Combine(temp, "ProgramData", "Novora");
var install = Path.Combine(temp, "Program Files", "Novora");
var attempt = Path.Combine(data, "Updates", "attempt-2.8.6-fixture");
var bundle = attempt + "-bundle";
Directory.CreateDirectory(attempt);
var id = Guid.NewGuid();
const string version = "2.8.6", build = "0123456789ab";
var sha = new string('a', 64);
byte[] Record(bool repair = false) => JsonSerializer.SerializeToUtf8Bytes(new
{
    format = 1, attemptId = id, installRoot = install, dataRoot = data, attemptRoot = attempt, version,
    operation = repair ? "repair" : "full-install", installKind = repair ? null : "fresh", silent = true,
    buildId = build, manifestSha256 = sha, confirmedAt = DateTimeOffset.UtcNow.ToString("o"), confirmationMode = "silent", confirmationSource = "silent-policy"
});
LocalInstallHandoff Read(string? candidateInstall = null, string? candidateData = null, string? candidateAttempt = null,
    string candidateVersion = version, string? candidateId = null, bool repair = false, bool silent = true)
    => LocalInstallHandoff.ReadRecord(Record(), bundle, candidateInstall ?? install, candidateData ?? data,
        candidateAttempt ?? attempt, candidateVersion, candidateId ?? id.ToString("D"), repair ? null : "fresh", repair, silent);

foreach (var candidate in new[]
{
    (Name: "interactive-fresh", Kind: (string?)"fresh", Repair: false, Silent: false),
    (Name: "interactive-existing", Kind: (string?)"existing", Repair: false, Silent: false),
    (Name: "silent-fresh", Kind: (string?)"fresh", Repair: false, Silent: true),
    (Name: "silent-repair", Kind: (string?)null, Repair: true, Silent: true)
})
{
    var fixtureBundle = Path.Combine(temp, candidate.Name);
    var json = File.ReadAllBytes(Path.Combine(fixtureBundle, LocalInstallHandoff.FileName));
    using var document = JsonDocument.Parse(json);
    var producedId = document.RootElement.GetProperty("attemptId").GetString();
    var producedHash = document.RootElement.GetProperty("manifestSha256").GetString()!;
    LocalInstallHandoff.ReadRecord(json, fixtureBundle, install, data, attempt, version, producedId,
        candidate.Kind, candidate.Repair, candidate.Silent).VerifyPayload(new(build, producedHash));
    Pass("production launcher JSON is accepted by the worker: " + candidate.Name);
}

var progressOptions = new FullInstallWindowOptions(Path.Combine(temp, "bound-progress.json"),
    AttemptId: "a3d962f4-c882-4b2c-984a-2d9526caf179");
var progress = FullInstallProgressReader.Read(progressOptions, DateTimeOffset.UtcNow.AddHours(-1));
if (progress.Action != "production-preflight") throw new Exception("Production progress is not visible to the bound UI reader.");
Pass("production progress carries the attempt identity and is visible to the UI reader");
if (progress.Percent != 0 || progress.Sample?.FilesTotal != 12 || progress.Sample.CheckResults?["database-connection"] != "succeeded") throw new Exception("Production quantities or persisted checks were lost.");
Pass("PowerShell 5.1 progress carries zero file counts, timestamp and persisted check results");
var wrongProgress = FullInstallProgressReader.Read(progressOptions with { AttemptId = id.ToString("D") }, DateTimeOffset.UtcNow.AddHours(-1));
if (wrongProgress.Action is not null) throw new Exception("Progress from a different attempt was accepted.");
Pass("UI reader still ignores progress from another attempt");
using (var unbound = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(temp, "unbound-progress.json"))))
{
    if (unbound.RootElement.TryGetProperty("attemptId", out _)) throw new Exception("Legacy progress unexpectedly requires an attempt.");
    Pass("legacy progress publication remains usable without an attempt identity");
}
Read().VerifyPayload(new(build, sha));
LocalInstallHandoff.ReadRecord(Record(repair: true), bundle, install, data, attempt, version, id.ToString("D"),
    null, repair: true, silent: true).VerifyPayload(new(build, sha));
Pass("full install and repair bind the original attempt to the same verified build and manifest");
Reject<InvalidDataException>(() => Read(candidateInstall: install + "-wrong"), "reject wrong install root");
Reject<InvalidDataException>(() => Read(candidateData: data + "-wrong"), "reject wrong data root");
Reject<InvalidDataException>(() => Read(candidateAttempt: attempt + "-wrong"), "reject wrong attempt directory");
Reject<InvalidDataException>(() => Read(candidateVersion: "2.8.7"), "reject wrong release version");
Reject<InvalidDataException>(() => Read(candidateId: Guid.NewGuid().ToString("D")), "reject a new attempt ID on replay");
Reject<InvalidDataException>(() => Read(repair: true), "reject full install handoff used as repair");
Reject<InvalidDataException>(() => Read(silent: false), "reject changed silent flag on replay");
Reject<InvalidDataException>(() => Read().VerifyPayload(new("fedcba987654", sha)), "reject a different build of the same version");
Reject<InvalidDataException>(() => Read().VerifyPayload(new(build, new string('b', 64))), "reject a different manifest of the same build");

string[] Cli(string mode, string rootSwitch) => [mode, "--install-root", install, "--data-root", data,
    rootSwitch, attempt, "--version", version, "--install-kind", "fresh", "--attempt-id", id.ToString("D"), "--silent", "true"];
var legacy = UpdateInvocation.Parse(Cli("--offline-full-install", "--staging-root"));
var replay = UpdateInvocation.Parse(Cli("--finalize-initialized-install", "--attempt-dir"));
if (legacy.AttemptRoot != attempt || !replay.FinalizeInitializedInstall || replay.AttemptId != legacy.AttemptId)
    throw new Exception("Legacy and initialization invocation did not preserve original attempt.");
Pass("original attempt arguments work for legacy spelling and initialization replay");
Reject<ArgumentException>(() => UpdateInvocation.Parse([..Cli("--offline-full-install", "--staging-root"), "--attempt-dir", attempt]),
    "reject supplying both directory spellings");
try
{
    LocalInstallHandoff.Read(legacy);
    throw new Exception("Accepted an unprotected legacy attempt without a local handoff.");
}
catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidDataException)
{
    Pass("legacy staging-root spelling does not bypass local handoff checks");
}

DirectorySecurity Policy(string sddl)
{
    var security = new DirectorySecurity();
    security.SetSecurityDescriptorSddlForm(sddl);
    return security;
}
const int fullAccessMask = -1;
LocalInstallHandoff.CheckAcl(Policy("O:BAD:P(A;OICI;FA;;;BA)(A;OICI;FA;;;SY)"), fullAccessMask, false, true);
Pass("accept administrator/SYSTEM-only protected directory");
Reject<UnauthorizedAccessException>(() => LocalInstallHandoff.CheckAcl(
    Policy("O:BUD:P(A;OICI;FA;;;BA)(A;OICI;FA;;;SY)"), fullAccessMask, false, true), "reject untrusted owner despite otherwise safe DACL");
Reject<UnauthorizedAccessException>(() => LocalInstallHandoff.CheckAcl(
    Policy("O:BAD:P(A;OICI;FA;;;BA)(A;OICI;FA;;;SY)(A;OICI;FR;;;AU)"), fullAccessMask, false, true), "reject non-admin access to the private bundle");
Reject<UnauthorizedAccessException>(() => LocalInstallHandoff.CheckAcl(
    Policy("O:BAD:P(A;OICI;FA;;;BA)(A;OICI;FA;;;SY)(A;OICIIO;FW;;;AU)"), fullAccessMask, false, true), "reject inheritable write access below the private bundle");
foreach (var status in new[] { "awaiting-initialization", "awaiting-client-launch", "succeeded", "metadata-pending", "client-launch-failed" })
{
    var resultAttempt = Path.Combine(data, "Updates", "attempt-result-" + status);
    Directory.CreateDirectory(resultAttempt);
    var resultInvocation = UpdateInvocation.Parse(["--offline-full-install", "--install-root", install,
        "--data-root", data, "--attempt-dir", resultAttempt, "--version", version, "--install-kind", "existing", "--attempt-id", id.ToString("D")]);
    OfflineInstallResult.Write(resultInvocation, "full-install", status == "metadata-pending", status, "verified");
}
Console.WriteLine("LOCAL INSTALL HANDOFF SMOKE PASS");
'@ | Set-Content -LiteralPath (Join-Path $root 'Program.cs') -Encoding utf8
& dotnet run --project $project --configuration Release -- $root
if ($LASTEXITCODE -ne 0) { throw "Local handoff smoke failed; fixture: $root" }

# Read receipts generated by the actual C# writer with the actual Setup consumer.
foreach ($functionName in @('Read-InstallResult', 'Start-PostInstallClients')) {
  $function = $ast.Find({ param($node)
    $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $functionName
  }, $true)
  if ($null -eq $function) { throw "Production function was not found: $functionName" }
  . ([scriptblock]::Create($function.Extent.Text))
}
function Reject-Contract([scriptblock]$Action, [string]$Label) {
  try { & $Action | Out-Null } catch { Write-Output "PASS: $Label"; return }
  throw "Expected rejection: $Label"
}
$Mode = 'Resume'
foreach ($status in @('awaiting-initialization', 'awaiting-client-launch', 'succeeded', 'metadata-pending', 'client-launch-failed')) {
  $receiptAttempt = Join-Path $data "Updates\attempt-result-$status"
  $receipt = [IO.File]::ReadAllText((Join-Path $receiptAttempt 'updater\result.json')) | ConvertFrom-Json
  $code = if ($status -like 'awaiting-*') { 10 } else { 0 }
  $accepted = Read-InstallResult $receiptAttempt $receipt.attemptId $code
  if ($accepted.status -cne $status) { throw 'Consumer changed receipt status.' }
  Write-Output "PASS: C# receipt -> Setup consumer: $status / exit $code"
  Reject-Contract { Read-InstallResult $receiptAttempt ([Guid]::NewGuid().ToString('D')) $code } 'receipt from another attempt'
}
$receiptAttempt = Join-Path $data 'Updates\attempt-result-awaiting-client-launch'
$receiptFile = Join-Path $receiptAttempt 'updater\result.json'
$receipt = [IO.File]::ReadAllText($receiptFile) | ConvertFrom-Json
Reject-Contract { Read-InstallResult $receiptAttempt $receipt.attemptId 0 } 'paused receipt with success process exit'
$receipt.ok = $true
$receipt.exitCode = 0
[IO.File]::WriteAllText($receiptFile, ($receipt | ConvertTo-Json -Compress))
Reject-Contract { Read-InstallResult $receiptAttempt $receipt.attemptId 10 } 'original false-success receipt with paused process exit'

Write-Output 'SETUP RECEIPT CONTRACT SMOKE PASS'
