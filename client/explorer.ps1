param([Parameter(Mandatory=$true)][string]$Destination)
$ErrorActionPreference='Stop'
$vswhere=Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Microsoft Visual Studio\Installer\vswhere.exe'
$vs=& $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if(!$vs){throw 'Install Visual Studio Build Tools with Desktop development with C++ and Windows SDK.'}
$vc=Join-Path $vs ('VC\Tools\MSVC\'+(Get-Content (Join-Path $vs 'VC\Auxiliary\Build\Microsoft.VCToolsVersion.default.txt') -Raw).Trim())
$sdk=(Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows Kits\Installed Roots').KitsRoot10
$ver=Get-ChildItem (Join-Path $sdk 'Lib') -Directory | Where-Object {Test-Path (Join-Path $_.FullName 'um\x64\shell32.lib')} | Sort-Object {[version]$_.Name} -Descending | Select-Object -First 1 -ExpandProperty Name
if(!$ver){throw 'Windows SDK required'}
$out=[IO.Path]::GetFullPath($Destination)
$obj="$out.obj"
$lib="$out.lib"
$versionSource=Get-Content -LiteralPath (Join-Path $PSScriptRoot 'Program.cs') -Raw
if($versionSource -notmatch 'AssemblyVersion\("(\d+\.\d+\.\d+\.\d+)"\)'){throw 'Missing Space assembly version'}
$version=[version]$Matches[1]
try {
  $options=@('/nologo','/std:c++17','/W3','/O1','/MT','/LD','/utf-8','/guard:cf','/GS','/Brepro',"/Fo$obj","/I$vc\include")
  $options+=@("/DSPACE_MAJOR=$($version.Major)","/DSPACE_MINOR=$($version.Minor)","/DSPACE_BUILD=$($version.Build)")
  foreach($d in @('um','ucrt','shared','winrt')){$options+="/I$sdk\Include\$ver\$d"}
  $options+=@("$PSScriptRoot\Explorer.cpp",'/link','/DYNAMICBASE','/NXCOMPAT','/GUARD:CF','/Brepro',"/OUT:$out","/IMPLIB:$lib","/LIBPATH:$vc\lib\x64","/LIBPATH:$sdk\Lib\$ver\um\x64","/LIBPATH:$sdk\Lib\$ver\ucrt\x64",'user32.lib','kernel32.lib','advapi32.lib','shlwapi.lib','ole32.lib','uuid.lib')
  & "$vc\bin\Hostx64\x64\cl.exe" @options
  if($LASTEXITCODE){throw 'Explorer extension failed to compile.'}
} finally {
  foreach($f in @($obj,$lib,"$out.exp")){if(Test-Path -LiteralPath $f){Remove-Item -LiteralPath $f}}
}
