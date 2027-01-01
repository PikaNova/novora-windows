#requires -Version 5.1
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$root = Join-Path $env:TEMP ('novora-staged-deploy-' + [Guid]::NewGuid().ToString('N'))
$install = Join-Path $root 'program'
$data = Join-Path $root 'data'
$stage = Join-Path $data 'Updates\attempt-2.8.4-fixture'
$scriptPath = Join-Path $PSScriptRoot 'deploy-staged-payload.ps1'
function Assert($condition, $message) { if (-not $condition) { throw $message }; Write-Output "PASS: $message" }
function Import-ProductionFunction([string]$Name) {
  $tokens = $null
  $errors = $null
  $ast = [System.Management.Automation.Language.Parser]::ParseFile($scriptPath, [ref]$tokens, [ref]$errors)
  $definition = $ast.Find({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $Name }, $true)
  if (-not $definition) { throw "Missing production helper: $Name" }
  return $definition.Extent.Text
}
Invoke-Expression (Import-ProductionFunction 'Get-NovoraExistingPayloadBytes')
Invoke-Expression (Import-ProductionFunction 'Get-NovoraDeploymentSpaceRequirement')
$spaceEntries = @(
  [pscustomobject]@{ Bytes = 120L; ExistingBytes = 0L }
  [pscustomobject]@{ Bytes = 80L; ExistingBytes = 20L }
  [pscustomobject]@{ Bytes = 10L; ExistingBytes = 200L }
)
$spaceRequirement = Get-NovoraDeploymentSpaceRequirement $spaceEntries
Assert ($spaceRequirement -eq 200L) 'space preflight accounts for cumulative growth plus the next partial copy, including ordered shrinkage'
$regularFileSpace = Get-NovoraExistingPayloadBytes ([pscustomobject]@{ Length = 200L; Attributes = [IO.FileAttributes]::Archive })
$sparseFileSpace = Get-NovoraExistingPayloadBytes ([pscustomobject]@{ Length = 200L; Attributes = [IO.FileAttributes]::SparseFile })
$compressedFileSpace = Get-NovoraExistingPayloadBytes ([pscustomobject]@{ Length = 200L; Attributes = [IO.FileAttributes]::Compressed })
Assert ($regularFileSpace -eq 200L -and $sparseFileSpace -eq 0L -and $compressedFileSpace -eq 0L) 'space preflight never credits sparse or compressed old-file bytes as reclaimable'
$installerSource = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'Novora.iss'))
$runnerSource = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'install-runner.ps1'))
Assert ($installerSource.Contains('Source: "{#PayloadDir}\*"; DestDir: "{code:GetAttemptRoot}"') -and
  $installerSource.Contains('\launch-setup.ps1" -InstallRoot') -and $runnerSource.Contains('if ($FullInstall)') -and
  -not $installerSource.Contains('DelTree(StagingRoot')) 'Inno stages the deployment scripts outside the install root and delegates to Updater'
Assert ($installerSource.Contains('Name: "chinesesimp"; MessagesFile: "Languages\ChineseSimplified.isl"') -and $installerSource.Contains('AppName=Novora 学校服务端')) 'installer UI uses its bundled Simplified Chinese language'
Assert ($runnerSource.Contains('$form.TopMost = $true') -and $runnerSource.Contains('[double]$event.bytesCurrent / [double]$event.bytesTotal')) 'legacy maintenance progress window stays visible and renders byte progress'
Assert ($runnerSource.Contains('if ($ClearStagingOnly)') -and $runnerSource.Contains('if ($RecoveryOnly)') -and $runnerSource.Contains("-Stage cleanup -Item") -and $runnerSource.Contains('restore-install-services.ps1')) 'runner exposes cleanup and recovery stages through the maintenance progress window'
function Write-FixtureManifest([string[]]$Files) {
  [IO.File]::WriteAllText((Join-Path $stage 'payload-files.json'), ($Files | ConvertTo-Json), (New-Object Text.UTF8Encoding($false)))
}
New-Item -ItemType Directory -Force -Path $install, $stage, (Join-Path $data 'config') | Out-Null
try {
  [IO.File]::WriteAllText((Join-Path $install 'package.json'), '{"version":"2.8.3"}')
  [IO.File]::WriteAllText((Join-Path $stage 'package.json'), '{"version":"2.8.4"}')
  [IO.File]::WriteAllText((Join-Path $stage 'package-lock.json'), '{"lockfileVersion":3}')
  New-Item -ItemType Directory -Force -Path (Join-Path $stage 'server-build\server') | Out-Null
  [IO.File]::WriteAllText((Join-Path $stage 'server-build\server\serve.js'), 'new-payload')
  New-Item -ItemType Directory -Force -Path (Join-Path $stage 'desktop\tray') | Out-Null
  [IO.File]::WriteAllText((Join-Path $stage 'desktop\NovoraLauncher.exe'), 'fixture launcher')
  [IO.File]::WriteAllText((Join-Path $stage 'desktop\tray\NovoraTray.exe'), 'fixture tray')
  $fixtureFiles = @('package.json', 'package-lock.json', 'server-build/server/serve.js', 'desktop/NovoraLauncher.exe', 'desktop/tray/NovoraTray.exe', 'payload-files.json')
  Write-FixtureManifest $fixtureFiles
  # In ordinal order the hyphen sorts before the dot, irrespective of the
  # build machine's or installer's PowerShell engine and culture.
  $identityInput = (@('desktop/NovoraLauncher.exe', 'desktop/tray/NovoraTray.exe', 'package-lock.json', 'package.json', 'server-build/server/serve.js') | ForEach-Object {
    $_ + ':' + (Get-FileHash -LiteralPath (Join-Path $stage $_) -Algorithm SHA256).Hash
  }) -join "`n"
  $sha = [Security.Cryptography.SHA256]::Create()
  try { $expectedBuildId = [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($identityInput))).Replace('-', '').Substring(0, 12).ToLowerInvariant() }
  finally { $sha.Dispose() }
  $identityManifest = Join-Path $stage 'payload-hashes.json'
  [IO.File]::WriteAllText($identityManifest, (@{ version = '2.8.4'; buildId = $expectedBuildId } | ConvertTo-Json))
  . (Join-Path $PSScriptRoot 'operation-progress.ps1')
  Update-NovoraInstallJournal -DataRoot $data -Phase 'deploying' -ProductVersion '2.8.4' | Out-Null
  $previousProgress = $env:NOVORA_PROGRESS_FILE
  $env:NOVORA_PROGRESS_FILE = Join-Path $root 'progress.json'
  & $scriptPath -InstallRoot $install -StagingRoot $stage -DataRoot $data
  $progress = [IO.File]::ReadAllText($env:NOVORA_PROGRESS_FILE) | ConvertFrom-Json
  Assert ($progress.filesCurrent -eq $fixtureFiles.Count -and $progress.filesTotal -eq $fixtureFiles.Count -and $progress.bytesCurrent -gt 0 -and $progress.bytesCurrent -eq $progress.bytesTotal -and $progress.current -eq $progress.total) 'deployment reports completed file and byte counts'
  $env:NOVORA_PROGRESS_FILE = $previousProgress
  $active = [IO.File]::ReadAllText((Join-Path $install 'active-version.json')) | ConvertFrom-Json
  Assert ($active.version -eq '2.8.4' -and $active.buildId -match '^[0-9a-f]{12}$' -and $active.directory -eq "versions/2.8.4-$($active.buildId)") 'deployment atomically activates a build-specific version directory'
  Assert ($active.clientDirectory -ceq ($active.directory + '/desktop') -and (Test-Path -LiteralPath (Join-Path $install ($active.clientDirectory + '/tray/NovoraTray.exe')))) 'full deployment explicitly selects its immutable desktop and tray directory'
  Assert ($active.buildId -ceq $expectedBuildId) 'deployment uses the build ID generated by ordinal payload ordering'
  Assert (([IO.File]::ReadAllText((Join-Path $install ($active.directory.Replace('/', '\') + '\package.json'))) | ConvertFrom-Json).version -eq '2.8.4') 'validated application manifest is deployed inside the active version'
  Assert ([IO.File]::ReadAllText((Join-Path $install ($active.directory.Replace('/', '\') + '\server-build\server\serve.js'))) -eq 'new-payload') 'validated application files deploy into the active version directory'
  $journal = [IO.File]::ReadAllText((Join-Path $data 'config\windows-install-state.json')) | ConvertFrom-Json
  Assert ($journal.phase -eq 'files-switched') 'successful file switch advances install journal'
  $journal.attemptId = [Guid]::NewGuid().ToString('N')
  $journal.phase = 'deploying'
  [IO.File]::WriteAllText((Join-Path $data 'config\windows-install-state.json'), ($journal | ConvertTo-Json -Depth 4))
  & $scriptPath -InstallRoot $install -StagingRoot $stage -DataRoot $data
  Assert (@(Get-ChildItem -LiteralPath (Join-Path $install 'versions') -Directory -Filter '*.staging-*').Count -eq 0) 'replaying an already active build verifies and reuses its immutable version directory'

  [IO.File]::WriteAllText((Join-Path $install 'active-version.json'), '{"version":"2.8.3","directory":"."}')
  $journal.attemptId = [Guid]::NewGuid().ToString('N')
  $journal.phase = 'deploying'
  [IO.File]::WriteAllText((Join-Path $data 'config\windows-install-state.json'), ($journal | ConvertTo-Json -Depth 4))
  & $scriptPath -InstallRoot $install -StagingRoot $stage -DataRoot $data
  $recoveredActive = [IO.File]::ReadAllText((Join-Path $install 'active-version.json')) | ConvertFrom-Json
  Assert ($recoveredActive.directory -eq $active.directory -and $recoveredActive.buildId -eq $active.buildId) 'deployment resumes after the version directory is published but before the active pointer is switched'
  Remove-Item -LiteralPath $identityManifest -Force

  [IO.File]::WriteAllText((Join-Path $install ($active.directory.Replace('/', '\') + '\unexpected.txt')), 'unexpected')
  $journal.attemptId = [Guid]::NewGuid().ToString('N')
  $journal.phase = 'deploying'
  [IO.File]::WriteAllText((Join-Path $data 'config\windows-install-state.json'), ($journal | ConvertTo-Json -Depth 4))
  $rejected = $false
  try { & $scriptPath -InstallRoot $install -StagingRoot $stage -DataRoot $data } catch { $rejected = $true }
  Assert $rejected 'deployment rejects an existing version directory with files outside the immutable payload set'
  Remove-Item -LiteralPath (Join-Path $install ($active.directory.Replace('/', '\') + '\unexpected.txt')) -Force

  # A missing payload file must be rejected before the active version pointer changes.
  $journal.attemptId = [Guid]::NewGuid().ToString('N')
  $journal.phase = 'deploying'
  [IO.File]::WriteAllText((Join-Path $data 'config\windows-install-state.json'), ($journal | ConvertTo-Json -Depth 4))
  Remove-Item -LiteralPath (Join-Path $stage 'server-build\server\serve.js') -Force
  $rejected = $false
  try { & $scriptPath -InstallRoot $install -StagingRoot $stage -DataRoot $data } catch { $rejected = $true }
  Assert ($rejected -and ([IO.File]::ReadAllText((Join-Path $install 'active-version.json')) | ConvertFrom-Json).version -eq '2.8.4') 'missing staged file is rejected before changing the active pointer'

  [IO.File]::WriteAllText((Join-Path $stage 'server-build\server\serve.js'), 'newer-payload')
  Write-FixtureManifest @('package.json', '../outside.txt', 'payload-files.json')
  $rejected = $false
  try { & $scriptPath -InstallRoot $install -StagingRoot $stage -DataRoot $data } catch { $rejected = $true }
  Assert ($rejected -and -not (Test-Path -LiteralPath (Join-Path $root 'outside.txt'))) 'traversal manifest is rejected before deployment'
  Assert (@(Get-ChildItem -LiteralPath $install -Filter '*.novora-*.partial' -File -Recurse).Count -eq 0) 'deployment leaves no partial files after rejected input'

  $legacyInstall = Join-Path $root 'legacy-program'
  $legacyStage = Join-Path $root 'legacy-stage'
  $legacyData = Join-Path $root 'legacy-data'
  New-Item -ItemType Directory -Force -Path (Join-Path $legacyInstall 'postgres\bin'), (Join-Path $legacyStage 'server-build\server'), (Join-Path $legacyStage 'runtime\postgres\bin'), (Join-Path $legacyData 'config') | Out-Null
  [IO.File]::WriteAllText((Join-Path $legacyInstall 'postgres\bin\pg_ctl.exe'), 'legacy-postgres')
  [IO.File]::WriteAllText((Join-Path $legacyStage 'package.json'), '{"version":"2.8.4"}')
  [IO.File]::WriteAllText((Join-Path $legacyStage 'server-build\server\serve.js'), 'new-payload')
  [IO.File]::WriteAllText((Join-Path $legacyStage 'runtime\postgres\bin\pg_ctl.exe'), 'stable-postgres')
  [IO.File]::WriteAllText((Join-Path $legacyStage 'runtime\postgres\bin\postgres.exe'), 'stable-postgres')
  [IO.File]::WriteAllText((Join-Path $legacyStage 'payload-files.json'), (@('package.json','server-build/server/serve.js','runtime/postgres/bin/pg_ctl.exe','runtime/postgres/bin/postgres.exe','payload-files.json') | ConvertTo-Json))
  $mockPostgres = [pscustomobject]@{
    PathName = '"{0}\postgres\bin\pg_ctl.exe" runservice -N "NovoraPostgreSQL" -D "{1}\postgres-data" -w' -f $legacyInstall, $legacyData
  }
  function Get-CimInstance {
    [CmdletBinding()]param($ClassName, $Filter)
    if ($ClassName -eq 'Win32_Service' -and $Filter -eq "Name='NovoraPostgreSQL'") { return $mockPostgres }
    throw "Unexpected fixture query: $ClassName $Filter"
  }
  function Invoke-CimMethod {
    [CmdletBinding()]param($InputObject, $MethodName, $Arguments)
    if ($InputObject -ne $mockPostgres -or $MethodName -ne 'Change') { throw 'Unexpected fixture service mutation' }
    $InputObject.PathName = $Arguments.PathName
    return @{ ReturnValue = 0 }
  }
  Update-NovoraInstallJournal -DataRoot $legacyData -Phase 'deploying' -ProductVersion '2.8.4' | Out-Null
  $originalPostgresImage = $mockPostgres.PathName
  & $scriptPath -InstallRoot $legacyInstall -StagingRoot $legacyStage -DataRoot $legacyData -PreservePostgres -Mode Deploy
  Assert ($mockPostgres.PathName -ceq $originalPostgresImage -and
    -not (Test-Path -LiteralPath (Join-Path $legacyInstall 'runtime\postgres')) -and
    -not (Test-Path -LiteralPath (Join-Path $legacyInstall 'active-version.json'))) 'phased deployment leaves PostgreSQL registration, runtime and active pointer untouched'
  Update-NovoraInstallJournal -DataRoot $legacyData -Phase 'deploying' -ProductVersion '2.8.4' | Out-Null
  & $scriptPath -InstallRoot $legacyInstall -StagingRoot $legacyStage -DataRoot $legacyData -PreservePostgres
  Assert (([IO.File]::ReadAllText((Join-Path $legacyInstall 'postgres\bin\pg_ctl.exe')) -eq 'legacy-postgres') -and
    ([IO.File]::ReadAllText((Join-Path $legacyInstall 'runtime\postgres\bin\pg_ctl.exe')) -eq 'stable-postgres')) 'preserve-mode deployment atomically adds the stable PostgreSQL runtime without changing the legacy runtime'
  $deploySource = [IO.File]::ReadAllText($scriptPath)
  $stableExecutable = [IO.Path]::GetFullPath((Join-Path $legacyInstall 'runtime\postgres\bin\pg_ctl.exe'))
  $stableData = [IO.Path]::GetFullPath((Join-Path $legacyData 'postgres-data'))
  $stableImage = '"{0}" runservice -N "NovoraPostgreSQL" -D "{1}" -w' -f $stableExecutable, $stableData
  Assert ($mockPostgres.PathName -eq $stableImage) "preserve-mode deployment assigns the stable executable and preserves the PostgreSQL data path; expected [$stableImage], got [$($mockPostgres.PathName)]"
  Assert ($deploySource.Contains("ValidateSet('DeployAndActivate', 'Deploy', 'SelfTest', 'Activate')") -and
    $deploySource.Contains("'version-deployed'") -and $deploySource.Contains("'version-self-tested'") -and
    $deploySource.Contains("config\windows-install-target.json") -and
    $deploySource.Contains("server-build\server\serve.js")) 'deployment exposes separate attempt-bound publish, static self-test and activation modes'
  Write-Output 'STAGED DEPLOY SMOKE PASS (disposable directories only)'
} finally { $env:NOVORA_PROGRESS_FILE = $previousProgress; Write-Output "Retained isolated fixtures: $root" }
