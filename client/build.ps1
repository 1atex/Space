param([string]$DefaultServer,[string]$Output='Space.exe',[string]$Installer,[string]$UpdatePublicKey,[switch]$AppOnly,[switch]$Official,
    [string]$SigningThumbprint,[string]$TimestampServer)
if($Official -and (!$DefaultServer -or !$UpdatePublicKey -or $AppOnly)){throw 'An official drive build requires a publisher and its update key.'}
$ErrorActionPreference='Stop'
if ($SigningThumbprint -or $TimestampServer) {
    if ($SigningThumbprint -notmatch '^[A-Fa-f0-9]{40}$' -or $TimestampServer -notmatch '^https?://\S+$') {
        throw 'Specify a certificate thumbprint and the timestamp server URL together.'
    }
    $cert=Get-Item -LiteralPath "Cert:\CurrentUser\My\$SigningThumbprint"
    if (!$cert.HasPrivateKey -or $cert.Subject -eq $cert.Issuer -or !$cert.Verify()) {
        throw 'Expected a trusted publisher certificate with a private key.'
    }
}
function Set-VeldiskSignature([string]$File) {
    if (!$SigningThumbprint) {return}
    $null=Set-AuthenticodeSignature -LiteralPath $File -Certificate $cert -TimestampServer $TimestampServer -HashAlgorithm SHA256
    $check=Get-AuthenticodeSignature -LiteralPath $File
    if ($check.Status -ne 'Valid' -or !$check.TimeStamperCertificate -or $check.SignerCertificate.Thumbprint -ne $SigningThumbprint) {
        throw "Signature or timestamp verification failed for $File."
    }
}
$Output=$ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
$ref=Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'WinFsp\bin\winfsp-msil.dll'
$compiler="$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (!(Test-Path -LiteralPath $ref)) {throw 'Install WinFsp 2.2 before compiling.'}
if(!$AppOnly -and !$Installer){
    $Installer=Join-Path $PSScriptRoot 'winfsp-2.2.26323.msi'
    if(!(Test-Path -LiteralPath $Installer)){
        Invoke-WebRequest -UseBasicParsing -Uri https://github.com/winfsp/winfsp/releases/download/v2.2/winfsp-2.2.26323.msi -OutFile $Installer
    }
}
if(!$AppOnly){
    $Installer=(Resolve-Path -LiteralPath $Installer).Path
    if((Get-FileHash $Installer).Hash -ne '36ce01f9eedbbe6842b7fb4bedc79d7d4f71983e8aceb6877b46a07b331c7e19' -or
       (Get-AuthenticodeSignature $Installer).Status -ne 'Valid'){throw 'Invalid WinFsp installer.'}
}
$build=@('/nologo','/target:winexe','/optimize+','/platform:x86','/codepage:65001',"/out:$Output","/r:$ref",'/r:System.Web.Extensions.dll','/r:System.Security.dll','/r:System.Xml.dll','/r:System.IO.Compression.dll','/r:System.IO.Compression.FileSystem.dll','/r:System.Drawing.dll','/r:System.Windows.Forms.dll','/r:Microsoft.CSharp.dll',"/win32manifest:$PSScriptRoot\app.manifest","/win32icon:$PSScriptRoot\space.ico")
$file=$null
$native=Join-Path (Split-Path -Parent $Output) ([IO.Path]::GetRandomFileName()+'.dll')
$sdk=Join-Path ([IO.Path]::GetTempPath()) ('veldisk-webview-'+[guid]::NewGuid().ToString('N'))
try {
    [void](New-Item -ItemType Directory -Path $sdk)
    & (Join-Path $PSScriptRoot 'desktop\sdk.ps1') -Destination $sdk
    & $compiler /nologo /target:library /platform:x86 /optimize+ /codepage:65001 "/out:$sdk\Veldisk.Desktop.dll" /r:System.Windows.Forms.dll /r:System.Drawing.dll "/r:$sdk\Microsoft.Web.WebView2.Core.dll" "/r:$sdk\Microsoft.Web.WebView2.WinForms.dll" "$PSScriptRoot\desktop\Window.cs"
    if($LASTEXITCODE){throw 'Desktop build failed.'}
    Set-VeldiskSignature "$sdk\Veldisk.Desktop.dll"
    $build+='/define:DESKTOP_HOST'
    foreach($part in 'Veldisk.Desktop.dll','Microsoft.Web.WebView2.Core.dll','Microsoft.Web.WebView2.WinForms.dll','WebView2Loader.dll','LICENSE.txt','NOTICE.txt'){
        $build+="/resource:$sdk\$part,desktop.$part"
    }
    if($AppOnly){
        $build+='/define:APP_ONLY'
    }else{
        & (Join-Path $PSScriptRoot 'explorer.ps1') -Destination $native
        Set-VeldiskSignature $native
        $build+="/resource:$native,explorer-x64.dll"
        $build+="/resource:$Installer,winfsp.msi"
    }
    if($DefaultServer){
        $name=$DefaultServer.Trim().ToLowerInvariant() -replace ':443$',''
        $origin=$null
        if($name.Length -gt 259 -or $name -cnotmatch '\A(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z0-9-]{1,63}(?::[0-9]{1,5})?\z' -or
            ![Uri]::TryCreate("https://$name/",[UriKind]::Absolute,[ref]$origin) -or
            $origin.HostNameType -ne [UriHostNameType]::Dns -or $origin.Authority -ne $name -or $origin.Port -lt 1){
            throw 'DefaultServer must be a DNS name, optionally followed by a port.'
        }
        $file=Join-Path (Split-Path -Parent $Output) ([IO.Path]::GetRandomFileName())
        [IO.File]::WriteAllText($file,$name,[Text.UTF8Encoding]::new($false))
        $resource=if($Official){'official-server.txt'}else{'default-server.txt'}
        $build+="/resource:$file,$resource"
    }
    if ($UpdatePublicKey) {
        $pub=(Resolve-Path -LiteralPath $UpdatePublicKey).Path
        $public=[IO.File]::ReadAllText($pub).Trim()
        if ($public -cnotmatch '^<RSAKeyValue><Modulus>[a-zA-Z0-9+/=]+</Modulus><Exponent>[a-zA-Z0-9+/=]+</Exponent></RSAKeyValue>$') {throw 'Expected only a public RSA key.'}
        $build+="/resource:$pub,update-key.xml"
    }
    $build+=(Get-ChildItem -LiteralPath $PSScriptRoot -Filter '*.cs').FullName
    & $compiler @build
    if($LASTEXITCODE){throw 'Build failed.'}
} finally {
    if((Test-Path -LiteralPath $sdk) -and (Resolve-Path -LiteralPath $sdk).Path -eq [IO.Path]::GetFullPath($sdk)){
        Get-ChildItem -LiteralPath $sdk -File | ForEach-Object {Remove-Item -LiteralPath $_.FullName}
        Remove-Item -LiteralPath $sdk
    }
    if(Test-Path -LiteralPath $native){Remove-Item -LiteralPath $native}
    if($file -and (Test-Path -LiteralPath $file)){Remove-Item -LiteralPath $file}
}
Set-VeldiskSignature $Output
Get-FileHash -LiteralPath $Output
