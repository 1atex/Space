$ErrorActionPreference='Stop'
$compiler="$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$work=New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ("space-tests-"+[guid]::NewGuid().ToString("N")))
$root=Split-Path -Parent $PSScriptRoot
$ref=Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'WinFsp\bin\winfsp-msil.dll'
Copy-Item -LiteralPath $ref -Destination $work.FullName
$exe=Join-Path $work.FullName 'UploadTests.exe'
& $compiler /nologo /target:exe /platform:x86 /optimize+ /codepage:65001 "/out:$exe" "$root\Lang.cs" "/r:$ref" /r:System.Web.Extensions.dll /r:System.Security.dll "$root\OfflineStore.cs" "$root\PinBlocks.cs" "$root\PinResume.cs" "$root\CacheStore.cs" "$PSScriptRoot\WorkspaceTests.cs" "$root\WorkspaceView.cs" "$root\SpaceFs.cs" "$PSScriptRoot\UploadTests.cs" "$root\Storage.cs" "$root\Metadata.cs" "$root\UploadWorker.cs" "$root\TransferJournal.cs" "$root\UploadRecovery.cs" "$root\TransferLimits.cs" "$PSScriptRoot\LimitsTests.cs"
if($LASTEXITCODE){throw 'Compilation failed.'}
& $exe
if($LASTEXITCODE){throw "Check test data in $($work.FullName)"}
$network=Join-Path $work.FullName 'HttpTransferTests.exe'
& $compiler /nologo /target:exe /platform:x86 /optimize+ /codepage:65001 "/out:$network" "$root\Lang.cs" "$PSScriptRoot\HttpTransferTests.cs" "$root\Dav.cs" "$root\UploadProtocol.cs" "$root\TransferLimits.cs"
if($LASTEXITCODE){throw 'HTTP test compilation failed.'}
& $network
if($LASTEXITCODE){throw "Check HTTP tests in $($work.FullName)"}
Write-Host "Test fixtures in $($work.FullName)"
