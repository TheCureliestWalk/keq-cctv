[CmdletBinding()]
param(
    [int]$KeqProcessId,
    [ValidateRange(1, 28800)][int]$DurationSeconds = 7200,
    [ValidateRange(1, 60)][int]$IntervalSeconds = 5,
    [string]$Label = 'six-camera-live',
    [string]$OutputPath = '.\Keq-CCTV-soak.csv'
)

$ErrorActionPreference = 'Stop'
if (-not $KeqProcessId) {
    $matches = @(Get-Process -Name KeqCctv -ErrorAction SilentlyContinue)
    if ($matches.Count -ne 1) { throw 'Open one KeqCctv.exe or pass -KeqProcessId.' }
    $KeqProcessId = $matches[0].Id
}
$main = Get-Process -Id $KeqProcessId
$started = $main.StartTime
if (Test-Path -LiteralPath $OutputPath) { throw 'Choose a new report filename.' }
$timer = [Diagnostics.Stopwatch]::StartNew()
$prior = @{}
$priorBytes = $null
$previous = 0.0
$first = $true
$logical = [Environment]::ProcessorCount

do {
    $main = Get-Process -Id $KeqProcessId -ErrorAction SilentlyContinue
    if (-not $main -or $main.StartTime -ne $started) { break }
    $census = $true
    try {
        $children = @(Get-CimInstance -Query "SELECT ProcessId,Name FROM Win32_Process WHERE ParentProcessId = $KeqProcessId" |
            Where-Object Name -eq 'ffmpeg.exe')
    }
    catch { $children = @(); $census = $false }
    $workers = @(foreach ($child in $children) { Get-Process -Id $child.ProcessId -ErrorAction SilentlyContinue })
    $processes = @($main) + $workers
    $elapsed = $timer.Elapsed.TotalSeconds
    $total = 0.0
    $known = @{}
    foreach ($worker in $processes) {
        $key = [string]$worker.Id
        $cpu = [double]$worker.CPU
        if ($prior.ContainsKey($key)) { $total += [Math]::Max(0, $cpu - $prior[$key]) }
        $known[$key] = $cpu
    }

    $bytes = $null
    try {
        $adapters = @(Get-NetAdapterStatistics)
        $bytes = [double](($adapters | Measure-Object -Property ReceivedBytes -Sum).Sum) +
            [double](($adapters | Measure-Object -Property SentBytes -Sum).Sum)
    }
    catch { }
    $interval = $elapsed - $previous
    $row = [pscustomobject]@{
        TimestampUtc = [DateTimeOffset]::UtcNow.ToString('O')
        Label = $Label
        AppProcessId = $KeqProcessId
        WorkerCensusAvailable = $census
        FfmpegWorkers = if ($census) { $workers.Count }
        AppAndWorkerCpuPercent = if ($interval -gt 0 -and !$first) { [Math]::Round(100 * $total / ($interval * $logical), 2) }
        AppAndWorkerMemoryMiB = [Math]::Round((($processes | Measure-Object -Property WorkingSet64 -Sum).Sum) / 1MB, 2)
        HostAdapterTrafficMbps = if ($null -ne $bytes -and $null -ne $priorBytes -and $interval -gt 0 -and $bytes -ge $priorBytes) {
            [Math]::Round(8 * ($bytes - $priorBytes) / $interval / 1000000, 3)
        }
    }
    if ($first) { $row | Export-Csv -LiteralPath $OutputPath -NoTypeInformation -NoClobber -Encoding UTF8 }
    else { $row | Export-Csv -LiteralPath $OutputPath -NoTypeInformation -Append -Encoding UTF8 }
    $prior = $known
    $priorBytes = $bytes
    $previous = $elapsed
    $first = $false
    $remaining = $DurationSeconds - $timer.Elapsed.TotalSeconds
    if ($remaining -gt 0) { Start-Sleep -Milliseconds ([int](1000 * [Math]::Min($IntervalSeconds, $remaining))) }
} while ($timer.Elapsed.TotalSeconds -le $DurationSeconds)
