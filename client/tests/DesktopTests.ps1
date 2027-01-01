param([switch]$Smoke)
$ErrorActionPreference='Stop'
$root=Split-Path -Parent $PSScriptRoot
$work=Join-Path ([IO.Path]::GetTempPath()) ('veldisk-desktop-'+[guid]::NewGuid().ToString('N'))
$compiler="$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
try {
    [void](New-Item -ItemType Directory -Path $work)
    & (Join-Path $root 'desktop\sdk.ps1') -Destination $work
    $argsList=@('/nologo','/target:exe','/platform:x86','/optimize+','/codepage:65001','/r:System.Windows.Forms.dll','/r:System.Drawing.dll',
        "/r:$work\Microsoft.Web.WebView2.Core.dll","/r:$work\Microsoft.Web.WebView2.WinForms.dll","/out:$work\Policy.exe",
        "$root\desktop\Window.cs","$PSScriptRoot\DesktopTests.cs")
    & $compiler @argsList
    if($LASTEXITCODE){throw 'Desktop policy tests failed to compile.'}
    & "$work\Policy.exe"
    if($LASTEXITCODE){throw 'Desktop policy tests failed.'}
    $ref=Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'WinFsp\bin\winfsp-msil.dll'
    $files=(Get-ChildItem -LiteralPath $root -Filter '*.cs' | Where-Object Name -ne 'DesktopHost.cs').FullName
    $pipe=Join-Path $work 'Pipe.exe'
    & $compiler /nologo /target:winexe /main:SpaceDrive.DesktopHost /define:DESKTOP_HOST /platform:x86 /optimize+ /codepage:65001 "/out:$pipe" "/r:$ref" /r:System.Web.Extensions.dll /r:System.Security.dll /r:System.Xml.dll /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:Microsoft.CSharp.dll $files "$PSScriptRoot\DesktopPipeTests.cs"
    if($LASTEXITCODE){throw 'Pipe test build failed.'}
    $result=Start-Process -FilePath $pipe -WindowStyle Hidden -PassThru -Wait
    if($result.ExitCode){throw "Pipe test failed at step $($result.ExitCode)."}
    Write-Output 'OK desktop launch, navigation and close via anonymous pipe'
    if($Smoke){
        $test=Join-Path $work 'isolated'
        [void](New-Item -ItemType Directory -Path $test)
        & $compiler /nologo /target:library /platform:x86 /optimize+ /codepage:65001 /define:DESKTOP_SMOKE "/out:$work\Veldisk.Desktop.dll" /r:System.Windows.Forms.dll /r:System.Drawing.dll "/r:$work\Microsoft.Web.WebView2.Core.dll" "/r:$work\Microsoft.Web.WebView2.WinForms.dll" "$root\desktop\Window.cs"
        if($LASTEXITCODE){throw 'Smoke renderer build failed.'}
        $testArgs=@('/nologo','/target:exe','/platform:x86','/optimize+','/codepage:65001','/r:System.Windows.Forms.dll','/r:System.Drawing.dll',
            '/define:DESKTOP_HOST,DESKTOP_SMOKE','/r:System.Management.dll',"/out:$test\Smoke.exe","$root\DesktopHost.cs","$PSScriptRoot\DesktopTests.cs")
        foreach($part in 'Veldisk.Desktop.dll','Microsoft.Web.WebView2.Core.dll','Microsoft.Web.WebView2.WinForms.dll','WebView2Loader.dll','LICENSE.txt','NOTICE.txt'){
            $testArgs+="/resource:$work\$part,desktop.$part"
        }
        & $compiler @testArgs
        if($LASTEXITCODE){throw 'Smoke test build failed.'}
        & "$test\Smoke.exe" $work
        if($LASTEXITCODE){throw 'Smoke test failed.'}
    }
} finally {
    if((Test-Path -LiteralPath $work) -and (Resolve-Path -LiteralPath $work).Path -eq [IO.Path]::GetFullPath($work)){
        for($attempt=0;$attempt -lt 20;$attempt++){
            if($Smoke){Start-Sleep -Milliseconds 250}
            try {Remove-Item -LiteralPath $work -Recurse -Force;break}
            catch [IO.IOException]{if($attempt -ge 19){throw}}
        }
    }
}
