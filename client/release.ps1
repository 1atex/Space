# Windows PowerShell 5.1+ or PowerShell 7 on Windows. Do not copy the publisher directory to the server.
[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$DefaultServer,
    [string]$OutputDirectory = 'release',
    [string]$Installer,
    [switch]$InitializeKey,
    [switch]$Official,
    [switch]$KeyOnly,
    [string]$SigningThumbprint,
    [string]$TimestampServer
)
$ErrorActionPreference='Stop'
Add-Type -AssemblyName System.Security
$server=$DefaultServer.Trim().ToLowerInvariant() -replace ':443$',''
if($server.Length -gt 259 -or $server -cnotmatch '^(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z0-9-]{1,63}(?::[0-9]{1,5})?$'){
    throw 'Use a server DNS name, without https:// or a path.'
}
$root=Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) ('SpacePublisher\'+$server.Replace(':','_'))
$key=Join-Path $root 'release.dpapi'
$pub=Join-Path $root 'public.xml'
$scope=[Security.Cryptography.DataProtectionScope]::CurrentUser
$utf8=New-Object Text.UTF8Encoding($false)
$parameters=[Security.Cryptography.CspParameters]::new(24)
$parameters.Flags=[Security.Cryptography.CspProviderFlags]::CreateEphemeralKey
$rsa=[Security.Cryptography.RSACryptoServiceProvider]::new(3072,$parameters)
$rsa.PersistKeyInCsp=$false
$raw=$null
try {
    if($InitializeKey) {
        if([IO.File]::Exists($key) -or [IO.File]::Exists($pub)){ throw 'Publisher already initialized. Omit -InitializeKey.' }
        [void][IO.Directory]::CreateDirectory($root)
        $raw=$rsa.ExportCspBlob($true)
        $encrypted=[Security.Cryptography.ProtectedData]::Protect($raw,$null,$scope)
        $file=[IO.File]::Open($key,'CreateNew','Write','None')
        try { $file.Write($encrypted,0,$encrypted.Length); $file.Flush($true) } finally { $file.Dispose() }
        [IO.File]::WriteAllText($pub,$rsa.ToXmlString($false),$utf8)
    } else {
        if(![IO.File]::Exists($key)){throw 'Missing publisher. For the first release use -InitializeKey. Never replace an existing release key.'}
        $raw=[Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($key),$null,$scope)
        $rsa.ImportCspBlob($raw)
    }
    if ($rsa.KeySize -lt 3072 -or [IO.File]::ReadAllText($pub) -cne $rsa.ToXmlString($false)){throw 'Publisher public key mismatch.'}
    if ($KeyOnly){Write-Output 'Publisher key ready.';return}
    $dir=$ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
    if ($dir.TrimEnd('\') -ieq $root.TrimEnd('\')){throw 'Separate the key and release directories.'}
    [void][IO.Directory]::CreateDirectory($dir)
    $exe=Join-Path $dir 'Space.exe'
    $manifest=Join-Path $dir 'update.json'
    if ([IO.File]::Exists($exe) -or [IO.File]::Exists($manifest)) { throw 'Build each release into a new directory.' }
    & (Join-Path $PSScriptRoot 'build.ps1') -DefaultServer $server -Installer $Installer -Output $exe -UpdatePublicKey $pub -Official:$Official -SigningThumbprint $SigningThumbprint -TimestampServer $TimestampServer |Out-Null
    $identity=[Reflection.AssemblyName]::GetAssemblyName($exe)
    if ($identity.Name -cne 'Space' -or $identity.Version.Revision -ne 0) {throw 'Expected Space major.minor.patch.0'}
    $version=$identity.Version.ToString(3)
    $size=[IO.FileInfo]::new($exe).Length
    $hash=(Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant()
    $payload=$utf8.GetBytes(("SpaceDrive/update/v1","$version","$size","$hash","" -join [char]10))
    $signature=$rsa.SignData($payload,'SHA256')
    if(!$rsa.VerifyData($payload,'SHA256',$signature)){throw 'Signature check failed'}
    $json=[ordered]@{version=$version;size=$size;sha256=$hash;signature=[Convert]::ToBase64String($signature)}|ConvertTo-Json -Compress
    [IO.File]::WriteAllText($manifest,$json,$utf8)
    [pscustomobject]@{Version=$version;Size=$size;SHA256=$hash;Directory=$dir}
} finally {
    if($raw){[Array]::Clear($raw,0,$raw.Length)}
    $rsa.Dispose()
}
