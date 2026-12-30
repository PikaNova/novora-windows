#requires -Version 5.1
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$root = Join-Path $env:TEMP ('novora-local-handoff-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $root | Out-Null
$project = Join-Path $root 'LocalHandoffSmoke.csproj'
$updater = [Security.SecurityElement]::Escape((Join-Path $PSScriptRoot 'Novora.Updater'))
$update = [Security.SecurityElement]::Escape((Join-Path $PSScriptRoot 'Novora.Update\Novora.Update.csproj'))
@"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0-windows</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>
  <ItemGroup>
    <Compile Include="$updater\LocalInstallHandoff.cs;$updater\AttemptDirectory.cs;$updater\PayloadManifest.cs;$updater\UpdateInvocation.cs;$updater\FullInstallWindowModel.cs" />
    <ProjectReference Include="$update" />
  </ItemGroup>
</Project>
"@ | Set-Content -LiteralPath $project -Encoding utf8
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
Console.WriteLine("LOCAL INSTALL HANDOFF SMOKE PASS");
'@ | Set-Content -LiteralPath (Join-Path $root 'Program.cs') -Encoding utf8
& dotnet run --project $project --configuration Release -- $root
if ($LASTEXITCODE -ne 0) { throw "Local handoff smoke failed; fixture: $root" }
