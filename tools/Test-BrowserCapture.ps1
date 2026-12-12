param(
    [Parameter(Mandatory = $true)][string]$Ffmpeg,
    [ValidateSet(24,25,30)][int]$SourceFps = 24,
    [ValidateSet('rife-v4.6','rife-v4.25')][string]$Model = 'rife-v4.6',
    [ValidateSet('auto','performance','balanced','quality')][string]$Profile = 'performance',
    [ValidateSet(2,3,4)][int]$Factor = 2,
    [ValidateSet(0,48,50,60,72,96,100,120,144,192,200)][int]$TargetFps = 0,
    [ValidateSet('Off','Ultrawide21By9','Cinema235','Cinema239')][string]$Aspect = 'Off',
    [switch]$RemoveBlackBars,
    [switch]$Fullscreen,
    [switch]$ForceLauncher,
    [switch]$Speech,
    [switch]$Upscale,
    [switch]$UpscaleOnly,
    [switch]$MeasureOnly,
    [string]$AvProbe,
    [int]$SustainSeconds = 0,
    [double]$MinimumOutputFps = 40
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class CaptureSmokeDesktop {
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr window, IntPtr after,
        int x, int y, int width, int height, uint flags);
    [DllImport("kernel32.dll")] public static extern uint SetThreadExecutionState(uint flags);
}
'@
$root = Split-Path -Parent $PSScriptRoot
$testId = [guid]::NewGuid().ToString('N').Substring(0, 10)
$title = "AVFG Browser Smoke $testId"
$case = Join-Path $root ".work/browser-$testId"
New-Item $case -ItemType Directory | Out-Null
$chrome = Join-Path $env:ProgramFiles 'Google/Chrome/Application/chrome.exe'
if (-not (Test-Path -LiteralPath $chrome)) { throw 'Google Chrome is required for this smoke test.' }

function Wait-Until([string]$ConditionName, [scriptblock]$Condition, [int]$Seconds = 12) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        $result = & $Condition
        if ($result) { return $result }
        Start-Sleep -Milliseconds 200
    } while ($clock.Elapsed.TotalSeconds -lt $Seconds)
    throw "Timed out waiting for $ConditionName."
}

function Start-TestVideo([string]$BrowserProfilePath) {
    $portFile = Join-Path $BrowserProfilePath 'DevToolsActivePort'
    $port = Wait-Until 'the isolated Chrome debugging port' {
        if (Test-Path -LiteralPath $portFile) { Get-Content -LiteralPath $portFile -TotalCount 1 }
    }
    $pageTarget = Wait-Until 'the isolated test page' {
        $targets = Invoke-RestMethod "http://127.0.0.1:$port/json/list"
        $targets | Where-Object { $_.type -eq 'page' -and $_.url -like 'file:*/index.html' } | Select-Object -First 1
    }
    $address = [uri]$pageTarget.webSocketDebuggerUrl
    if (-not $address.IsLoopback) { throw 'Expected a loopback browser debugging address.' }
    $socket = [Net.WebSockets.ClientWebSocket]::new()
    $timeout = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(12))
    try {
        $null = $socket.ConnectAsync($address, $timeout.Token).GetAwaiter().GetResult()
        $message = @{
            id = 1
            method = 'Runtime.evaluate'
            params = @{
                userGesture = $true
                awaitPromise = $true
                returnByValue = $true
                expression = '(async () => { const video = document.querySelector("video"); window.focus(); await video.play(); const start = video.getVideoPlaybackQuality().totalVideoFrames; await new Promise(resolve => setTimeout(resolve, 750)); return {time: video.currentTime, paused: video.paused, muted: video.muted, newFrames: video.getVideoPlaybackQuality().totalVideoFrames - start, visibility: document.visibilityState}; })()'
            }
        } | ConvertTo-Json -Compress -Depth 4
        $bytes = [Text.Encoding]::UTF8.GetBytes($message)
        $null = $socket.SendAsync([ArraySegment[byte]]::new($bytes), 'Text', $true, $timeout.Token).GetAwaiter().GetResult()
        $buffer = [byte[]]::new(8192)
        $response = $socket.ReceiveAsync([ArraySegment[byte]]::new($buffer), $timeout.Token).GetAwaiter().GetResult()
        $reply = [Text.Encoding]::UTF8.GetString($buffer, 0, $response.Count) | ConvertFrom-Json
        $state = $reply.result.result.value
        if (-not $state -or $state.paused -or $state.muted -or $state.newFrames -lt 5) {
            throw "Chrome playback did not advance with audio enabled. $($reply | ConvertTo-Json -Depth 6 -Compress)"
        }
    }
    finally {
        $socket.Dispose()
        $timeout.Dispose()
    }
}

$clip = Join-Path $case 'motion.mp4'
if ($Speech -or $AvProbe) {
    $speechFile = Join-Path $case 'narration.wav'
    $voice = New-Object -ComObject SAPI.SpVoice
    $stream = New-Object -ComObject SAPI.SpFileStream
    $stream.Open($speechFile, 3, $false)
    try {
        $voice.AudioOutputStream = $stream
        $voice.Rate = -1
        $null = $voice.Speak(('The window keeps playing while the picture is processed. Look for each white marker as the tone begins. The browser continues to show these captions. ' * 3), 0)
    }
    finally { $stream.Close() }
    $visual = 'drawbox=x=825:y=445:w=270:h=145:color=black:t=fill,drawbox=x=825:y=445:w=270:h=145:color=white:t=fill:enable=(1+sgn(0.18-(t-3*floor(t/3))))/2'
    $sound = 'aevalsrc=0.08*sin(2*PI*1800*t)*(1+sgn(0.18-(t-3*floor(t/3)))):sample_rate=48000'
    & $Ffmpeg -v error -y -f lavfi -i "testsrc2=s=1920x1080:r=$SourceFps" -stream_loop -1 -i $speechFile -f lavfi -i $sound -vf $visual -filter_complex '[1:a]volume=0.14[speech];[speech][2:a]amix=inputs=2:normalize=0[a]' -map '0:v' -map '[a]' -t 36 -c:v libx264 -preset ultrafast -pix_fmt yuv420p -c:a aac $clip
} else {
    $video = "testsrc2=s=1920x1080:r=$SourceFps"
    if ($RemoveBlackBars) { $video = "testsrc2=s=1600x680:r=$SourceFps,pad=1920:1080:160:200:black" }
    & $Ffmpeg -v error -y -f lavfi -i $video -f lavfi -i 'sine=frequency=440:sample_rate=48000' -t 18 -c:v libx264 -preset ultrafast -pix_fmt yuv420p -c:a aac $clip
}
if ($LASTEXITCODE -ne 0) { throw 'Could not generate the synthetic test media.' }
$page = Join-Path $case 'index.html'
$captionScript = if ($Speech -or $AvProbe) {
    '<script>const text=document.querySelector("video").addTextTrack("subtitles","Test captions","en"); text.mode="showing"; for(let i=0;i<36;i+=6){text.addCue(new VTTCue(i,i+2,"The window keeps playing while the picture is processed."));text.addCue(new VTTCue(i+2,i+4,"Look for each white marker as the tone begins."));text.addCue(new VTTCue(i+4,i+6,"The browser continues to show these captions."));}</script>'
} else { '' }
Set-Content -LiteralPath $page -Encoding UTF8 -Value @"
<!doctype html>
<title>$title</title>
<style>html,body{height:100%;margin:0;background:#000}video{display:block;width:100%;height:100%;object-fit:contain}</style>
<video autoplay loop controls playsinline src="motion.mp4"></video>
$captionScript
"@

$browser = $null
$launcher = $null
$capture = $null
$log = Join-Path $case 'capture.log'
Write-Output "Test artifacts $case"
try {
    if ($SustainSeconds -gt 0) { $null = [CaptureSmokeDesktop]::SetThreadExecutionState(0x80000002L) }
    $uri = ([uri]$page).AbsoluteUri
    $browserProfile = Join-Path $case 'chrome-profile'
    $browserArgs = @(
        "--user-data-dir=`"$browserProfile`"", "--app=`"$uri`"", '--no-first-run',
        '--no-default-browser-check', '--disable-background-mode', '--disable-background-networking',
        '--disable-component-update', '--autoplay-policy=no-user-gesture-required', '--remote-debugging-port=0',
        '--window-position=30,40', '--window-size=1620,940'
    )
    if ($Fullscreen) { $browserArgs += '--start-fullscreen' }
    $browser = Start-Process $chrome -ArgumentList $browserArgs -PassThru
    Wait-Until 'the isolated Chrome video window' {
        $browser.Refresh()
        $browser.MainWindowHandle -ne [IntPtr]::Zero -and $browser.MainWindowTitle -like "*$title*"
    } 25 | Out-Null
    Start-TestVideo $browserProfile
    if ($AvProbe) {
        if (-not $Fullscreen) { throw 'The A/V probe expects the marker at its fullscreen desktop coordinates.' }
        Write-Output 'A/V without overlay'
        & $AvProbe --av-process $browser.Id --seconds 13
        if ($LASTEXITCODE -ne 0) { throw 'The baseline A/V probe did not pair enough markers.' }
    }

    $sessionArgs = @(
        '--no-settings', '--start-on-title', "`"$title`"", '--log', "`"$log`"",
        '--pacing-log', ('"' + (Join-Path $case 'pacing.csv') + '"'), '--exit-after', ($SustainSeconds + 180),
        '--model', $Model, '--factor', $Factor, '--profile', $Profile
    )
    if ($TargetFps) { $sessionArgs += @('--target-fps', $TargetFps) }
    if ($Upscale) { $sessionArgs += '--upscale' }
    if ($UpscaleOnly) { $sessionArgs += '--upscale-only' }
    if ($Aspect -ne 'Off') { $sessionArgs += @('--aspect', $Aspect) }
    if ($RemoveBlackBars) { $sessionArgs += '--remove-black-bars' }
    $launcher = Start-Process (Join-Path $root 'AIVideoFrameGeneration.exe') -PassThru -ArgumentList $sessionArgs
    $owned = Wait-Until 'the capture worker in the launcher job' {
        Get-CimInstance Win32_Process -Filter "ParentProcessId = $($launcher.Id) AND Name = 'AIVideoFrameGeneration.Capture.exe'"
    }
    $capture = Get-Process -Id $owned.ProcessId
    Wait-Until 'the capture dashboard' {
        $capture.Refresh()
        $capture.MainWindowHandle -ne [IntPtr]::Zero
    } | Out-Null
    if ($Fullscreen -or $SustainSeconds -gt 0) {
        # Keep the sample point in the center of the test video visible.
        $null = [CaptureSmokeDesktop]::SetWindowPos($capture.MainWindowHandle, [IntPtr]::Zero, 40, 100, 0, 0, 0x15)
    }
    $samples = Wait-Until 'five GPU interpolation samples' {
        if (-not (Test-Path -LiteralPath $log)) { return }
        $lines = @(Get-Content -LiteralPath $log)
        $errorLine = $lines | Where-Object { $_ -match 'pipeline failed|start failed|presenter failed|unhandled' } | Select-Object -First 1
        if ($errorLine) { throw $errorLine }
        if ($UpscaleOnly) {
            $unavailable = $lines | Where-Object { $_ -match '\| RTX VSR unavailable:' } | Select-Object -Last 1
            if ($unavailable) { throw $unavailable }
            $active = @($lines | Where-Object { $_ -match 'Showing processed window' -and $_ -match '\| RTX VSR [0-9]+x[0-9]+ -> ' })
            if ($active.Count -ge 5) { $active | Select-Object -Last 5 }
            return
        }
        $active = @($lines | Where-Object { $_ -match 'Frame Generation on.*DirectML' })
        if ($Fullscreen) { $active = @($active | Where-Object { $_ -match '3440x1440' }) }
        if ($active.Count -ge 7) { $active | Select-Object -Last 5 }
    } 32
    $actual = @()
    foreach ($line in $samples) {
        if ($UpscaleOnly) { continue }
        if ($line -notmatch 'source ([0-9.]+) generated ([0-9.]+) actual ([0-9.]+)') { throw "Missing rates: $line" }
        if ([Math]::Abs([double]$Matches[1] - $SourceFps) -gt 3 -or [double]$Matches[2] -lt 3) {
            throw "Unexpected source/generated rate: $line"
        }
        $actual += [double]$Matches[3]
    }
    if (-not $MeasureOnly -and -not $UpscaleOnly -and ($actual | Measure-Object -Average).Average -lt $MinimumOutputFps) {
        throw "Sustained output fell below $MinimumOutputFps FPS. See $log"
    }
    $samples
    if ($AvProbe) {
        Write-Output 'A/V with overlay'
        & $AvProbe --av-process $browser.Id --seconds 13
        if ($LASTEXITCODE -ne 0) { throw 'The overlay A/V probe did not pair enough markers.' }
    }

    if ($SustainSeconds -gt 0) {
        $sustained = [Diagnostics.Stopwatch]::StartNew()
        $baselineLines = @(Get-Content -LiteralPath $log).Count
        $nextReport = 60
        while ($sustained.Elapsed.TotalSeconds -lt $SustainSeconds) {
            if ($capture.HasExited -or $launcher.HasExited -or $browser.HasExited) { throw 'A stability-test process exited early.' }
            if ($sustained.Elapsed.TotalSeconds -ge $nextReport) {
                Write-Output ("Stability test elapsed {0:F0} s" -f $sustained.Elapsed.TotalSeconds)
                $nextReport += 60
            }
            Start-Sleep -Seconds 3
        }
        $logged = @(Get-Content -LiteralPath $log | Select-Object -Skip $baselineLines)
        $frames = @($logged | Where-Object { $_ -match 'Frame Generation on.*DirectML' })
        $rates = @($frames | ForEach-Object { if ($_ -match 'actual ([\d.]+)') { [double]$Matches[1] } })
        if ($rates.Count -lt [Math]::Floor($SustainSeconds * 0.80)) {
            throw 'Too many seconds lacked confirmed interpolation output. See the stability log.'
        }
        $average = ($rates | Measure-Object -Average).Average
        if ($average -lt $MinimumOutputFps) { throw "Stability test averaged only $average FPS." }
        "Stability test passed {0:F0} seconds, {1} confirmed samples, mean {2:F2} FPS" -f $sustained.Elapsed.TotalSeconds,$rates.Count,$average
    }

    if ($ForceLauncher) {
        $launcher.Kill()
    }
    elseif ($MeasureOnly -or $AvProbe -or $SustainSeconds -gt 0 -or $UpscaleOnly) {
        $capture.Refresh()
        if (-not $capture.CloseMainWindow()) { throw 'Could not send the close request.' }
    }
    else {
        $capture.Refresh()
        $window = [Windows.Automation.AutomationElement]::FromHandle($capture.MainWindowHandle)
        $find = [Windows.Automation.PropertyCondition]::new(
            [Windows.Automation.AutomationElement]::NameProperty, 'Turn Frame Generation off')
        $control = $window.FindFirst([Windows.Automation.TreeScope]::Descendants, $find)
        if (-not $control) { throw 'The Frame Generation off button was unavailable.' }
        $control.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        Wait-Until 'capture and inference release' {
            Select-String -Quiet -SimpleMatch 'capture and inference released' -LiteralPath $log
        } | Out-Null
        if ($browser.HasExited) { throw 'The browser exited when interpolation was switched off.' }
        Start-TestVideo $browserProfile
        $find = [Windows.Automation.PropertyCondition]::new(
            [Windows.Automation.AutomationElement]::NameProperty, 'Turn Frame Generation on')
        $control = $window.FindFirst([Windows.Automation.TreeScope]::Descendants, $find)
        if (-not $control) { throw 'The Frame Generation on button was unavailable after stopping.' }
        $control.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        Wait-Until 'RIFE to resume before window close' {
            $lines = @(Get-Content -LiteralPath $log)
            $lastStart = ($lines | Select-String -SimpleMatch 'start:' | Select-Object -Last 1).LineNumber
            $lastRelease = ($lines | Select-String -SimpleMatch 'capture and inference released' | Select-Object -Last 1).LineNumber
            $lastStart -gt $lastRelease -and @($lines | Select-Object -Skip $lastStart |
                Where-Object { $_ -match 'Frame Generation on.*DirectML' }).Count -gt 0
        } 25 | Out-Null
        if (-not $capture.CloseMainWindow()) { throw 'Could not send the close request.' }
    }
    if (-not $launcher.WaitForExit(9000) -or -not $capture.WaitForExit(3000)) {
        throw 'A capture process survived shutdown.'
    }
    if ($browser.HasExited) { throw 'The browser exited with the capture job.' }
    "Capture lifecycle passed. Log $log"
}
finally {
    if ($SustainSeconds -gt 0) { $null = [CaptureSmokeDesktop]::SetThreadExecutionState(0x80000000L) }
    if ($launcher -and -not $launcher.HasExited) {
        $launcher.Kill()
        $null = $launcher.WaitForExit(5000)
    }
    if ($browser -and -not $browser.HasExited) {
        $null = $browser.CloseMainWindow()
        if (-not $browser.WaitForExit(5000)) { $browser.Kill() }
    }
}
