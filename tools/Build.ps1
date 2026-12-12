param([switch]$NoRestore)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$engine = Join-Path $root 'engine'
$work = Join-Path $root '.work'
$sdk = Join-Path $work 'dotnet/dotnet.exe'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
if (-not (Test-Path -LiteralPath $sdk -PathType Leaf)) {
    throw 'Extract the pinned .NET 10 SDK into .work/dotnet. See README.md.'
}
# The registry says which models are available. Each one must be the file that was tested.
$registry = Get-Content -Raw -LiteralPath (Join-Path $engine 'src/InterpolatIt.Core/Inference/rife-models.json') | ConvertFrom-Json
foreach ($model in $registry.models | Where-Object status -eq 'available') {
    $file = Join-Path $engine ('models/' + $model.files.fp16.path)
    if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { throw "Missing $($model.files.fp16.path) in engine/models. See docs/components.md." }
    if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $model.files.fp16.sha256) { throw "$($model.files.fp16.path) differs from the registry." }
}
$env:DOTNET_CLI_HOME = Join-Path $work 'dotnet-home'
$env:NUGET_PACKAGES = Join-Path $work 'nuget'
$env:NUGET_HTTP_CACHE_PATH = Join-Path $work 'nuget-http'
$env:NUGET_PLUGINS_CACHE_PATH = Join-Path $work 'nuget-plugins'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$staged = Join-Path $work ('publish-' + [guid]::NewGuid().ToString('N'))
[string[]]$restore = if ($NoRestore) { '--no-restore' } else { '--source', 'https://api.nuget.org/v3/index.json' }
Push-Location $engine
try {
    & $sdk publish src/InterpolatIt.App/InterpolatIt.App.csproj -c Release -r win-x64 --self-contained true --disable-build-servers -o $staged @restore
    if ($LASTEXITCODE -ne 0) { throw 'Capture runtime build failed.' }
}
finally { Pop-Location }

$notices = Join-Path $staged 'licenses'
New-Item -ItemType Directory -Force $notices | Out-Null
Copy-Item -LiteralPath (Join-Path $engine 'LICENSE') -Destination (Join-Path $notices 'Interpolate-it-LICENSE.txt')
Copy-Item -LiteralPath (Join-Path $work 'dotnet/LICENSE.txt') -Destination (Join-Path $notices 'dotnet-LICENSE.txt')
Copy-Item -LiteralPath (Join-Path $work 'dotnet/ThirdPartyNotices.txt') -Destination (Join-Path $notices 'dotnet-ThirdPartyNotices.txt')
$winml = Join-Path $env:NUGET_PACKAGES 'microsoft.windows.ai.machinelearning/2.5.96'
Copy-Item -LiteralPath (Join-Path $winml 'license.txt') -Destination (Join-Path $notices 'Windows-ML-Runtime-license.txt')
Copy-Item -LiteralPath (Join-Path $winml 'ThirdPartyNotices.txt') -Destination (Join-Path $notices 'Windows-ML-Runtime-ThirdPartyNotices.txt')

$manifest = Join-Path $root 'src/app.manifest'
$temporaryLauncher = Join-Path $work 'AIVideoFrameGeneration.exe'
$launcher = Join-Path $root 'AIVideoFrameGeneration.exe'
& $compiler /nologo /target:winexe /platform:x64 /optimize+ /warnaserror+ "/out:$temporaryLauncher" "/win32manifest:$manifest" /reference:System.Windows.Forms.dll (Join-Path $root 'src/Program.cs') (Join-Path $root 'src/ProcessJob.cs')
if ($LASTEXITCODE -ne 0) { throw 'Launcher build failed.' }

$runtime = Join-Path $root 'runtime/FrameGeneration'
$previous = Join-Path $work ('previous-runtime-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force (Split-Path -Parent $runtime) | Out-Null
if (Test-Path -LiteralPath $runtime) { Move-Item -LiteralPath $runtime -Destination $previous }
try {
    Move-Item -LiteralPath $staged -Destination $runtime
    Copy-Item -LiteralPath $temporaryLauncher -Destination $launcher -Force
}
catch {
    if (Test-Path -LiteralPath $runtime) { Move-Item -LiteralPath $runtime -Destination $staged }
    if (Test-Path -LiteralPath $previous) { Move-Item -LiteralPath $previous -Destination $runtime }
    throw
}
Write-Output $launcher
