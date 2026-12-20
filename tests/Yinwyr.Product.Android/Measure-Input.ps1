param(
    [string] $Adb = (Join-Path $PSScriptRoot '../../artifacts/android-sdk/platform-tools/adb.exe'),
    [switch] $Samples
)

$ErrorActionPreference = 'Stop'
$processId = & $Adb shell pidof com.darkorbitweaver.yinwyr.localworker
if ($LASTEXITCODE -ne 0 -or !$processId) { throw 'Start the Android local worker first.' }

# Callback measures the next Avalonia animation callback. Surface presentation can be later.
$events = foreach ($line in (& $Adb logcat -d --pid=$processId -v time -s YinwyrInput:I)) {
    if ($line -match '^(\S+ \S+).*: (down|up|move|other|key) queue=(\d+) dispatch=(\d+) callback=(\d+)$') {
        [pscustomobject]@{
            Time = $Matches[1]
            Input = $Matches[2]
            Queue = [int]$Matches[3]
            Dispatch = [int]$Matches[4]
            Callback = [int]$Matches[5]
        }
    }
}
if (!$events) { throw 'No input samples. Exercise the local worker before measuring.' }
if ($Samples) { return $events }

foreach ($group in ($events | Group-Object Input)) {
    foreach ($metric in 'Queue', 'Dispatch', 'Callback') {
        $values = @($group.Group | Select-Object -ExpandProperty $metric | Sort-Object)
        [pscustomobject]@{
            Input = $group.Name
            Metric = $metric
            Count = $values.Count
            P50ms = $values[[math]::Ceiling($values.Count * 0.50) - 1]
            P95ms = $values[[math]::Ceiling($values.Count * 0.95) - 1]
            P99ms = $values[[math]::Ceiling($values.Count * 0.99) - 1]
        }
    }
}
