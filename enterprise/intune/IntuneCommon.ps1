# Windows PowerShell 5.1. Called only from the managed package under SYSTEM.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Detect.ps1') -LibraryOnly
$PulsSavedConfig = "$PulsRoot\agent.saved.json"
$PulsMarker = "$PulsRoot\.intune-managed"
$PulsReboot = $false

function Assert-PulsSecureDirectory([string]$Path) {
    Assert-PulsPlainPath $Path
    $acl = Get-Acl -LiteralPath $Path
    $trusted = @('S-1-5-18', 'S-1-5-32-544', 'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464')
    if ($acl.AreAccessRulesProtected -or $acl.GetOwner([Security.Principal.SecurityIdentifier]).Value -notin $trusted) {
        throw 'Program Files inheritance or ownership is unsafe.'
    }
    $write = [Security.AccessControl.FileSystemRights]'Write,Delete,DeleteSubdirectoriesAndFiles,ChangePermissions,TakeOwnership'
    foreach ($rule in $acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])) {
        if ($rule.AccessControlType -eq 'Allow' -and ([int]$rule.FileSystemRights -band ([int]$write -bor 0x50000000)) -ne 0 -and
            $rule.IdentityReference.Value -notin $trusted -and $rule.IdentityReference.Value -ne 'S-1-3-0') {
            throw 'Unexpected write access to the installation directory.'
        }
    }
}

function Copy-PulsPayload([string]$Source, [string]$Destination) {
    # Create a new default stream under Program Files. Never import custom ACLs,
    # read-only attributes or alternate streams from the staging directory.
    Assert-PulsPlainPath $Source
    $src = [IO.File]::OpenRead($Source)
    try {
        $dst = [IO.File]::Open($Destination, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
        try { $src.CopyTo($dst); $dst.Flush($true) } finally { $dst.Dispose() }
    } finally { $src.Dispose() }
}

function Enter-PulsDeployment {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    if (-not ([Security.Principal.WindowsPrincipal]::new($identity)).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Administrator or SYSTEM context required.'
    }
    $lock = [Threading.Mutex]::new($false, 'Global\PulsTray.ManagedDeployment.v1')
    try { $held = $lock.WaitOne([TimeSpan]::FromSeconds(30)) }
    catch [Threading.AbandonedMutexException] { $held = $true }
    if (-not $held) { $lock.Dispose(); throw 'Deployment already in progress.' }
    return $lock
}

function Initialize-PulsRoot([bool]$Create) {
    if (-not [IO.Path]::IsPathRooted($PulsRoot)) { throw 'No Program Files directory.' }
    if (Test-Path -LiteralPath $PulsKey) {
        if ((Get-ItemPropertyValue -LiteralPath $PulsKey -Name Owner) -cne $PulsOwner) {
            throw 'Machine registration belongs to another installation.'
        }
    } elseif (-not $Create) { return $false }
    if (-not [IO.Directory]::Exists($PulsRoot)) {
        if (-not $Create) { throw 'Installation directory missing.' }
        $null = [IO.Directory]::CreateDirectory($PulsRoot)
    }
    Assert-PulsSecureDirectory $PulsRoot
    if ([IO.File]::Exists($PulsMarker)) {
        Assert-PulsPlainPath $PulsMarker
        if ([IO.File]::ReadAllText($PulsMarker) -cne $PulsOwner) { throw 'Unknown product marker.' }
    } elseif ($Create -and [IO.Directory]::GetFileSystemEntries($PulsRoot).Length -eq 0) {
        [IO.File]::WriteAllText($PulsMarker, $PulsOwner)
    } else { throw 'Refusing to adopt an existing installation.' }
    if ($Create) { $null = [IO.Directory]::CreateDirectory($PulsVersions) }
    if ([IO.Directory]::Exists($PulsVersions)) { Assert-PulsSecureDirectory $PulsVersions }
    if (-not (Test-Path -LiteralPath $PulsKey)) {
        $key = [Microsoft.Win32.Registry]::LocalMachine.CreateSubKey('SOFTWARE\PulsTray\Managed')
        try { $key.SetValue('Owner', $PulsOwner) } finally { $key.Dispose() }
    }
    return $true
}

function Assert-PulsOwnedRelease([string]$Path) {
    Assert-PulsReleaseName $Path
    Assert-PulsSecureDirectory $Path
    Assert-PulsPlainPath "$Path\.managed"
    if ([IO.File]::ReadAllText("$Path\.managed") -cne $PulsOwner) { throw 'Unknown release marker.' }
    foreach ($name in 'PulsAgent.exe','Puls.exe','agent.json') {
        $file = [IO.Path]::Combine($Path, $name)
        if (Test-Path -LiteralPath $file) { Assert-PulsPlainPath $file }
    }
}

function Get-PulsRegistration([string]$First, [string]$Second = '') {
    $allowed = @($First, $Second) | Where-Object { $_ -ne '' }
    $run = [Microsoft.Win32.Registry]::GetValue('HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Run', $PulsRunName, $null)
    $service = Test-Path -LiteralPath $PulsServiceKey
    $started = $false
    $startMode = 2
    $image = ''
    if ($null -ne $run -and $run -notin @($allowed | ForEach-Object { '"' + $_ + '\Puls.exe" --tray' })) {
        throw 'The startup entry is not ours.'
    }
    if ($service) {
        $registration = Get-ItemProperty -LiteralPath $PulsServiceKey
        $image = $registration.ImagePath
        if ($registration.ObjectName -ine 'LocalSystem' -or $registration.Type -ne 16 -or
            $registration.Start -notin @(2,3,4) -or
            $image -notin @($allowed | ForEach-Object { '"' + $_ + '\PulsAgent.exe"' })) {
            throw 'The Windows service is not ours.'
        }
        $startMode = $registration.Start
        $control = Get-Service -Name $PulsService
        try { $started = $control.Status -notin @('Stopped','StopPending') }
        finally { $control.Dispose() }
    }
    $event = [Diagnostics.EventLog]::SourceExists($PulsService)
    if ($event -and (-not $allowed -or -not (Test-Path -LiteralPath $PulsEventKey))) {
        throw 'The event source is not ours.'
    }
    return [PSCustomObject]@{ Run = ($null -ne $run); Service = $service; Event = $event; Started = $started; StartMode = $startMode }
}

function Set-PulsRun([string]$Path) {
    if ($Path) {
        if (-not (Test-Path -LiteralPath $PulsRun)) { $null = New-Item -Path $PulsRun -Force }
        $null = New-ItemProperty -LiteralPath $PulsRun -Name $PulsRunName -PropertyType String -Value ('"' + $Path + '\Puls.exe" --tray') -Force
    } elseif ($null -ne [Microsoft.Win32.Registry]::GetValue('HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Run', $PulsRunName, $null)) {
        Remove-ItemProperty -LiteralPath $PulsRun -Name $PulsRunName
    }
}

function Start-PulsTray([string]$Path) {
    # SYSTEM has no desktop: a one-time task opens the tray in the signed-in user's session with normal rights.
    $name = 'PulsTray start ' + [Guid]::NewGuid().ToString('N')
    $null = Register-ScheduledTask -TaskName $name `
        -Action (New-ScheduledTaskAction -Execute "$Path\Puls.exe" -Argument '--tray') `
        -Principal (New-ScheduledTaskPrincipal -GroupId 'S-1-5-32-545' -RunLevel Limited) `
        -Settings (New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -Priority 5)
    try {
        Start-ScheduledTask -TaskName $name
        # Deleting the task keeps a started tray running. Without a signed-in user it never starts.
        for ($i = 0; $i -lt 20; $i++) {
            if (Get-CimInstance Win32_Process -Filter "Name='Puls.exe'" | Where-Object ExecutablePath -ieq "$Path\Puls.exe") { return $true }
            Start-Sleep -Milliseconds 500
        }
        return $false
    } finally { Unregister-ScheduledTask -TaskName $name -Confirm:$false }
}

function Invoke-PulsSc {
    $null = & "$env:SystemRoot\System32\sc.exe" @args
    if ($LASTEXITCODE -ne 0) { throw 'Windows service configuration failed.' }
}

function Stop-PulsAgent {
    $control = Get-Service -Name $PulsService
    try {
        if ($control.Status -notin @('Stopped','StopPending')) {
            # sc stop fails on active dependents instead of stopping those services.
            Invoke-PulsSc stop $PulsService
        }
        $control.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(40))
    } finally { $control.Dispose() }
}

function Remove-PulsAgent {
    Stop-PulsAgent
    Invoke-PulsSc delete $PulsService
    for ($i = 0; $i -lt 100; $i++) {
        if (-not (Test-Path -LiteralPath $PulsServiceKey)) { return }
        Start-Sleep -Milliseconds 100
    }
    throw 'Service deletion is still pending.'
}

function Set-PulsAgent([string]$Path, [bool]$Start) {
    Assert-PulsOwnedRelease $Path
    $binary = '"' + $Path + '\PulsAgent.exe"'
    if (Test-Path -LiteralPath $PulsServiceKey) {
        Stop-PulsAgent
        # A typed WMI argument preserves the quotes around paths with spaces on PS 5.1.
        $service = Get-CimInstance -ClassName Win32_Service -Filter "Name='PulsTrayAgent'"
        $result = Invoke-CimMethod -InputObject $service -MethodName Change -Arguments @{
            PathName = $binary; StartMode = 'Automatic'
        }
        if ($result.ReturnValue -ne 0) { throw 'Could not change service path.' }
    } else {
        # New-Service defaults to the built-in LocalSystem account. No interactive service.
        $created = New-Service -Name $PulsService -BinaryPathName $binary -StartupType Automatic -DisplayName 'PulsTray Agent'
        $created.Dispose()
    }
    Invoke-PulsSc failure $PulsService 'reset=' '86400' 'actions=' 'restart/10000/restart/30000/restart/60000'
    if ($Start) {
        $control = Get-Service -Name $PulsService
        try {
            $control.Start()
            $control.WaitForStatus('Running', [TimeSpan]::FromSeconds(40))
            Start-Sleep -Seconds 2
            $control.Refresh()
            if ($control.Status -ne 'Running') { throw 'Agent did not remain running.' }
        } finally { $control.Dispose() }
    }
}

function Set-PulsCurrent([string]$Path, [bool]$Require) {
    Set-ItemProperty -LiteralPath $PulsKey -Name InstallDir -Value $Path
    $null = New-ItemProperty -LiteralPath $PulsKey -Name RequireConfigured -PropertyType DWord -Value ([int]$Require) -Force
}

function Restore-PulsPending {
    $state = Get-ItemProperty -LiteralPath $PulsKey
    if (-not $state.Pending) { return }
    $change = ConvertFrom-Json -InputObject $state.Pending
    Assert-PulsReleaseName $change.Next
    if ($change.Old) { Assert-PulsOwnedRelease $change.Old }
    if ([string]$state.InstallDir -notin @([string]$change.Old, [string]$change.Next)) { throw 'Unknown transaction.' }
    $live = Get-PulsRegistration $change.Old $change.Next
    if ($change.Run) { Set-PulsRun $change.Old } else { Set-PulsRun '' }
    if ($change.Service) {
        if (-not $change.Old) { throw 'Missing rollback version.' }
        Set-PulsAgent $change.Old $change.Started
        if ($change.StartMode -eq 3) { Set-Service -Name $PulsService -StartupType Manual }
        if ($change.StartMode -eq 4) { Set-Service -Name $PulsService -StartupType Disabled }
    } elseif ($live.Service) { Remove-PulsAgent }
    if (-not $change.Event -and $live.Event) { [Diagnostics.EventLog]::DeleteEventSource($PulsService) }
    Set-PulsCurrent $change.Old $change.Required
    Remove-ItemProperty -LiteralPath $PulsKey -Name Pending
}

function Remove-PulsOldReleases([string]$Active) {
    if (-not [IO.Directory]::Exists($PulsVersions)) { return }
    Assert-PulsSecureDirectory $PulsVersions
    foreach ($dir in [IO.Directory]::GetDirectories($PulsVersions)) {
        if ($dir -ieq $Active) { continue }
        try { Assert-PulsOwnedRelease $dir } catch { continue }
        $file = [IO.Path]::Combine($dir, 'Puls.exe')
        try { [IO.File]::Delete($file) }
        catch {
            # During an upgrade, leave the entire locked side-by-side release alone.
            # On uninstall only the exact old tray image is queued for removal at reboot.
            if ($Active) { continue }
            if (-not ('PulsTray.DeferredFile' -as [type])) {
                Add-Type -Namespace PulsTray -Name DeferredFile -MemberDefinition '
                    [System.Runtime.InteropServices.DllImport("kernel32.dll",CharSet=System.Runtime.InteropServices.CharSet.Unicode,SetLastError=true)]
                    public static extern bool MoveFileEx(string from, System.IntPtr to, int flags);'
            }
            if (-not [PulsTray.DeferredFile]::MoveFileEx($file, [IntPtr]::Zero, 4)) { throw 'Cannot defer removal of the tray image.' }
            $script:PulsReboot = $true
        }
        foreach ($name in 'PulsAgent.exe','agent.json','.managed') {
            [IO.File]::Delete([IO.Path]::Combine($dir, $name))
        }
        if ([IO.Directory]::GetFileSystemEntries($dir).Length -eq 0) { [IO.Directory]::Delete($dir, $false) }
    }
}
