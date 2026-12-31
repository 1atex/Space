# Windows PowerShell 5.1 or PowerShell 7. Uses only synthetic EXEs and an ephemeral RSA key.
param([switch]$KeepFixtures)
$ErrorActionPreference = 'Stop'
$root = Join-Path $PSScriptRoot ('UpdateTest-' + [guid]::NewGuid().ToString('N'))
$client = Join-Path (Split-Path -Parent $PSScriptRoot) 'client'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$encoding = [Text.UTF8Encoding]::new($false)
$parameters = [Security.Cryptography.CspParameters]::new(24)
$parameters.Flags = [Security.Cryptography.CspProviderFlags]::CreateEphemeralKey
$key = [Security.Cryptography.RSACryptoServiceProvider]::new(2048, $parameters)
$other = [Security.Cryptography.RSACryptoServiceProvider]::new(2048, $parameters)
$pub = Join-Path $root 'public.xml'
$wrong = Join-Path $root 'wrong.xml'

function New-TestImage([string]$Directory, [string]$Resource, [bool]$Next, [string]$Name = 'Space') {
    $out = Join-Path $root $Directory
    New-Item -ItemType Directory -Path $out | Out-Null
    $path = Join-Path $out "$Name.exe"
    $options = @('/nologo','/langversion:5','/optimize+','/platform:x86','/target:winexe',"/out:$path",
        '/r:System.Web.Extensions.dll','/r:System.Security.dll', '/codepage:65001')
    if ($Next) { $options += '/define:NEXT' }
    if ($Resource) { $options += "/resource:$Resource,update-key.xml" }
    $options += (Join-Path $client 'Lang.cs'), (Join-Path $client 'Updater.cs'), (Join-Path $client 'UpdateVerification.cs'),
        (Join-Path $PSScriptRoot 'UpdateFixture.cs')
    & $compiler @options | Out-Host
    if ($LASTEXITCODE) { throw "Compiler failed for $Directory." }
    return $path
}

function Invoke-TestImage([string]$Image, [string]$Mode) {
    $process = Start-Process -FilePath $Image -ArgumentList $Mode -WindowStyle Hidden -PassThru
    try {
        if (!$process.WaitForExit(15000)) { throw "Timeout for $Image $Mode." }
        if ($process.ExitCode -ne 0) {
            $diagnostic = Join-Path (Split-Path -Parent $Image) 'failed.txt'
            if (Test-Path -LiteralPath $diagnostic) { throw [IO.File]::ReadAllText($diagnostic) }
            throw "Unexpected exit $($process.ExitCode) for $Image."
        }
    } finally { $process.Dispose() }
}

function Test-Release([string]$Scenario, [string]$Payload, [string]$Expected, [string]$Version = '0.5.1') {
    $dir = Join-Path $root $Scenario
    New-Item -ItemType Directory -Path $dir | Out-Null
    $installed = Join-Path $dir 'Space.exe'
    $installer = Join-Path $dir 'Installer.exe'
    $copy = Join-Path $dir 'payload.bin'
    $outcome = Join-Path $dir 'outcome.txt'
    $journal = Join-Path $dir 'updates\transaction.bin'
    [IO.File]::WriteAllText((Join-Path $dir 'fixture.marker'), 'local fixture')
    Copy-Item -LiteralPath $startVersion -Destination $installed
    Copy-Item -LiteralPath $startVersion -Destination $installer
    Copy-Item -LiteralPath $Payload -Destination $copy
    $size = (Get-Item -LiteralPath $copy).Length
    $hash = (Get-FileHash -LiteralPath $copy).Hash.ToLowerInvariant()
    if ($Scenario -eq 'hash') { $hash='0'*64 }
    if ($Scenario -eq 'size') { $size++ }
    $message = ('SpaceDrive/update/v1',$Version,$size,$hash,'') -join [char]10
    $signer = if ($Scenario -eq 'signature') { $other } else { $key }
    $signature = $signer.SignData($encoding.GetBytes($message),[Security.Cryptography.CryptoConfig]::MapNameToOID('SHA256'))
    $manifest = @{ version=$Version; size=$size; sha256=$hash; signature=[Convert]::ToBase64String($signature) }
    [IO.File]::WriteAllText((Join-Path $dir 'offer.json'), ($manifest | ConvertTo-Json -Compress), $encoding)
    if ($Expected -eq 'reject') {
        Invoke-TestImage $installer '--negative'
    } else {
        Invoke-TestImage $installer '--seed'
        if ($Scenario -eq 'interrupted') { Invoke-TestImage $installed '--recover' }
        $time = [Diagnostics.Stopwatch]::StartNew()
        while (!(Test-Path -LiteralPath $outcome) -or (Test-Path -LiteralPath $journal)) {
            foreach ($name in 'failed.txt','updates\error.txt') {
                $diag = Join-Path $dir $name
                if (Test-Path -LiteralPath $diag) { throw "$Scenario failed. $([IO.File]::ReadAllText($diag))" }
            }
            if ($time.Elapsed.TotalSeconds -gt 20) { throw "$Scenario failed to finish." }
            Start-Sleep -Milliseconds 100
        }
        if ([IO.File]::ReadAllText($outcome) -ne $Expected) { throw "Wrong result for $Scenario." }
    }
    $reference = if ($Expected -eq 'healthy') { $Payload } else { $startVersion }
    if ((Get-FileHash -LiteralPath $installed).Hash -ne (Get-FileHash -LiteralPath $reference).Hash) {
        throw "$Scenario changed the installation incorrectly."
    }
    Write-Output "OK $Scenario"
}

New-Item -ItemType Directory -Path $root | Out-Null
try {
    [IO.File]::WriteAllText($pub,$key.ToXmlString($false),$encoding)
    [IO.File]::WriteAllText($wrong,$other.ToXmlString($false),$encoding)
    $startVersion = New-TestImage 'previous' $pub $false
    $target = New-TestImage 'next' $pub $true
    $otherKey = New-TestImage 'other-key' $wrong $true
    $otherName = New-TestImage 'other-name' $pub $true 'NotSpace'
    $unsigned = New-TestImage 'unsigned' '' $true
    [IO.File]::WriteAllText((Join-Path $root 'unsigned\fixture.marker'),'local fixture')
    Invoke-TestImage $unsigned '--disabled'
    Write-Output 'OK no key disables updating'
    Test-Release 'signature' $target 'reject'
    Test-Release 'hash' $target 'reject'
    Test-Release 'size' $target 'reject'
    Test-Release 'wrong-name' $otherName 'reject'
    Test-Release 'wrong-key' $otherKey 'reject'
    Test-Release 'missing-key' $unsigned 'reject'
    Test-Release 'wrong-version' $target 'reject' '0.5.2'
    Test-Release 'downgrade' $target 'reject' '0.4.0'
    Test-Release 'equal' $startVersion 'reject' '0.5.0'
    Test-Release 'success' $target 'healthy'
    Test-Release 'crash' $target 'restored'
    Test-Release 'timeout' $target 'restored'
    Test-Release 'interrupted' $target 'restored'
    Test-Release 'tampered-stage' $target 'restored'
} finally {
    $key.Dispose()
    $other.Dispose()
    if (!$KeepFixtures) {
        Start-Sleep -Milliseconds 350
        $resolved = (Resolve-Path -LiteralPath $root).Path
        if ((Split-Path -Parent $resolved) -eq (Resolve-Path -LiteralPath $PSScriptRoot).Path -and
            (Split-Path -Leaf $resolved) -match '^UpdateTest-[0-9a-f]{32}$') {
            Remove-Item -LiteralPath $resolved -Force -Recurse
        }
    }
}
