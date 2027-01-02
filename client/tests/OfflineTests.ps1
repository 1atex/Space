param([switch]$MountDrive)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$work = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ('space-offline-' + [guid]::NewGuid().ToString('N')))
$exe = Join-Path $work.FullName 'OfflineTests.exe'
$compiler = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$ref = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'WinFsp\bin\winfsp-msil.dll'
Copy-Item -LiteralPath $ref -Destination $work.FullName
$sources = @('Lang', 'Dav', 'TransferLimits', 'AccountApi', 'OfflineStore', 'PinBlocks', 'PinResume', 'PinDav', 'CacheStore', 'Storage', 'Metadata', 'UploadProtocol', 'UploadWorker', 'TransferJournal', 'UploadRecovery', 'SpaceFs', 'WorkspaceView') | ForEach-Object {Join-Path $root "$_.cs"}
& $compiler /nologo /target:exe /platform:x86 /optimize+ /codepage:65001 /r:System.Web.Extensions.dll /r:System.Security.dll "/r:$ref" "/out:$exe" "$PSScriptRoot\OfflineTests.cs" "$PSScriptRoot\OfflineFixture.cs" "$PSScriptRoot\OfflineMount.cs" $sources
if ($LASTEXITCODE) {throw 'Offline test compilation failed.'}
if($MountDrive){& $exe '--mount-drive'}else{& $exe}
if ($LASTEXITCODE) {throw "Offline test failed in $($work.FullName)"}
Write-Host "Test fixtures in $($work.FullName)"
