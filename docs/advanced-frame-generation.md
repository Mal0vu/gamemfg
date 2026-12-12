# Advanced Frame Generation results

Measured on 2026-12-06 on Windows 11 Pro, RTX 2080 SUPER 8 GB (driver 621.47) and a 3440 × 1440, 200 Hz display. The source was a synthetic 24 FPS 1080p clip in a separate Chrome test profile. GPU and VRAM figures are board-wide and include other running applications.

## Fullscreen with TensorRT

RIFE 4.6, Automatic profile. Each case ran for about 10 seconds, and the figures are from the settled part of the run.

| Mode | Displayed FPS | Inference | Scheduled delay | GPU |
|---|---|---|---|---|
| 2× (target 50) | 50 | 3.0 ms | 55–65 ms | 20–25% |
| 60 | 60 | 3.1 ms | 60 ms | 23% |
| 3× (target 66.7) | 64 | 2.6 ms | 55–60 ms | 22% |
| 96 | 94 | 2.6 ms | 55 ms | 31% |
| 4× (target 100) | 96–100 | 2.6 ms | 54–60 ms | 30–35% |
| 120 | 119–121 | 2.5 ms | 55 ms | 33–40% |
| 144 | 143–145 | 2.4 ms | 55–60 ms | 36–42% |
| 192 | 191–192 | 2.4 ms | 55 ms | 50% |
| 200 | 199–200 | 2.4 ms | 59 ms | 50–55% |

VRAM use was 3.2–4.0 GB. Fixed targets 48, 72 and 100 have no run of their own. They lie between measured loads, and their scheduling has unit tests.

Fullscreen DirectML at 50 FPS ran for 130 seconds earlier the same day with a mean of 49.9 FPS, a minimum of 48, 5.9 ms inference and 33% GPU load. That is the longest run. The 30 minute stability test was dropped because the PC was in use.

## Other checks

- **Engine change during playback.** With an empty cache, playback ran on DirectML at mostly 47–50 FPS while TensorRT compiled, then changed over without a break.
- **Scene cuts.** A screen recording of a dark film in Comet showed the original detector missing all 11 cuts checked in 63 seconds, so RIFE blended unrelated scenes. The replacement ignores black bars and compares structure by correlation. On that recording it finds all 11 cuts with no false alarm. In a live 192 FPS run on a clip made from the same scenes it counted the expected 12 cuts in 18 seconds. The duplicate filter now starts over at a cut, so a calm scene after a busy one no longer pauses the overlay.
- **Crop.** 2.39:1 and automatic black-bar removal filled the 3440 × 1440 screen in screenshots. Captions inside a bar keep that bar visible. Detection then waits 8 seconds before zooming again.
- **Audio and picture.** Tone and flash markers, measured with DirectML, showed the picture moving about 46 ms later relative to the sound (medians of 4 and 5 markers). The scheduled delay with TensorRT is similar. The marker test was not repeated.
- **Cleanup.** The capture process ended within 0.9 seconds of closing the window, also during compilation, and no process of the application remained.
- **TensorRT download.** The files were fetched from NVIDIA's server and matched their pinned hashes.

## Limits

- Tests ran in Chrome. The user confirmed playback in Comet before the scene cut fix, at 192 FPS with TensorRT. The fix itself has not been seen in Comet yet.
- Only the RTX 2080 SUPER was available. Other NVIDIA generations, AMD and Intel cards are supported by design and untested.
- AI upscaling reported itself unavailable in its test because the driver returned an unchanged picture. RTX Video Super Resolution may need to be enabled in the NVIDIA app. Pictures above about 2560 × 1440 pixels in total, including 3440 × 1440 fullscreen, are outside its supported range.
