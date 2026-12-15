#requires -Version 5.1
# Local, offline generator. Takes no passwords, push tokens or private keys.
[CmdletBinding(DefaultParameterSetName='Pilot')]
param(
    [Parameter(Mandatory, ParameterSetName='Pilot')][Guid]$DeviceId,
    [Parameter(Mandatory, ParameterSetName='Fleet')][string]$Inventory,
    [Parameter(Mandatory)][string]$Issuer,
    [string]$OutDir=(Join-Path $PSScriptRoot 'generated')
)
$ErrorActionPreference='Stop'
$org=Get-Content -LiteralPath (Join-Path $PSScriptRoot 'organization\organization.json') -Raw -Encoding UTF8 | ConvertFrom-Json
foreach($origin in $org.gateway, $org.kumaOrigin){
    if($origin -cnotmatch '\Ahttps://[a-zA-Z0-9.-]+(:[0-9]{1,5})?\z' -or
       ![Uri]::IsWellFormedUriString($origin,[UriKind]::Absolute) -or ([Uri]$origin).Port -le 0){
        throw 'Expected an HTTPS origin without a trailing slash.'
    }
}
if ($Issuer -ne $Issuer.Trim() -or !$Issuer.Contains('=') -or $Issuer.Length -gt 1024 -or
    $Issuer -match '[\x00-\x1f"%]' -or $Issuer.EndsWith('\')) {throw 'Expected the exact public X.500 issuer DN, without quotes or control characters.'}
$rows = if($PSCmdlet.ParameterSetName -eq 'Pilot'){
   [pscustomobject]@{Name=$org.pilot;EntraDeviceId=$DeviceId.ToString('D')}
} else { Import-Csv -LiteralPath $Inventory -Encoding UTF8 }
if(!@($rows).Count){throw 'Empty inventory'}
$ids=@{}
$names=@{}
$routes=New-Object 'System.Collections.Generic.List[object]'
$monitors=New-Object 'System.Collections.Generic.List[object]'
foreach($row in $rows){
    $label=[string]$row.Name
    if($label -cnotmatch '\A[A-Za-z0-9][A-Za-z0-9_-]{0,47}\z'){throw 'Use anonymous asset labels, for example Pilot-01.'}
    $uid=[Guid]::Empty
    if(![guid]::TryParseExact([string]$row.EntraDeviceId,'D',[ref]$uid) -or $uid -eq [Guid]::Empty){
        throw 'Replace each placeholder with a valid Microsoft Entra device ID.'
    }
    $id=$uid.ToString('D')
    $reference='PULS_'+$label.ToUpperInvariant().Replace('-','_')+'_TOKEN'
    if($ids.ContainsKey($id) -or $names.ContainsKey($reference)){throw 'Duplicate device or secret reference.'}
    $ids[$id]=$true
    $names[$reference]=$true
    $routes.Add([ordered]@{id=$id;tokenFile=($org.tokenDirectory+'/'+$reference)})
    $monitors.Add([ordered]@{name=($org.monitorPrefix+$label);type='push';pushToken=('$'+'{'+$reference+'}');interval=[int]$org.interval;maxretries=0;active=$true})
}
$gateway=[ordered]@{listen=$org.listen;kumaOrigin=$org.kumaOrigin;certificateFile=$org.certificateFile;privateKeyFile=$org.privateKeyFile;clientCaFile=$org.clientCaFile;devices=$routes.ToArray()}
$hostCommand='powershell.exe -NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File .\'
$install=$hostCommand+'Install.ps1 -Gateway "'+$org.gateway+'" -Issuer "'+$Issuer+'"'
$remove=$hostCommand+'Uninstall.ps1'
if($install.Length -gt 1024){throw 'Install command exceeds 1024 characters.'}
$detect=[IO.File]::ReadAllText((Join-Path $PSScriptRoot 'Intune\Detect-Configured.ps1'))
$point='    $svc = Get-ItemProperty -LiteralPath $PulsServiceKey'
if(!$detect.Contains($point)){throw 'Unexpected detection template.'}
$extra=@'
    $actual = [IO.File]::ReadAllText((Join-Path $dir 'agent.json')) | ConvertFrom-Json
    if ($actual.gateway.TrimEnd('/') -cne '__GATEWAY__' -or $actual.issuer -cne '__ISSUER__' -or $actual.thumbprint -ne '') { return $false }
'@
$extra=$extra.Replace('__GATEWAY__',$org.gateway).Replace('__ISSUER__',$Issuer.Replace("'","''"))
$detect=$detect.Replace($point,($extra+[Environment]::NewLine+$point))
$errors=$null
[void][Management.Automation.Language.Parser]::ParseInput($detect,[ref]$null,[ref]$errors)
if ($errors) {throw 'Generated detection script cannot be parsed.'}
if (Test-Path -LiteralPath $OutDir){throw 'Choose a new -OutDir to avoid overwriting deployment data.'}
$dst=(New-Item -ItemType Directory -Path $OutDir).FullName
$utf8=[Text.UTF8Encoding]::new($false)
[IO.File]::WriteAllText("$dst\gateway.json",(ConvertTo-Json -InputObject $gateway -Depth 6),$utf8)
[IO.File]::WriteAllText("$dst\monitors.additions.json",(ConvertTo-Json -InputObject $monitors.ToArray() -Depth 5),$utf8)
[IO.File]::WriteAllText("$dst\Install-command.txt",$install,$utf8)
[IO.File]::WriteAllText("$dst\Uninstall-command.txt",$remove,$utf8)
[IO.File]::WriteAllText("$dst\Detect-Organization.ps1",$detect,[Text.UTF8Encoding]::new($true))
Write-Output ("Generated "+$routes.Count+" route(s). No secrets, network calls or tenant changes.")
