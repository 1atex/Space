param([string]$Images)
$ErrorActionPreference='Stop'
$root=Split-Path -Parent $PSScriptRoot
$work=New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ('space-explorer-'+[guid]::NewGuid().ToString('N')))
$exe=Join-Path $work.FullName 'ExplorerTests.exe'
$compiler="$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$ref=Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'WinFsp\bin\winfsp-msil.dll'
Copy-Item -LiteralPath $ref -Destination $work.FullName
$files=(Get-ChildItem -LiteralPath $root -Filter '*.cs').FullName
& $compiler /nologo /target:exe /main:SpaceDrive.ExplorerTests /platform:x86 /optimize+ /codepage:65001 "/out:$exe" "/r:$ref" /r:System.Web.Extensions.dll /r:System.Security.dll /r:System.Xml.dll /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:Microsoft.CSharp.dll $files "$PSScriptRoot\ExplorerTests.cs"
if($LASTEXITCODE){throw 'Compilation failed.'}
if($Images){& $exe (Resolve-Path $Images).Path}else{& $exe}
if($LASTEXITCODE){throw 'Explorer tests failed.'}
