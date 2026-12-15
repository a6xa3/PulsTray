$ErrorActionPreference = 'Stop'
$framework = if ([Environment]::Is64BitOperatingSystem) { 'Framework64' } else { 'Framework' }
$runtime = Join-Path $env:WINDIR "Microsoft.NET\$framework\v4.0.30319"
$compiler = Join-Path $runtime 'csc.exe'
$windowsBase = Join-Path $runtime 'WPF\WindowsBase.dll'
$src = Split-Path -Path $PSScriptRoot -Parent
$files = 'Health.cs', 'Metrics.cs', 'Storage.cs', 'Nvme.cs', 'Preferences.cs', 'Monitor.cs', 'Trends.cs', 'Report.cs', 'Advisor.cs', 'AiProfile.cs', 'Quota.cs', 'Analysis.cs' |
    ForEach-Object { Join-Path $src $_ }
$files += Join-Path $PSScriptRoot 'HealthTests.cs'
$files += Join-Path $PSScriptRoot 'TrendTests.cs'
$files += Join-Path $PSScriptRoot 'ReportTests.cs'
$files += Join-Path $PSScriptRoot 'AdvisorTests.cs'
$files += Join-Path $PSScriptRoot 'CompatibilityTests.cs'
$files += Join-Path $PSScriptRoot 'ProfileTests.cs'
$files += Join-Path $PSScriptRoot 'Tests.cs'

$temp = Join-Path ([System.IO.Path]::GetTempPath()) ('PulsTests-' + [Guid]::NewGuid().ToString('N'))
$exe = Join-Path $temp 'Tests.exe'
New-Item -ItemType Directory -Path $temp | Out-Null
try {
    & $compiler /nologo /langversion:5 /codepage:65001 /warnaserror+ /optimize+ /target:exe /reference:System.Management.dll /reference:System.Net.Http.dll /reference:System.Web.Extensions.dll "/reference:$windowsBase" "/out:$exe" @files
    if ($LASTEXITCODE -ne 0) { throw 'Test compilation failed.' }
    & $exe
    if ($LASTEXITCODE -ne 0) { throw 'Unit tests failed.' }
}
finally {
    if (Test-Path -LiteralPath $exe) { Remove-Item -LiteralPath $exe }
    [System.IO.Directory]::Delete($temp, $false)
}
