param(
    [Parameter(Mandatory=$true)][string]$Executable,
    [Parameter(Mandatory=$true)][string]$KeyName
)
$ErrorActionPreference='Stop'
$file = Get-Item -LiteralPath $Executable
if ($file.Name -cne 'Puls.exe' -or $file.Length -le 0 -or $file.Length -gt 8MB) { throw 'Expected a built Puls.exe.' }
$v = [Version]::Parse($file.VersionInfo.FileVersion)
if ($v.Revision -ne 0 -or $v.Build -lt 0) { throw 'Expected a stable three-component version and revision 0.' }
$hash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
$ascii = [Text.Encoding]::ASCII
$line = "$hash  Puls.exe" + [char]10
$manifest = $ascii.GetBytes('PulsTray v' + $v.ToString(3) + [char]10 + $line)
$public = [IO.File]::ReadAllText((Join-Path $PSScriptRoot '..\SigningKey.cs'))
$expected = [regex]::Match($public, 'PublicBlob\s*=\s*"([A-Za-z0-9+/=]+)"').Groups[1].Value
$key = [Security.Cryptography.CngKey]::Open($KeyName)
try {
    $export = $key.Export([Security.Cryptography.CngKeyBlobFormat]::EccPublicBlob)
    if ([Convert]::ToBase64String($export) -cne $expected) { throw 'The verification key differs.' }
    $ec = [Security.Cryptography.ECDsaCng]::new($key)
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        $digest = $sha.ComputeHash($manifest)
        $signature = $ec.SignHash($digest)
        if ($signature.Length -ne 64 -or !$ec.VerifyHash($digest,$signature)) { throw 'Self-check failed.' }
    } finally { $sha.Dispose(); $ec.Dispose() }
} finally { $key.Dispose() }
[IO.File]::WriteAllBytes((Join-Path $file.DirectoryName 'Puls-update.txt'), $manifest)
[IO.File]::WriteAllBytes((Join-Path $file.DirectoryName 'Puls-update.sig'), $signature)
[IO.File]::WriteAllText((Join-Path $file.DirectoryName 'SHA256SUMS.txt'), $line, $ascii)
"Signed and verified v$($v.ToString(3)). SHA256 $hash"
