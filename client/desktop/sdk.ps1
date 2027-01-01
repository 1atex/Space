param([Parameter(Mandatory=$true)][string]$Destination)
$ErrorActionPreference='Stop'
$version='1.0.4443.33'
$sha256='A570CB0767DB31C525040C4F889AA32CEDBD71FF92D5FC2E0E98B85F9530D44B'
$file="microsoft.web.webview2.$version.nupkg"
$cache=Join-Path ([IO.Path]::GetTempPath()) $file
if(!(Test-Path -LiteralPath $cache -PathType Leaf)){
    $download=Join-Path $Destination $file
    Invoke-WebRequest -UseBasicParsing -Uri "https://api.nuget.org/v3-flatcontainer/microsoft.web.webview2/$version/$file" -OutFile $download
    if((Get-FileHash -LiteralPath $download).Hash -ne $sha256){throw 'Invalid WebView2 package.'}
    try{[IO.File]::Move($download,$cache)}catch [IO.IOException]{if(!(Test-Path -LiteralPath $cache)){throw}}
}
Add-Type -AssemblyName System.IO.Compression,System.IO.Compression.FileSystem
$bytes=[IO.File]::ReadAllBytes($cache)
$hash=[Security.Cryptography.SHA256]::Create()
try{
    if([BitConverter]::ToString($hash.ComputeHash($bytes)).Replace('-','') -ne $sha256){throw "Invalid WebView2 cache, check $cache."}
}finally{$hash.Dispose()}
$archive=[IO.Compression.ZipArchive]::new([IO.MemoryStream]::new($bytes,$false))
try{
    foreach($part in 'lib/net462/Microsoft.Web.WebView2.Core.dll','lib/net462/Microsoft.Web.WebView2.WinForms.dll','build/native/x86/WebView2Loader.dll','LICENSE.txt','NOTICE.txt'){
        $path=Join-Path $Destination ([IO.Path]::GetFileName($part))
        [IO.Compression.ZipFileExtensions]::ExtractToFile($archive.GetEntry($part),$path)
    }
}finally{$archive.Dispose()}
