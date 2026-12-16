#requires -Version 5.1
[CmdletBinding()]
param(
    [string]$OutDir = (Join-Path $PSScriptRoot '..\bin\enterprise'),
    [string]$ToolPath,
    [string]$ToolSha256
)
$ErrorActionPreference = 'Stop'
$root = (Get-Item -LiteralPath (Join-Path $PSScriptRoot '..')).FullName
$framework = if ([Environment]::Is64BitOperatingSystem) { 'Framework64' } else { 'Framework' }
$compiler = Join-Path $env:WINDIR "Microsoft.NET\$framework\v4.0.30319\csc.exe"
if (!(Test-Path -LiteralPath $compiler -PathType Leaf)) { throw '.NET Framework 4.8 required.' }
$null = New-Item -ItemType Directory -Force -Path $OutDir
$out = (Get-Item -LiteralPath $OutDir).FullName
$payload = Join-Path $out 'payload'
if ((Test-Path -LiteralPath $payload) -and (Get-ChildItem -LiteralPath $payload -Force)) {
    throw 'Select a new output directory. Intune packages everything in the payload folder.'
}
$null = New-Item -ItemType Directory -Force -Path $payload
$flags = '/nologo','/langversion:5','/optimize+','/warnaserror+','/codepage:65001','/platform:anycpu','/define:FLEET_AGENT','/target:exe'
$refs = '/reference:System.ServiceProcess.dll','/reference:System.Management.dll',
        '/reference:System.Net.Http.dll','/reference:System.Web.Extensions.dll'
$agent = Join-Path $PSScriptRoot 'agent'
$files = @('Metrics.cs','Nvme.cs','Storage.cs','Health.cs') | ForEach-Object {Join-Path $root $_}
$files += @('AgentConnection.cs','FleetAgent.cs','Heartbeat.cs','Workplace.cs') | ForEach-Object {Join-Path $agent $_}
$tests = Join-Path $out 'AgentTests.exe'
& $compiler @flags @refs '/main:AgentTests' "/out:$tests" @files (Join-Path $agent 'tests\AgentTests.cs')
if ($LASTEXITCODE -ne 0) {throw 'Failed to build tests.'}
& $tests
if ($LASTEXITCODE -ne 0) {throw 'Agent tests failed.'}
& $compiler @flags @refs '/main:Puls.FleetAgent' "/out:$payload\PulsAgent.exe" @files
if ($LASTEXITCODE -ne 0) {throw 'Agent compilation failed.'}
& (Join-Path $root 'Build.ps1') -Managed -OutDir $payload
$intune = Join-Path $PSScriptRoot 'intune'
foreach ($name in 'Install.ps1','Uninstall.ps1','IntuneCommon.ps1','Detect.ps1') {
    $source = Join-Path $intune $name
    $errors=$null
    [void][Management.Automation.Language.Parser]::ParseFile($source,[ref]$null,[ref]$errors)
    if ($errors) {throw "Invalid PowerShell: $name"}
    Copy-Item -LiteralPath $source -Destination $payload
}
# Every failure phase of the installer has its own exit code.
$install = [IO.File]::ReadAllText("$payload\Install.ps1")
$known = [regex]::Match($install, '(?s)\$phases = (.+?)\$phase = ').Groups[1].Value
foreach ($m in [regex]::Matches($install, "\`$phase = ('[^']+')")) {
    if (!$known.Contains($m.Groups[1].Value)) {throw "Installer phase without an exit code: $($m.Groups[1].Value)"}
}
Copy-Item -LiteralPath (Join-Path $intune 'agent.template.json') -Destination "$payload\agent.json"
& "$payload\PulsAgent.exe" --check-config
if ($LASTEXITCODE -ne 2) {throw 'Generic template must have outbound monitoring disabled.'}
$detect = [IO.File]::ReadAllText("$payload\Detect.ps1")
$configured = $detect.Replace('[switch]$RequireConfigured = $false','[switch]$RequireConfigured = $true')
if ($configured -ceq $detect) {throw 'Cannot prepare strict detection script.'}
[IO.File]::WriteAllText("$out\Detect-Configured.ps1",$configured,[Text.UTF8Encoding]::new($true))
# Deployment helpers and organization-specific settings stay outside the Intune payload.
$setup = Join-Path $out 'deployment'
$null = New-Item -ItemType Directory -Path "$setup\Intune","$setup\organization" -Force
Copy-Item -LiteralPath "$out\Detect-Configured.ps1" -Destination "$setup\Intune"
Copy-Item -LiteralPath "$PSScriptRoot\deployment\New-PulsDeployment.ps1" -Destination $setup
foreach ($name in 'organization.example.json','devices.example.csv') {
    Copy-Item -LiteralPath "$PSScriptRoot\deployment\organization\$name" -Destination "$setup\organization"
}
foreach($exe in 'Puls.exe','PulsAgent.exe') {
    if ((Get-Item -LiteralPath "$payload\$exe").VersionInfo.FileVersion -ne '1.4.0.0') {throw 'Unexpected application version.'}
}
$expected = 'Puls.exe','PulsAgent.exe','Install.ps1','Uninstall.ps1','IntuneCommon.ps1','Detect.ps1','agent.json'
if (Compare-Object $expected @(Get-ChildItem -LiteralPath $payload -Force | Select-Object -ExpandProperty Name)) {
    throw 'Unexpected payload files.'
}
if ($ToolPath) {
    $tool = (Get-Item -LiteralPath $ToolPath).FullName
    if ($tool.StartsWith($payload+'\',[StringComparison]::OrdinalIgnoreCase)) {throw 'Do not package the tool.'}
    $auth = Get-AuthenticodeSignature -LiteralPath $tool
    if ($auth.Status -ne 'Valid' -or $auth.SignerCertificate.Subject -notmatch '(^|, )O=Microsoft Corporation(,|$)' -or
        $ToolSha256 -notmatch '^[a-fA-F0-9]{64}$' -or (Get-FileHash -LiteralPath $tool).Hash -ine $ToolSha256) {
        throw 'Microsoft signature or approved SHA256 mismatch.'
    }
    $pack = Join-Path $out 'package'
    $null = New-Item -ItemType Directory -Path $pack
    & $tool -c $payload -s Install.ps1 -o $pack -qq
    if ($LASTEXITCODE -ne 0 -or !(Test-Path "$pack\Install.intunewin")) {throw 'Microsoft packaging failed.'}
    Get-FileHash -LiteralPath "$pack\Install.intunewin"
}
# The disabled-template smoke test intentionally returns 2.
$global:LASTEXITCODE = 0
