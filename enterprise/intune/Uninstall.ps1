# Intune System context. User profiles and certificate stores are never opened.
# Preserve the effective machine configuration for reinstallation.
$ErrorActionPreference = 'Stop'
if ([Environment]::Is64BitOperatingSystem -and -not [Environment]::Is64BitProcess) {
    & "$env:SystemRoot\Sysnative\WindowsPowerShell\v1.0\powershell.exe" -NoLogo -NoProfile -NonInteractive -File $PSCommandPath
    exit $LASTEXITCODE
}
. (Join-Path $PSScriptRoot 'IntuneCommon.ps1')
$lock = $null
$code = 1
$phase = 'ownership verification'
try {
    $lock = Enter-PulsDeployment
    if (Initialize-PulsRoot $false) {
        Restore-PulsPending
        $state = Get-ItemProperty -LiteralPath $PulsKey
        $dir = [string]$state.InstallDir
        if ($dir) { Assert-PulsOwnedRelease $dir }
        $live = Get-PulsRegistration $dir
        $phase = 'machine configuration backup'
        if ($dir -and [IO.File]::Exists("$dir\agent.json")) {
            $saved = [IO.File]::Exists($PulsSavedConfig)
            if ($saved) { Assert-PulsPlainPath $PulsSavedConfig }
            $temp = Join-Path $PulsRoot ('agent-' + [Guid]::NewGuid().ToString('N') + '.tmp')
            Copy-PulsPayload "$dir\agent.json" $temp
            if ($saved) {
                $archive = Join-Path $PulsRoot ('agent.saved-' + [Guid]::NewGuid().ToString('N') + '.json')
                [IO.File]::Replace($temp, $PulsSavedConfig, $archive)
            } else { [IO.File]::Move($temp, $PulsSavedConfig) }
        }
        $phase = 'removing machine registration'
        if ($live.Run) { Set-PulsRun '' }
        if ($live.Service) { Remove-PulsAgent }
        if ($live.Event) { [Diagnostics.EventLog]::DeleteEventSource($PulsService) }
        Set-PulsCurrent '' $false
        $phase = 'removing managed release files'
        Remove-PulsOldReleases ''
        if ([IO.Directory]::Exists($PulsVersions) -and [IO.Directory]::GetFileSystemEntries($PulsVersions).Length -eq 0) {
            [IO.Directory]::Delete($PulsVersions, $false)
        }
        # Delete only the three values that this installer owns.
        foreach ($name in 'InstallDir','RequireConfigured','Owner') {
            Remove-ItemProperty -LiteralPath $PulsKey -Name $name
        }
        $key = Get-Item -LiteralPath $PulsKey
        try { $empty = ($key.ValueCount -eq 0 -and $key.SubKeyCount -eq 0) } finally { $key.Dispose() }
        if ($empty) { [Microsoft.Win32.Registry]::LocalMachine.DeleteSubKey('SOFTWARE\PulsTray\Managed', $false) }
    }
    $code = 0
    if ($PulsReboot) { $code = 3010 }
    Write-Output 'PulsTray managed registration removed. Existing user sessions were left alone.'
} catch {
    [Console]::Error.WriteLine("PulsTray removal failed during $phase. No user process was terminated.")
} finally {
    if ($lock) { $lock.ReleaseMutex(); $lock.Dispose() }
}
exit $code
