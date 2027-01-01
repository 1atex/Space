param([string]$Images)
$ErrorActionPreference='Stop'
$root=Split-Path -Parent $PSScriptRoot
$work=New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ('space-profiles-'+[guid]::NewGuid().ToString('N')))
$exe=Join-Path $work.FullName 'ProfilesTests.exe'
$compiler="$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$ref=Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'WinFsp\bin\winfsp-msil.dll'
Copy-Item -LiteralPath $ref -Destination $work.FullName
$files=(Get-ChildItem -LiteralPath $root -Filter '*.cs').FullName
$public=Join-Path $work.FullName 'test-public.xml'
$server=Join-Path $work.FullName 'test-origin.txt'
[IO.File]::WriteAllText($server,'one.example.test')
$parameters=[Security.Cryptography.CspParameters]::new(24)
$parameters.Flags=[Security.Cryptography.CspProviderFlags]::CreateEphemeralKey
$rsa=[Security.Cryptography.RSACryptoServiceProvider]::new(2048,$parameters)
try{[IO.File]::WriteAllText($public,$rsa.ToXmlString($false))}finally{$rsa.Dispose()}
& $compiler /nologo /target:exe /main:SpaceDrive.ProfilesTests /platform:x86 /optimize+ /codepage:65001 "/out:$exe" "/r:$ref" /r:System.Web.Extensions.dll /r:System.Security.dll /r:System.Xml.dll /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:Microsoft.CSharp.dll "/resource:$server,default-server.txt" "/resource:$public,update-key.xml" $files "$PSScriptRoot\ProfilesTests.cs"
if($LASTEXITCODE){throw 'Compilation failed.'}
if($Images){& $exe (Resolve-Path $Images).Path}else{& $exe}
if($LASTEXITCODE){throw 'Profile tests failed.'}
