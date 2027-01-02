param(
    [int]$ProcessId,
    [ValidateRange(1,3600)][int]$Samples = 15,
    [ValidateRange(1,600)][int]$IntervalSeconds = 4
)
$ErrorActionPreference = 'Stop'
if (!$ProcessId) {
    $clients = @(Get-Process -Name Space | Where-Object Path -eq "$env:LOCALAPPDATA\SpaceDrive\Space.exe")
    if ($clients.Count -gt 1) {
        $children = Get-CimInstance Win32_Process -Filter "Name = 'Space.exe'" |
            Where-Object { $_.CommandLine -match '(?:^|\s)--desktop-host(?:\s|$)' }
        $clients = @($clients | Where-Object { $_.Id -notin $children.ProcessId })
    }
    if ($clients.Count -ne 1) { throw 'Specify a single running Space client with -ProcessId.' }
    $ProcessId = $clients[0].Id
}
$client = Get-Process -Id $ProcessId
if ($client.ProcessName -ne 'Space') { throw 'Expected Space.exe.' }
$version = [Reflection.AssemblyName]::GetAssemblyName($client.Path).Version.ToString(3)
for ($i = 0; $i -lt $Samples; $i++) {
    if ($i) { Start-Sleep -Seconds $IntervalSeconds }
    $tree = Get-CimInstance Win32_Process -Filter "Name='Space.exe' OR Name='msedgewebview2.exe'" -Property ProcessId,ParentProcessId
    $ids = @($ProcessId)
    do {
        $more = @($tree | Where-Object { $_.ParentProcessId -in $ids -and $_.ProcessId -notin $ids })
        if ($more.Count) { $ids += $more.ProcessId }
    } while ($more.Count)
    $filter = ($ids | ForEach-Object { "IDProcess = $_" }) -join ' OR '
    $all = @(Get-CimInstance Win32_PerfFormattedData_PerfProc_Process -Filter $filter)
    $memory = $all | Where-Object IDProcess -eq $ProcessId
    $client.Refresh()
    if (!$memory -or $client.HasExited) { throw 'Client exited during measurement.' }
    [pscustomobject]@{
        TimeUtc = [DateTime]::UtcNow.ToString('o')
        Version = $version
        Processes = $all.Count
        TotalWorkingSetMiB = [math]::Round(($all | Measure-Object WorkingSet -Sum).Sum / 1MB, 3)
        TotalPrivateWorkingSetMiB = [math]::Round(($all | Measure-Object WorkingSetPrivate -Sum).Sum / 1MB, 3)
        TotalPrivateCommitMiB = [math]::Round(($all | Measure-Object PrivateBytes -Sum).Sum / 1MB, 3)
        WorkingSetMiB = [math]::Round($memory.WorkingSet / 1MB, 3)
        PrivateWorkingSetMiB = [math]::Round($memory.WorkingSetPrivate / 1MB, 3)
        PrivateCommitMiB = [math]::Round($memory.PrivateBytes / 1MB, 3)
        CpuSeconds = $client.CPU
        NoWindowTitle = !$client.MainWindowTitle
    }
}
