# Window capture milestone

The application selects a running window and renders a click-through overlay using the Interpolate-it capture, RIFE and presentation pipeline. Windows Graphics Capture and D3D11 own capture and presentation. The packaged DirectML provider runs the FP16 networks on the same NVIDIA adapter. The application disables ONNX Runtime CPU fallback for inference.

## Windows validation

Test host on 2026-12-06. Windows 11 Pro x64, Ryzen 5 5600X, RTX 2080 SUPER with 8 GiB VRAM and driver 621.47, 3440 × 1440 at 200 Hz.

The browser smoke tests use a synthetic 1920 × 1080 motion clip with audio in a separate Chrome process. The test verifies video motion with audio enabled in the test page, and samples the runtime's capture and presentation counters.

| Chrome case | Model | Overlay results |
|---|---|---|
| 24 FPS source, windowed | RIFE 4.6 | About 49–50 FPS on a 50 FPS display-synchronous target. Roughly 4–5 ms inference per generated frame. |
| 24 FPS source, 3440 × 1440 fullscreen | RIFE 4.6 | 49.0–49.9 FPS presented, 43.1–45.3 generated FPS, 4.5–4.8 ms inference and 71.6 ms scheduled picture delay. |
| 25 FPS source, windowed | RIFE 4.25 | 49.0–49.9 FPS presented, 23.4–24.2 generated FPS, 8.1–8.6 ms inference and 45–50 ms scheduled picture delay. |

The windowed tests exercised ON, OFF, browser playback after OFF, ON again and closing the application with an active session. The fullscreen test also exercises termination of the launcher while the capture child is active. The browser test process survives capture shutdown. The imported timing suite passed 94 tests.

The displayed delay measures the engine's scheduling offset relative to the source video. The browser retains its audio pipeline. Independent end-to-end audio-to-display measurements are still pending. If Chrome stops rendering a covered or inactive window, bring the source window back into view.

## Follow-up

See [Advanced Frame Generation results](advanced-frame-generation.md) for the follow-up work and its remaining gaps.
