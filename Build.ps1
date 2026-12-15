param([string] $OutDir = (Join-Path $PSScriptRoot 'bin'), [switch] $Managed)
$ErrorActionPreference = 'Stop'
$framework = if ([Environment]::Is64BitOperatingSystem) { 'Framework64' } else { 'Framework' }
$runtime = Join-Path $env:WINDIR "Microsoft.NET\$framework\v4.0.30319"
$compiler = Join-Path $runtime 'csc.exe'
$wpf = Join-Path $runtime 'WPF'
$null = New-Item -ItemType Directory -Force -Path $OutDir
$out = Join-Path (Resolve-Path -LiteralPath $OutDir).Path 'Puls.exe'
$staging = Join-Path ([System.IO.Path]::GetTempPath()) ('PulsBuild-' + [Guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $staging
$iconTool = Join-Path $staging 'MakeIcon.exe'
$icon = Join-Path $staging 'Puls.ico'
$flags = '/nologo','/langversion:5','/optimize+','/warnaserror+','/codepage:65001','/platform:anycpu'
$refs = 'System.Drawing.dll','System.Windows.Forms.dll','System.Management.dll','System.Net.Http.dll','System.Xaml.dll','System.Web.Extensions.dll' |
    ForEach-Object { "/reference:$_" }
$refs += 'WindowsBase.dll','PresentationCore.dll','PresentationFramework.dll' |
    ForEach-Object { "/reference:$wpf\$_" }
if ($Managed) { $refs += '/reference:System.ServiceProcess.dll','/define:MANAGED_TRAY' }
Push-Location -LiteralPath $PSScriptRoot
try {
    & $compiler @flags /target:exe /define:ICONBUILDER /reference:System.Drawing.dll "/out:$iconTool" Icons.cs
    if ($LASTEXITCODE -ne 0) { throw 'Icon compilation failed.' }
    & $iconTool $icon
    if ($LASTEXITCODE -ne 0) { throw 'Icon generation failed.' }
    & $compiler @flags @refs /target:winexe /win32manifest:app.manifest "/win32icon:$icon" /resource:Panel.xaml,Panel.xaml "/out:$out" *.cs
    if ($LASTEXITCODE -ne 0) { throw 'Puls compilation failed.' }
    Get-Item -LiteralPath $out | Select-Object FullName,Length
}
finally {
    Pop-Location
    foreach ($item in $iconTool,$icon) {
        if (Test-Path -LiteralPath $item) { Remove-Item -LiteralPath $item }
    }
    [System.IO.Directory]::Delete($staging,$false)
}
