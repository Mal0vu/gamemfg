@echo off
if not exist "%~dp0AIVideoFrameGeneration.exe" (
    echo AIVideoFrameGeneration.exe is missing. Run tools\Build.ps1 to rebuild it.
    pause
    exit /b 1
)
start "" "%~dp0AIVideoFrameGeneration.exe"
