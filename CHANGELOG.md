# Changelog

## Unreleased

Game Optimization: the application is now an **AI Game Frame Generator** instead of a video frame generator. Film-only features were removed and the engine was rebuilt around a game source.

- **GameScheduler.** New latest-frame pacing replaces the film cadence estimator and delay-line slack controller. A game has no stable cadence and no future frames, so the scheduler plans forward from each arriving frame: the newest real frame is never dropped, and a hard latency cap limits how many interpolation slots may occupy a stretch instead of delaying the real frame. Modes are 2x / 3x / 4x multiplier, a fixed FPS target, or **Match Display**.
- **Event-driven VRR presentation.** `SyncMode.Vrr` is the default: slots are spaced evenly and each frame carries its own present time, so a G-Sync or FreeSync display is driven directly instead of being quantized to vblank. **Low latency (AllowTearing)** presents without waiting for a refresh, and **VSync (Fixed)** waits for a fixed interval. The overlay is a click-through 3-buffer FlipDiscard swap chain.
- **Zero-copy TensorRT.** `D3D11CudaBridge` keeps frame analysis and flow-field synthesis on the GPU for the TensorRT path. When the bridge is unavailable the engine falls back to host copies automatically. DirectML remains the fallback for every DirectX 12 card.
- **Flow Scale.** The new **Flow scale** list offers **Automatic (Profile)** plus 50%, 65%, 75%, 85% and 100% presets; the CLI accepts `--flow-scale auto|25..100`. The flow resolution is no longer fixed.
- **High GPU priority** is enabled by default (`RaiseGpuPriority = true`) so present work is scheduled ahead of other programs. Disable it with the **High GPU priority** toggle or `--no-gpu-priority`.
- **Dual-GPU offload.** On a two-card machine, **Secondary GPU offload** in the **Graphics card** list (or `--gpu secondary`) runs inference on the second card while the display stays on the first.
- **Active-game hotkey.** **Ctrl+Alt+I** can start and stop generation directly on the foreground game when **Hotkey targets active game** is enabled. **Ctrl+Alt+H** toggles the FPS HUD live, also over the game.
- **CLI.** `InterpolatIt.Cli run` gained `--foreground`, `--sync vrr|tearing|vsync`, `--flow-scale`, `--gpu`, `--no-gpu-priority` and the zero-copy TensorRT options, alongside `--passthrough`, `--factor`, `--target-fps`, `--max-pixels` and `--hud`.
- **Removed:** browser film playback guidance, 21:9 / 2.35:1 / 2.39:1 crops and automatic black-bar removal, RTX Video upscaling, MP4 recording and the duplicate-frame filter. The window and CLI no longer expose them.
- Documentation (`README.md`, `src/QUICKSTART.txt`) was rewritten for game frame generation. Film benchmark figures are kept only as a labelled hardware baseline and are not game measurements.

## 1.2.0

- **Match display.** The new default output cadence puts a frame on every refresh of the display the video is on: 120, 144, 165, 200, 240 Hz or any other rate. A film whose rate divides the display's rate (24 FPS on 144 or 240 Hz) gets exact in-between steps. Settings from earlier versions keep a chosen fixed rate; the former automatic multiplier becomes Match display and is still available as **Source × multiplier**. The fixed rates now include the display's own rate as well.
- When the graphics card cannot keep up with the display's rate, the output steps down to every second refresh (for example 144 → 72 FPS) instead of showing late frames, and says so. After a calm minute it tries the full rate again. In a test with a deliberately overloaded card on a 200 Hz display it stepped down to 100 FPS after 13 seconds and then showed 100 of 100 frames with no late ones.
- **HDR displays.** With Windows HDR on, the picture was about three times too bright and washed out, with clipped whites (reported on an RTX 5080). The app now detects HDR on the video's display, captures 16-bit frames and scales them back with Windows' "SDR content brightness", so the picture looks as it does in the browser. Switching HDR on or off while it runs is followed within two seconds. The System block shows HDR and the brightness level. Highlights of HDR videos above SDR white are clipped.
- **Why is the output below target?** The status block now names the most likely cause: TensorRT still being prepared, a display with variable refresh, the card at its limit, another application using the card, or Windows showing fewer frames than were handed over.
- **Copy diagnostics** puts the system details, the present status and the log of the run on the clipboard, to paste into a GitHub issue. It contains no window titles, file names or user names.
- **YouTube Shorts and other busy pages.** The progress bar under a Short and similar small redraws on the page were taken for video frames until the frame pacing had locked, so it hardly ever locked and the motion followed uneven arrival times. Small redraws are now recognised by how little they change compared with the video's own frames, also when one lands where a video frame was due. Replayed on 20 seconds of Shorts captured on a 200 Hz display, the pacing stayed locked for about 17 seconds instead of 1.3; it let go only while the page scrolled to the next Short.
- Shorts whose moving part covers only a small share of the window (11%) lost the lock every time the browser delivered a frame a refresh late, because such a frame was dropped as a redraw. A frame that changes as much as the video's own frames is now kept. A browser that presents one frame late and the next early no longer costs the lock unless it happens three times within 16 frames. On a second, 48-second Shorts recording the pacing stayed locked for 25 seconds instead of 19; what remains free are videos with uneven frame times and the moments between two Shorts.
- The trace (`--trace`) says why a lock was given up.
- **Scene cuts.** At a cut the old shot used to stand still for a whole source frame (33 ms at 30 FPS) in the middle of smooth motion. The switch to the new shot now comes halfway, so the pause is split between the two shots.
- **Actual FPS** counted only the newest frame each time it read Windows' statistics, so when two frames reached the screen between two readings one was missed and the displayed rate looked up to about 10% low.
- Fixed: when a video's timing shifted by half a frame (a hiccup in the player), the picture could stop updating until frame generation was switched off and on, because every following frame was taken for a redraw between frames.
- Command line: `--target-fps display` in the app and the CLI, `--max-pixels` and `--force-16bit` in the CLI.

## 1.1.1

- Films on YouTube no longer stutter when **Ambient mode** is on. YouTube repaints a faint glow around the player about 15 times a second, and these redraws were taken for film frames: a 24 FPS film looked like 33 to 40 FPS of uneven frames, the frame pacing could not lock onto it and the delay kept growing. Such faint redraws are now skipped, also before the pacing has locked, as long as the film itself is moving. On a test pattern with the same glow the source is now detected as 24 FPS and locked, with no late frames (before: 33 to 40 FPS, unlocked).
- The test pattern tool has a `--glow` option that imitates ambient mode.

## 1.1.0

- **Benchmark button.** It opens a test window with a built-in 24 FPS test film and runs frame generation on it with fixed settings: first with the engine the app uses for playback (TensorRT on NVIDIA RTX cards when installed), then with DirectML for comparison. It takes about a minute. It shows the AI time per frame, the room left for more frames, the displayed FPS, late and dropped frames, GPU load and VRAM.
- **Share on GitHub.** The result opens as a filled-in GitHub issue in the browser. Nothing is sent by the app; you check it and submit it yourself. **Copy result** puts it on the clipboard for Reddit or forums.
- `--benchmark [dml|tensorrt]` runs the benchmark at start, for checks from the command line.

## 1.0.3

- Windows 10 support in beta. The app now starts on Windows 10 version 2004 or newer (22H2 recommended). It has not been tested on Windows 10 yet, so please report how it goes.
  - Windows 10 cannot hide the capture border, so a yellow frame may show around the captured window.
  - Everything else uses the same code as on Windows 11. Features that only Windows 11 has are skipped.

## 1.0.2

- Subtitles, player controls and the cursor no longer make the video stop and then rush ahead every few seconds. The browser redraws them between two film frames, and such a frame was taken for a film frame, which broke the frame pacing. In a 50 second test at 200 FPS with a subtitle change every 2 seconds, visible pacing errors fell from 112 to 13.
- After a hiccup the delay between sound and picture comes back down within about a minute at fixed output rates, instead of staying high for many minutes.

## 1.0.1

- TensorRT keeps the precision of every part of the model ("strongly typed"). Before, it could lower the warp to 16 bits, which turned the picture into moving black blocks on an RTX 5070 Ti once compilation finished. Networks also compile about three times faster.
- Every TensorRT network is checked on a test picture before use. One that computes wrong motion is discarded, and DirectML takes over with a message.
- `--record FILE` records the overlay from the command line.
- Networks compiled by 1.0.0 are compiled again on first use.

## 1.0.0

First public release, made with OpenAI Codex and Claude Code.

- Frame generation for any window with RIFE 4.6, 4.7, 4.9, 4.10, 4.22, 4.22 lite, 4.25, 4.25 lite and 4.26.
- TensorRT 10.14 on NVIDIA RTX cards and DirectML on every DirectX 12 card. The graphics card is detected and can be chosen.
- Automatic 2×, 3× and 4× output or a fixed rate from 48 to 200 FPS.
- Scene cut detection for dark and letterboxed films.
- Fullscreen crops, black-bar removal and optional RTX Video upscaling.
- System information, an About and licenses window, and a portable ZIP.
