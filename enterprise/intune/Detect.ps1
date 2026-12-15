# Standalone Intune detection script. For a profile that must already be
# configured, set the following default to $true in the uploaded detection copy.
param([switch]$RequireConfigured = $false, [switch]$LibraryOnly)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$WarningPreference = 'SilentlyContinue'
if (-not $LibraryOnly -and [Environment]::Is64BitOperatingSystem -and -not [Environment]::Is64BitProcess) {
    try {
        $extra = @()
        if ($RequireConfigured) { $extra += '-RequireConfigured' }
        $result = & "$env:SystemRoot\Sysnative\WindowsPowerShell\v1.0\powershell.exe" -NoLogo -NoProfile -NonInteractive -File $PSCommandPath @extra 2>$null
        if ($LASTEXITCODE -eq 0 -and $result -eq 'PulsTray managed') {
            Write-Output 'PulsTray managed'
            exit 0
        }
    } catch {}
    exit 1
}

$PulsRoot = [IO.Path]::Combine([Environment]::GetFolderPath('ProgramFiles'), 'PulsTray')
$PulsVersions = [IO.Path]::Combine($PulsRoot, 'versions')
$PulsKey = 'HKLM:\SOFTWARE\PulsTray\Managed'
$PulsRun = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run'
$PulsRunName = 'PulsTrayManaged'
$PulsService = 'PulsTrayAgent'
$PulsServiceKey = "HKLM:\SYSTEM\CurrentControlSet\Services\$PulsService"
$PulsEventKey = "HKLM:\SYSTEM\CurrentControlSet\Services\EventLog\Application\$PulsService"
$PulsOwner = 'PulsTray.Intune.v1'
$PulsMinimum = [Version]'1.3.0.0'

function Assert-PulsPlainPath([string]$Path) {
    $attr = [IO.File]::GetAttributes($Path)
    if (($attr -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'Unexpected link.' }
}

function Assert-PulsReleaseName([string]$Path) {
    if ([IO.Path]::GetDirectoryName($Path) -ine $PulsVersions -or
        [IO.Path]::GetFileName($Path) -cnotmatch '\A[0-9]+\.[0-9]+\.[0-9]+-[0-9a-f]{32}\z' -or
        [IO.Path]::GetFullPath($Path) -ine $Path) { throw 'Invalid release directory.' }
}

function Get-PulsBinaryVersion([string]$Path) {
    Assert-PulsPlainPath $Path
    $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($Path)
    return [Version]::new($info.FileMajorPart, $info.FileMinorPart, $info.FileBuildPart, $info.FilePrivatePart)
}

function Get-PulsConfigEnabled([string]$Path) {
    Assert-PulsPlainPath $Path
    if ([IO.FileInfo]::new($Path).Length -gt 8192) { throw 'Oversized agent configuration.' }
    $raw = [Text.UTF8Encoding]::new($false, $true).GetString([IO.File]::ReadAllBytes($Path)).TrimStart([char]0xfeff)
    return Test-PulsConfigText $raw
}

function Test-PulsConfigText([string]$raw) {
    if ([Text.Encoding]::UTF8.GetByteCount($raw) -gt 8192) { throw 'Oversized agent configuration.' }
    # Match the four scalar fields consumed by AgentConfig.Parse. Reject duplicate
    # keys, extras, type coercion, nested objects and trailing JSON explicitly.
    $pattern = '\G[ \t\r\n]*([,{])[ \t\r\n]*"(enabled|gateway|issuer|thumbprint)"[ \t\r\n]*:[ \t\r\n]*(true|false|"(?:[^"\\\x00-\x1f]|\\(?:["\\/bfnrt]|u[0-9a-fA-F]{4}))*")'
    $field = [regex]::new($pattern, [Text.RegularExpressions.RegexOptions]::CultureInvariant, [TimeSpan]::FromMilliseconds(250))
    $keys = @{}
    $pos = 0
    foreach ($separator in @('{', ',', ',', ',')) {
        $match = $field.Match($raw, $pos)
        $key = $match.Groups[2].Value
        if (-not $match.Success -or $match.Groups[1].Value -ne $separator -or $keys.ContainsKey($key) -or
            (($key -ceq 'enabled') -eq $match.Groups[3].Value.StartsWith('"'))) { throw 'Invalid agent configuration.' }
        $keys[$key] = $true
        $pos += $match.Length
    }
    if ($raw.Substring($pos) -cnotmatch '\A[ \t\r\n]*\}[ \t\r\n]*\z') { throw 'Invalid JSON end.' }
    $cfg = ConvertFrom-Json -InputObject $raw
    $uri = $null
    if ($cfg.gateway.Length -gt 512 -or $cfg.gateway -cnotmatch '\Ahttps://(?:[a-zA-Z0-9.-]+|\[[0-9a-fA-F:]+\])(?::[0-9]{1,5})?/?\z' -or
        -not [Uri]::TryCreate($cfg.gateway, [UriKind]::Absolute, [ref]$uri) -or
        -not $uri.IsWellFormedOriginalString() -or $uri.Port -lt 1 -or $uri.AbsolutePath -ne '/' -or
        $uri.HostNameType -in @([UriHostNameType]::Basic, [UriHostNameType]::Unknown)) { throw 'Invalid gateway origin.' }
    if ($cfg.enabled -and (($cfg.issuer.Length -eq 0) -eq ($cfg.thumbprint.Length -eq 0))) { throw 'Select exactly one certificate selector.' }
    if ($cfg.thumbprint.Length -gt 0 -and $cfg.thumbprint -cnotmatch '\A[0-9a-fA-F]{40}\z') { throw 'Invalid certificate thumbprint.' }
    if ($cfg.issuer.Length -gt 0 -and ($cfg.issuer.Length -gt 1024 -or $cfg.issuer -cne $cfg.issuer.Trim() -or
        -not $cfg.issuer.Contains('=') -or $cfg.issuer -match '[\x00-\x1f]')) { throw 'Invalid issuer.' }
    return [bool]$cfg.enabled
}

function Test-PulsDeployment([bool]$NeedConfiguration, [bool]$Committing = $false) {
    $state = Get-ItemProperty -LiteralPath $PulsKey
    if ($state.Owner -cne $PulsOwner -or ($state.Pending -and -not $Committing)) { return $false }
    $dir = [string]$state.InstallDir
    Assert-PulsReleaseName $dir
    foreach ($path in @($PulsRoot, $PulsVersions, $dir, "$dir\.managed")) { Assert-PulsPlainPath $path }
    if ([IO.File]::ReadAllText("$dir\.managed") -cne $PulsOwner) { return $false }
    $tray = Get-PulsBinaryVersion "$dir\Puls.exe"
    $agent = Get-PulsBinaryVersion "$dir\PulsAgent.exe"
    if ($tray -lt $PulsMinimum -or $agent -lt $PulsMinimum -or $tray -ne $agent) { return $false }
    $enabled = Get-PulsConfigEnabled "$dir\agent.json"
    if (($NeedConfiguration -or $state.RequireConfigured -eq 1) -and -not $enabled) { return $false }
    $svc = Get-ItemProperty -LiteralPath $PulsServiceKey
    if ($svc.ImagePath -ine ('"' + $dir + '\PulsAgent.exe"') -or $svc.Start -ne 2 -or $svc.Type -ne 16 -or
        $svc.ObjectName -ine 'LocalSystem' -or -not (Test-Path -LiteralPath $PulsEventKey)) { return $false }
    if ((Get-ItemPropertyValue -LiteralPath $PulsRun -Name $PulsRunName) -ine ('"' + $dir + '\Puls.exe" --tray')) { return $false }
    $controller = Get-Service -Name $PulsService
    try { return $controller.Status -eq 'Running' }
    finally { $controller.Dispose() }
}

if ($LibraryOnly) { return }
try {
    if (Test-PulsDeployment ([bool]$RequireConfigured)) {
        Write-Output 'PulsTray managed'
        exit 0
    }
} catch {}
exit 1
