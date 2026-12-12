param(
    [Parameter(Mandatory = $true)][string]$Ffmpeg,
    [ValidateSet('targets','multipliers','effects','all')][string]$Group = 'all'
)

$ErrorActionPreference = 'Stop'
$smoke = Join-Path $PSScriptRoot 'Test-BrowserCapture.ps1'
$cases = @()
if ($Group -in 'targets','all') {
    foreach ($fps in 48,50,60,72,96,100,120,144,192,200) {
        $cases += @{ Name = "manual-$fps"; Options = @{ TargetFps = $fps } }
    }
}
if ($Group -in 'multipliers','all') {
    foreach ($factor in 2,3,4) {
        $cases += @{ Name = "automatic-x$factor"; Options = @{ Factor = $factor; Profile = 'auto' } }
    }
    $cases += @{ Name = 'rife-4.25-balanced'; Options = @{
        TargetFps = 50; SourceFps = 25; Model = 'rife-v4.25'; Profile = 'balanced'
    } }
    $cases += @{ Name = 'rife-4.6-quality'; Options = @{ TargetFps = 50; Profile = 'quality' } }
}
if ($Group -in 'effects','all') {
    foreach ($aspect in 'Ultrawide21By9','Cinema235','Cinema239') {
        $cases += @{ Name = "fullscreen-$aspect"; Options = @{ TargetFps = 50; Aspect = $aspect } }
    }
    $cases += @{ Name = 'automatic-black-bars'; Options = @{ TargetFps = 50; RemoveBlackBars = $true } }
    $cases += @{ Name = 'independent-upscaling'; Options = @{ UpscaleOnly = $true } }
}

$failed = @()
foreach ($test in $cases) {
    "Mode $($test.Name)"
    try {
        $options = $test.Options
        & $smoke -Ffmpeg $Ffmpeg -Fullscreen -MeasureOnly @options
    }
    catch {
        $failed += $test.Name
        "Mode $($test.Name) did not pass. $($_.Exception.Message)"
    }
}
if ($failed.Count -gt 0) { throw ('Modes requiring review: ' + ($failed -join ', ')) }
