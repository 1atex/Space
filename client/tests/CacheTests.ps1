$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$work = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ('space-cache-' + [guid]::NewGuid().ToString('N')))
$exe = Join-Path $work.FullName 'CacheTests.exe'
$compiler = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$ref = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'WinFsp\bin\winfsp-msil.dll'
Copy-Item -LiteralPath $ref -Destination $work.FullName
$sources = @('Lang', 'Dav', 'TransferLimits', 'AccountApi', 'OfflineStore', 'PinBlocks', 'PinResume', 'PinDav', 'CacheStore', 'Storage', 'Metadata', 'UploadProtocol', 'UploadWorker', 'TransferJournal', 'UploadRecovery', 'SpaceFs', 'WorkspaceView') | ForEach-Object {Join-Path $root "$_.cs"}
& $compiler /nologo /target:exe /main:SpaceDrive.CacheTests /platform:x86 /optimize+ /codepage:65001 /r:System.Web.Extensions.dll /r:System.Security.dll "/r:$ref" "/out:$exe" "$PSScriptRoot\CacheTests.cs" "$PSScriptRoot\OfflineTests.cs" "$PSScriptRoot\OfflineFixture.cs" "$PSScriptRoot\OfflineMount.cs" $sources
if ($LASTEXITCODE) {throw 'Cache test compilation failed.'}
& $exe
if ($LASTEXITCODE) {throw "Cache test failed in $($work.FullName)"}
Write-Host "Test fixtures in $($work.FullName)"
