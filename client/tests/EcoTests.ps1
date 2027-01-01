$ErrorActionPreference='Stop'
$root=Split-Path -Parent $PSScriptRoot
$work=New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ('space-eco-'+[guid]::NewGuid().ToString('N')))
$exe=Join-Path $work.FullName 'EcoTests.exe'
$compiler="$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$ref=Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'WinFsp\bin\winfsp-msil.dll'
Copy-Item -LiteralPath $ref -Destination $work.FullName
$files=(Get-ChildItem -LiteralPath $root -Filter '*.cs').FullName
& $compiler /nologo /target:exe /main:SpaceDrive.EcoTests /platform:x86 /optimize+ /codepage:65001 "/out:$exe" "/r:$ref" /r:System.Web.Extensions.dll /r:System.Security.dll /r:System.Xml.dll /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:Microsoft.CSharp.dll $files "$PSScriptRoot\EcoTests.cs"
if($LASTEXITCODE){throw 'Compilation failed.'}
& $exe $work.FullName
if($LASTEXITCODE){throw 'Recent tests failed.'}
