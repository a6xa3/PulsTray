#requires -Version 5.1
# Starts a stand-in Puls.exe through the installer's Start-PulsTray and checks session, rights, arguments and cleanup.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '..\intune\IntuneCommon.ps1')
$dir = Join-Path $env:PUBLIC ('PulsTrayStart-' + [Guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $dir
try {
    Add-Type -OutputAssembly "$dir\Puls.exe" -OutputType ConsoleApplication -TypeDefinition '
        public static class Probe { public static void Main(string[] args) {
            var me = System.Security.Principal.WindowsIdentity.GetCurrent();
            System.IO.File.WriteAllText(System.AppDomain.CurrentDomain.BaseDirectory + "seen.txt", string.Join(" ", args) + "|" +
                System.Diagnostics.Process.GetCurrentProcess().SessionId + "|" +
                new System.Security.Principal.WindowsPrincipal(me).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator));
            System.Threading.Thread.Sleep(15000); } }'
    if (-not (Start-PulsTray $dir)) { throw 'The tray did not start. Sign in to Windows before running this check.' }
    $process = Get-CimInstance Win32_Process -Filter "Name='Puls.exe'" | Where-Object ExecutablePath -ieq "$dir\Puls.exe"
    if (-not $process) { throw 'Deleting the task stopped the tray.' }
    for ($i = 0; $i -lt 10 -and -not (Test-Path "$dir\seen.txt"); $i++) { Start-Sleep -Milliseconds 300 }
    $seen = [IO.File]::ReadAllText("$dir\seen.txt").Split('|')
    if ($seen[0] -cne '--tray' -or $seen[1] -eq '0' -or $seen[2] -ne 'False') { throw "Unexpected start: $($seen -join '|')" }
    if (Get-ScheduledTask -TaskName 'PulsTray start *' -ErrorAction SilentlyContinue) { throw 'The task was left behind.' }
    Write-Output "PASS: tray start, session $($seen[1])"
} finally {
    Get-CimInstance Win32_Process -Filter "Name='Puls.exe'" | Where-Object ExecutablePath -ieq "$dir\Puls.exe" | ForEach-Object { Stop-Process -Id $_.ProcessId -Force }
    Start-Sleep -Milliseconds 500
    Remove-Item -LiteralPath $dir -Recurse -Force
}
