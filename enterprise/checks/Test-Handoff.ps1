#requires -Version 5.1
# From main: .\enterprise\checks\Test-Handoff.ps1 -GatewayDir ..\gateway-branch\gateway -Panel
# Requires Windows, .NET Framework 4.8 and a local Go toolchain compatible with gateway/go.mod.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$GatewayDir,
    [switch]$Panel
)
$ErrorActionPreference = 'Stop'
$root = (Get-Item -LiteralPath (Join-Path $PSScriptRoot '..\..')).FullName
$gateway = (Get-Item -LiteralPath $GatewayDir).FullName
$go = (Get-Command go.exe -CommandType Application | Select-Object -First 1).Source
$framework = if ([Environment]::Is64BitOperatingSystem) { 'Framework64' } else { 'Framework' }
$runtime = Join-Path $env:WINDIR "Microsoft.NET\$framework\v4.0.30319"
$compiler = Join-Path $runtime 'csc.exe'
$flags = '/nologo','/langversion:5','/optimize+','/warnaserror+','/codepage:65001','/target:exe'
$refs = '/reference:System.ServiceProcess.dll','/reference:System.Management.dll',
    '/reference:System.Net.Http.dll','/reference:System.Web.Extensions.dll'
$parent = (Get-Item -LiteralPath ([IO.Path]::GetTempPath())).FullName
$name = 'PulsHandoff-' + [Guid]::NewGuid().ToString('N')
$temp = (New-Item -ItemType Directory -Path (Join-Path $parent $name)).FullName
$envBefore = @{}
try {
    foreach ($file in 'go.mod','main.go') {
        Copy-Item -LiteralPath (Join-Path $gateway $file) -Destination $temp
    }
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'cross_test.go') -Destination $temp
    $sources = 'Metrics.cs','Nvme.cs','Storage.cs','Health.cs',
        'enterprise\agent\AgentConnection.cs','enterprise\agent\FleetAgent.cs','enterprise\agent\Heartbeat.cs','enterprise\agent\Workplace.cs' |
        ForEach-Object { Join-Path $root $_ }
    $wire = Join-Path $temp 'FleetWire.exe'
    & $compiler @flags @refs /define:FLEET_AGENT /main:FleetWire "/out:$wire" @sources (Join-Path $PSScriptRoot 'FleetWire.cs')
    if ($LASTEXITCODE) { throw 'Wire fixture compilation failed.' }
    & $wire $temp
    if ($LASTEXITCODE) { throw 'C# fixture generation failed.' }

    # Do not download a toolchain or packages, or use a surrounding workspace.
    $offline = @{ GOENV='off'; GOFLAGS=''; GOTOOLCHAIN='local'; GOPROXY='off'; GOSUMDB='off'; GOWORK='off' }
    if (!$env:GOCACHE) { $offline.GOCACHE = Join-Path $temp 'go-cache' }
    foreach ($key in $offline.Keys) {
        $envBefore[$key] = [Environment]::GetEnvironmentVariable($key)
        [Environment]::SetEnvironmentVariable($key, $offline[$key])
    }
    Push-Location -LiteralPath $temp
    try {
        & $go test -buildvcs=false -count=1 -run '^TestCSharpWire$' -v .
        if ($LASTEXITCODE) { throw 'Gateway wire test failed.' }
    }
    finally { Pop-Location }

    if ($Panel) {
        # Only the disposable build has its settings path redirected. Fail if that source changes.
        $prefs = [IO.File]::ReadAllText((Join-Path $root 'Preferences.cs'))
        $needle = 'Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Name, "settings.ini"'
        if ([regex]::Matches($prefs, [regex]::Escape($needle)).Count -ne 1) { throw 'Review panel settings isolation.' }
        $isolated = Join-Path $temp 'Preferences.cs'
        [IO.File]::WriteAllText($isolated, $prefs.Replace($needle, 'AppDomain.CurrentDomain.BaseDirectory, "test-settings.ini"'))
        $panelSources = Get-ChildItem -LiteralPath $root -File -Filter '*.cs' |
            Where-Object Name -ne 'Preferences.cs' | Select-Object -ExpandProperty FullName
        $refs += '/reference:System.Drawing.dll','/reference:System.Windows.Forms.dll','/reference:System.Xaml.dll'
        $refs += 'WindowsBase','PresentationCore','PresentationFramework' | ForEach-Object { "/reference:$runtime\WPF\$_.dll" }
        $probe = Join-Path $temp 'PanelProbe.exe'
        $flags += '/define:MANAGED_TRAY','/main:Puls.EnterprisePanelProbe',"/win32manifest:$root\app.manifest",
            "/resource:$root\Panel.xaml,Panel.xaml","/out:$probe"
        & $compiler @flags @refs @panelSources $isolated (Join-Path $PSScriptRoot 'EnterprisePanelProbe.cs')
        if ($LASTEXITCODE) { throw 'WPF probe compilation failed.' }
        & $probe
        if ($LASTEXITCODE -or (Test-Path -LiteralPath (Join-Path $temp 'test-settings.ini'))) { throw 'WPF probe failed.' }
    }
}
finally {
    foreach ($key in $envBefore.Keys) { [Environment]::SetEnvironmentVariable($key, $envBefore[$key]) }
    $resolved = (Resolve-Path -LiteralPath $temp).ProviderPath
    if ($resolved -ne (Join-Path $parent $name) -or
        ((Get-Item -LiteralPath $resolved).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Unexpected temporary directory. Cleanup skipped.'
    }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
