<#
.SYNOPSIS
Summarizes the frame-generation application's diagnostic log.
.DESCRIPTION
Each capture session is reported separately. SkipSeconds is measured from the
session start. DurationSeconds limits the observation window after the skip.
Measurements use the log samples within that window. Sustained FPS seconds count
intervals with qualifying readings at both ends, excluding gaps longer than twice
the median sampling interval. Counter deltas compare the first and last available
samples inside the window. Window is an optional label for logs without a title.
.EXAMPLE
.\tools\Summarize-CaptureLog.ps1 .work\browser-example\capture.log -SkipSeconds 8 -DurationSeconds 30 -MinimumOutputFps 48 -Json
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory, Position = 0)][string]$Path,
    [ValidateRange(0, [double]::MaxValue)][double]$SkipSeconds = 0,
    [ValidateRange(0, [double]::MaxValue)][double]$DurationSeconds = 0,
    [ValidateRange(0, [double]::MaxValue)][double]$MinimumOutputFps = 0,
    [string]$Window,
    [switch]$Json
)

$ErrorActionPreference = 'Stop'
$invariant = [Globalization.CultureInfo]::InvariantCulture

function Read-Number([string]$Value, [switch]$PositiveOnly) {
    $number = 0.0
    if ([double]::TryParse($Value, [Globalization.NumberStyles]::Float, $invariant, [ref]$number) -and
        -not [double]::IsInfinity($number) -and -not [double]::IsNaN($number) -and
        (-not $PositiveOnly -or $number -gt 0)) {
        $number
    }
}

function Get-Percentile([double[]]$SortedValues, [double]$Percentile) {
    $position = ($SortedValues.Count - 1) * $Percentile
    $lower = [int][Math]::Floor($position)
    $upper = [int][Math]::Ceiling($position)
    $SortedValues[$lower] + ($position - $lower) * ($SortedValues[$upper] - $SortedValues[$lower])
}

function Get-MetricSummary([object[]]$Samples, [string]$Property) {
    [double[]]$values = @($Samples | ForEach-Object { $_.$Property } | Where-Object { $null -ne $_ } | Sort-Object)
    if ($values.Count -eq 0) { return }
    $average = ($values | Measure-Object -Average).Average
    [pscustomobject]@{
        Samples = $values.Count
        Mean = [Math]::Round($average, 3)
        P05 = [Math]::Round((Get-Percentile $values 0.05), 3)
        P95 = [Math]::Round((Get-Percentile $values 0.95), 3)
        Min = $values[0]
        Max = $values[-1]
    }
}

function Get-CounterDelta([object[]]$Samples, [string]$Property) {
    $values = @($Samples | ForEach-Object { $_.$Property } | Where-Object { $null -ne $_ })
    if ($values.Count -ge 2 -and $values[-1] -ge $values[0]) {
        $values[-1] - $values[0]
    }
}

function New-CaptureSession([double]$Timestamp, [string]$Settings) {
    $items = @(if ($Settings) { $Settings -split ',\s*' })
    $multiplier = $null
    $target = $null
    $passthrough = $null
    $upscale = $null
    foreach ($item in $items) {
        if ($item -match '^x(?<factor>\d+)$') { $multiplier = [int]$Matches.factor }
        elseif ($item -match '^requested (?<fps>\d+)$') { $target = [int]$Matches.fps }
        elseif ($item -match '^passthrough (?<flag>True|False)$') { $passthrough = [bool]::Parse($Matches.flag) }
        elseif ($item -match '^upscale (?<flag>True|False)$') { $upscale = [bool]::Parse($Matches.flag) }
    }
    [pscustomobject]@{
        Start = $Timestamp
        End = $null
        Model = $(if ($items.Count -gt 0) { $items[0] })
        Backend = $(if ($items.Count -gt 1) { $items[1] })
        Multiplier = $multiplier
        RequestedFps = $target
        Passthrough = $passthrough
        Upscale = $upscale
        Samples = [Collections.Generic.List[object]]::new()
    }
}

$log = Get-Item -LiteralPath $Path
if ($log.PSIsContainer) { throw "Expected a capture log file at '$Path'." }
$sessions = [Collections.Generic.List[object]]::new()
$current = $null
$lastTimestamp = [double]::NegativeInfinity
$samplePattern = '^(?<state>[^|]+)\|\s*source\s+(?<source>\S+)\s+generated\s+(?<generated>\S+)\s+actual\s+(?<actual>\S+)\s*\|\s*' +
    'target\s+(?<target>\S+)\s+refresh\s+(?<refresh>\S+)\s+inference\s+(?<inference>\S+)\s+delay\s+(?<delay>\S+)'
$vramPattern = '\bVRAM\s+(?<used>[0-9][0-9,\s]*)/\s*(?<total>[0-9][0-9,\s]*)MiB\b'
foreach ($line in [IO.File]::ReadLines($log.FullName, [Text.Encoding]::UTF8)) {
    if ($line -notmatch '^\s*(?<time>[0-9]+(?:\.[0-9]+)?)s\s+(?<message>.+)$') { continue }
    $timestamp = Read-Number $Matches.time
    $message = $Matches.message
    if ($timestamp -lt $lastTimestamp) { $current = $null }
    $lastTimestamp = $timestamp
    if ($message -match '^start:\s*(?<settings>.*)$') {
        $current = New-CaptureSession $timestamp $Matches.settings
        $sessions.Add($current)
        continue
    }
    if ($message -eq 'capture and inference released') {
        if ($null -ne $current) { $current.End = $timestamp }
        $current = $null
        continue
    }
    if ($message -notmatch $samplePattern) { continue }
    if ($null -eq $current) {
        $current = New-CaptureSession $timestamp
        $sessions.Add($current)
    }
    $sample = [pscustomobject]@{
        Time = $timestamp
        State = $Matches.state.Trim()
        SourceFps = Read-Number $Matches.source -PositiveOnly
        GeneratedFps = Read-Number $Matches.generated -PositiveOnly
        ActualFps = Read-Number $Matches.actual -PositiveOnly
        TargetFps = Read-Number $Matches.target -PositiveOnly
        RefreshHz = Read-Number $Matches.refresh -PositiveOnly
        InferenceMs = Read-Number $Matches.inference -PositiveOnly
        DelayMs = Read-Number $Matches.delay -PositiveOnly
        Size = $null
        GpuPercent = $null
        TemperatureC = $null
        UsedVramMiB = $null
        TotalVramMiB = $null
        Duplicates = $null
        OffGrid = $null
        Minor = $null
        Late = $null
        Stale = $null
        Miss = $null
    }
    if ($message -match '\|\s*(?<size>[1-9][0-9]*x[1-9][0-9]*)\s*\|\s*per s:') { $sample.Size = $Matches.size }
    if ($message -match '\|\s*GPU\s+(?<usage>\d+(?:\.\d+)?)\s*%') { $sample.GpuPercent = Read-Number $Matches.usage }
    if ($message -match '\btemp\s+(?<temperature>-?\d+(?:\.\d+)?)\s*(?:\u00B0\s*)?C\b') {
        $sample.TemperatureC = Read-Number $Matches.temperature
    }
    if ($message -match $vramPattern) {
        $sample.UsedVramMiB = Read-Number ($Matches.used -replace '[,\s]', '')
        $sample.TotalVramMiB = Read-Number ($Matches.total -replace '[,\s]', '') -PositiveOnly
    }
    if ($message -match '\bdropped:\s*dup\s+(?<dup>\d+)\s+off-grid\s+(?<offgrid>\d+)\s+minor\s+(?<minor>\d+)') {
        $sample.Duplicates = [long]::Parse($Matches.dup, $invariant)
        $sample.OffGrid = [long]::Parse($Matches.offgrid, $invariant)
        $sample.Minor = [long]::Parse($Matches.minor, $invariant)
    }
    if ($message -match '\|\s*late\s+(?<late>\d+)\s+stale\s+(?<stale>\d+)\s+miss\s+(?<miss>\d+)') {
        $sample.Late = [long]::Parse($Matches.late, $invariant)
        $sample.Stale = [long]::Parse($Matches.stale, $invariant)
        $sample.Miss = [long]::Parse($Matches.miss, $invariant)
    }
    $current.Samples.Add($sample)
}

if ($sessions.Count -eq 0) { throw "No capture sessions were found in '$Path'." }

$summaries = for ($index = 0; $index -lt $sessions.Count; $index++) {
    $session = $sessions[$index]
    $start = $session.Start + $SkipSeconds
    $end = if ($DurationSeconds -gt 0) { $start + $DurationSeconds } else { [double]::PositiveInfinity }
    $samples = @($session.Samples | Where-Object { $_.Time -ge $start - 1e-8 -and $_.Time -le $end + 1e-8 })
    [double[]]$intervals = @(for ($i = 1; $i -lt $samples.Count; $i++) {
        $elapsed = $samples[$i].Time - $samples[$i - 1].Time
        if ($elapsed -gt 0) { $elapsed }
    })
    $above = 0.0
    $covered = 0.0
    if ($intervals.Count -gt 0) {
        $maximumGap = 2 * (Get-Percentile ($intervals | Sort-Object) 0.5) + 1e-8
        for ($i = 1; $i -lt $samples.Count; $i++) {
            $before = $samples[$i - 1]
            $after = $samples[$i]
            $elapsed = $after.Time - $before.Time
            if ($elapsed -gt $maximumGap -or $null -eq $before.ActualFps -or $null -eq $after.ActualFps) { continue }
            $covered += $elapsed
            if ($before.ActualFps -ge $MinimumOutputFps -and $after.ActualFps -ge $MinimumOutputFps) {
                $above += $elapsed
            }
        }
    }
    [pscustomobject]@{
        Session = $index + 1
        Window = $(if ($Window) { $Window })
        CaptureSizes = @($samples | ForEach-Object { $_.Size } | Where-Object { $_ } | Select-Object -Unique)
        Model = $session.Model
        Backend = $session.Backend
        Mode = $(if ($session.Passthrough) { 'Passthrough' }
            elseif ($null -ne $session.RequestedFps) { 'Manual FPS' }
            elseif ($null -ne $session.Multiplier) { 'Multiplier' })
        Multiplier = $session.Multiplier
        RequestedFps = $session.RequestedFps
        Passthrough = $session.Passthrough
        Upscale = $session.Upscale
        States = @($samples | ForEach-Object { $_.State } | Select-Object -Unique)
        SessionStartSeconds = $session.Start
        SessionEndSeconds = $session.End
        FirstSampleSeconds = $(if ($samples.Count -gt 0) { $samples[0].Time })
        LastSampleSeconds = $(if ($samples.Count -gt 0) { $samples[-1].Time })
        ObservationSeconds = $(if ($samples.Count -gt 0) { [Math]::Round($samples[-1].Time - $samples[0].Time, 3) })
        Samples = $samples.Count
        MinimumOutputFps = $MinimumOutputFps
        ActualFpsMeasuredSeconds = [Math]::Round($covered, 3)
        SecondsAtOrAboveMinimum = [Math]::Round($above, 3)
        SourceFps = Get-MetricSummary $samples SourceFps
        TargetFps = Get-MetricSummary $samples TargetFps
        ActualFps = Get-MetricSummary $samples ActualFps
        GeneratedFps = Get-MetricSummary $samples GeneratedFps
        RefreshHz = Get-MetricSummary $samples RefreshHz
        InferenceMs = Get-MetricSummary $samples InferenceMs
        DelayMs = Get-MetricSummary $samples DelayMs
        GpuPercent = Get-MetricSummary $samples GpuPercent
        TemperatureC = Get-MetricSummary $samples TemperatureC
        UsedVramMiB = Get-MetricSummary $samples UsedVramMiB
        TotalVramMiB = Get-MetricSummary $samples TotalVramMiB
        CounterDeltas = [pscustomobject]@{
            Duplicates = Get-CounterDelta $samples Duplicates
            OffGrid = Get-CounterDelta $samples OffGrid
            Minor = Get-CounterDelta $samples Minor
            Late = Get-CounterDelta $samples Late
            Stale = Get-CounterDelta $samples Stale
            Miss = Get-CounterDelta $samples Miss
        }
    }
}

if ($Json) { ConvertTo-Json -InputObject @($summaries) -Depth 4 }
else { $summaries }
