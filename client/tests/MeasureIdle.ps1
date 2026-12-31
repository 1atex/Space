param(
    [int]$ProcessId,
    [ValidateRange(1,3600)][int]$Samples = 15,
    [ValidateRange(1,600)][int]$IntervalSeconds = 4
)
$ErrorActionPreference = 'Stop'
if (!$ProcessId) {
    $clients = @(Get-Process -Name Space | Where-Object Path -eq "$env:LOCALAPPDATA\SpaceDrive\Space.exe")
    if ($clients.Count -ne 1) { throw 'Specify a single running Space client with -ProcessId.' }
    $ProcessId = $clients[0].Id
}
$client = Get-Process -Id $ProcessId
if ($client.ProcessName -ne 'Space') { throw 'Expected Space.exe.' }
$version = [Reflection.AssemblyName]::GetAssemblyName($client.Path).Version.ToString(3)
for ($i = 0; $i -lt $Samples; $i++) {
    if ($i) { Start-Sleep -Seconds $IntervalSeconds }
    $memory = Get-CimInstance Win32_PerfFormattedData_PerfProc_Process -Filter "IDProcess = $ProcessId"
    $client.Refresh()
    if (!$memory -or $client.HasExited) { throw 'Client exited during measurement.' }
    [pscustomobject]@{
        TimeUtc = [DateTime]::UtcNow.ToString('o')
        Version = $version
        WorkingSetMiB = [math]::Round($memory.WorkingSet / 1MB, 3)
        PrivateWorkingSetMiB = [math]::Round($memory.WorkingSetPrivate / 1MB, 3)
        PrivateCommitMiB = [math]::Round($memory.PrivateBytes / 1MB, 3)
        CpuSeconds = $client.CPU
        NoWindowTitle = !$client.MainWindowTitle
    }
}
