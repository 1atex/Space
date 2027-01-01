$ErrorActionPreference='Stop'
$root=Split-Path -Parent $PSScriptRoot
$work=New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ('space-portable-'+[guid]::NewGuid().ToString('N')))
$exe=Join-Path $work.FullName 'PortableTests.exe'
$compiler="$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
& $compiler /nologo /target:exe /platform:x86 /optimize+ /codepage:65001 "/out:$exe" /r:System.Web.Extensions.dll /r:System.IO.Compression.dll "$root\Lang.cs" "$root\PortableRun.cs" "$root\PortableTransfer.cs" "$PSScriptRoot\PortableTests.cs"
if ($LASTEXITCODE) {throw 'Portable tests did not compile.'}
& $exe
if ($LASTEXITCODE) {throw 'Portable tests failed.'}
