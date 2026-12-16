# Intune Win32 app, System context. Package these four scripts together with the
# managed Puls.exe, PulsAgent.exe and agent.json. The tray opens for the signed-in user.
# Use -Gateway plus exactly one of -Issuer / -Thumbprint to provision a generic
# package. These values are public certificate selectors, never keys or passwords.
# An enabled existing configuration wins unless -ReplaceConfiguration is supplied.
# -RequireConfigured additionally rejects a disabled effective configuration.
[CmdletBinding()]
param(
    [string]$Gateway,
    [string]$Issuer,
    [string]$Thumbprint,
    [switch]$ReplaceConfiguration,
    [switch]$RequireConfigured
)

$ErrorActionPreference = 'Stop'
$argsPresent = $PSBoundParameters.ContainsKey('Gateway') -or $PSBoundParameters.ContainsKey('Issuer') -or $PSBoundParameters.ContainsKey('Thumbprint')
$required = [bool]$RequireConfigured -or $argsPresent
if ($argsPresent) {
    if (-not $Gateway -or ((-not $Issuer) -eq (-not $Thumbprint)) -or
        ($PSBoundParameters.ContainsKey('Issuer') -and $PSBoundParameters.ContainsKey('Thumbprint')) -or
        ($Gateway + $Issuer + $Thumbprint) -match '[\x00-\x1f"]') {
        [Console]::Error.WriteLine('Use -Gateway with either -Issuer or -Thumbprint.')
        exit 1
    }
}
if ([Environment]::Is64BitOperatingSystem -and -not [Environment]::Is64BitProcess) {
    $pass = @()
    if ($argsPresent) {
        $pass += @('-Gateway', $Gateway)
        if ($Issuer) { $pass += @('-Issuer', $Issuer) } else { $pass += @('-Thumbprint', $Thumbprint) }
    }
    if ($ReplaceConfiguration) { $pass += '-ReplaceConfiguration' }
    if ($required) { $pass += '-RequireConfigured' }
    & "$env:SystemRoot\Sysnative\WindowsPowerShell\v1.0\powershell.exe" -NoLogo -NoProfile -NonInteractive -File $PSCommandPath @pass
    exit $LASTEXITCODE
}

. (Join-Path $PSScriptRoot 'IntuneCommon.ps1')
$lock = $null
$transaction = $false
$code = 1
# Intune reports only the exit code: 20 is a failure in the first phase, 28 in the last one.
$phases = 'preflight', 'package validation', 'ownership and recovery', 'configuration selection', 'staging',
    'event source', 'service activation', 'machine logon entry', 'post-install detection'
$phase = 'preflight'
try {
    $lock = Enter-PulsDeployment
    if ((Get-ItemPropertyValue -LiteralPath 'HKLM:\SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full' -Name Release) -lt 528040) {
        throw '.NET Framework 4.8 required.'
    }
    $phase = 'package validation'
    $binaries = @('Puls.exe','PulsAgent.exe')
    foreach ($name in $binaries) {
        if ((Get-PulsBinaryVersion (Join-Path $PSScriptRoot $name)) -ne $PulsMinimum) { throw 'Binary version mismatch.' }
    }
    $config = Join-Path $PSScriptRoot 'agent.json'
    $enabled = Get-PulsConfigEnabled $config
    $json = $null
    if ($argsPresent) {
        $json = ConvertTo-Json -Compress -InputObject ([ordered]@{
            enabled = $true; gateway = $Gateway; issuer = [string]$Issuer; thumbprint = [string]$Thumbprint
        })
        $enabled = Test-PulsConfigText $json
    }
    if ($ReplaceConfiguration -and -not $enabled) { throw 'A disabled template cannot replace a configured agent.' }

    $phase = 'ownership and recovery'
    $null = Initialize-PulsRoot $true
    Restore-PulsPending
    $state = Get-ItemProperty -LiteralPath $PulsKey
    $old = [string]$state.InstallDir
    $currentConfig = $PulsSavedConfig
    if ($old) {
        Assert-PulsOwnedRelease $old
        foreach ($name in $binaries) {
            $installed = Join-Path $old $name
            if ([IO.File]::Exists($installed) -and (Get-PulsBinaryVersion $installed) -gt $PulsMinimum) {
                throw 'Refusing to downgrade the installed version.'
            }
        }
        $currentConfig = Join-Path $old 'agent.json'
    }
    $live = Get-PulsRegistration $old
    $phase = 'configuration selection'
    if (-not $ReplaceConfiguration -and [IO.File]::Exists($currentConfig)) {
        $configured = Get-PulsConfigEnabled $currentConfig
        if ($configured -or -not $enabled) {
            $config = $currentConfig
            $json = $null
            $enabled = $configured
        }
    }
    if (($required -or $state.RequireConfigured -eq 1) -and -not $enabled) { throw 'Agent configuration is required.' }

    $phase = 'staging'
    $dir = Join-Path $PulsVersions ($PulsMinimum.ToString(3) + '-' + [Guid]::NewGuid().ToString('N'))
    Assert-PulsReleaseName $dir
    $null = New-Item -ItemType Directory -Path $dir
    Assert-PulsSecureDirectory $dir
    [IO.File]::WriteAllText("$dir\.managed", $PulsOwner)
    foreach ($name in $binaries) {
        $source = Join-Path $PSScriptRoot $name
        $target = Join-Path $dir $name
        Copy-PulsPayload $source $target
        if ((Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash -cne
            (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash) { throw 'Copy mismatch.' }
    }
    if ($null -ne $json) {
        [IO.File]::WriteAllText("$dir\agent.json", $json, [Text.UTF8Encoding]::new($false))
    } else {
        Copy-PulsPayload $config "$dir\agent.json"
    }
    if ((Get-PulsConfigEnabled "$dir\agent.json") -ne $enabled) { throw 'Staged configuration changed.' }

    # One durable record precedes every change to the live service and logon entry.
    # A subsequent install or uninstall restores the previous release after an interruption.
    $pending = ConvertTo-Json -Compress -InputObject ([ordered]@{
        Old = $old; Next = $dir; Service = $live.Service; Started = $live.Started
        Run = $live.Run; Event = $live.Event; Required = ($state.RequireConfigured -eq 1); StartMode = $live.StartMode
    })
    Set-ItemProperty -LiteralPath $PulsKey -Name Pending -Value $pending
    $transaction = $true
    $phase = 'event source'
    if (-not $live.Event) { [Diagnostics.EventLog]::CreateEventSource($PulsService, 'Application') }
    $phase = 'service activation'
    Set-PulsAgent $dir $true
    $phase = 'machine logon entry'
    Set-PulsRun $dir
    Set-PulsCurrent $dir $enabled
    $phase = 'post-install detection'
    if (-not (Test-PulsDeployment $required $true)) { throw 'Detection failed.' }
    Remove-ItemProperty -LiteralPath $PulsKey -Name Pending
    $transaction = $false
    $code = 0
    try { Remove-PulsOldReleases $dir } catch { Write-Output 'Previous release cleanup deferred.' }
    Write-Output 'PulsTray managed installation verified.'
    # The service already works. A tray that cannot open now opens at the next logon.
    $tray = $false
    try { $tray = Start-PulsTray $dir } catch {}
    Write-Output $(if ($tray) { 'Tray started.' } else { 'Tray starts at next logon.' })
} catch {
    $code = 20 + [Array]::IndexOf($phases, $phase)
    [Console]::Error.WriteLine("PulsTray installation failed during $phase.")
    if ($transaction) {
        try { Restore-PulsPending; Write-Output 'Previous machine registration restored.' }
        catch { [Console]::Error.WriteLine('Rollback incomplete. Recovery record kept. Retry installation.') }
    }
} finally {
    if ($lock) { $lock.ReleaseMutex(); $lock.Dispose() }
}
exit $code
