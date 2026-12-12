# Creates the portable ZIP to pass on. Personal settings, caches and NVIDIA's TensorRT files (data/) stay out of it.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$folder = Join-Path $root ('.work/package-' + [guid]::NewGuid().ToString('N'))
$app = Join-Path $folder 'AIVideoFrameGeneration'
$zip = Join-Path $root 'dist/AIVideoFrameGeneration-portable.zip'
New-Item -ItemType Directory -Force $app, (Split-Path -Parent $zip) | Out-Null
try {
    Copy-Item (Join-Path $root 'AIVideoFrameGeneration.exe'), (Join-Path $root 'src/QUICKSTART.txt'), (Join-Path $root 'THIRD-PARTY-NOTICES.txt'), (Join-Path $root 'LICENSE') $app
    New-Item -ItemType Directory (Join-Path $app 'runtime') | Out-Null
    Copy-Item (Join-Path $root 'runtime/FrameGeneration') (Join-Path $app 'runtime') -Recurse
    Get-ChildItem $app -Recurse -Filter *.pdb | Remove-Item
    if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::CreateFromDirectory($app, $zip, 'Optimal', $true)
}
finally { Remove-Item -LiteralPath $folder -Recurse -Force }
Get-Item $zip | Select-Object FullName, Length
