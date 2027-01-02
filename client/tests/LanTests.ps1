$ErrorActionPreference='Stop'
$compiler="$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$work=New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ("space-lan-tests-"+[guid]::NewGuid().ToString("N")))
$root=Split-Path -Parent $PSScriptRoot
$exe=Join-Path $work.FullName 'LanTests.exe'
& $compiler /nologo /target:exe /platform:x86 /optimize+ /codepage:65001 "/out:$exe" "$root\Lang.cs" /r:System.Web.Extensions.dll /r:System.Security.dll "$PSScriptRoot\LanTests.cs" "$PSScriptRoot\LanTrustTests.cs" "$root\AccountApi.cs" "$root\Dav.cs" "$root\TransferLimits.cs" "$root\LanShare.cs" "$root\LanPortal.cs" "$root\LanTransport.cs" "$root\LanTrust.cs" "$root\PinBlocks.cs" "$root\Swarm.cs" "$root\AutoSwarm.cs" "$PSScriptRoot\AutoSwarmTests.cs" "$PSScriptRoot\SwarmControlTests.cs" /r:System.Windows.Forms.dll
if($LASTEXITCODE){throw 'LAN test compilation failed.'}
& $exe
if($LASTEXITCODE){throw "Check LAN tests in $($work.FullName)"}
