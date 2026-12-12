# AI Game Frame Generator

Real-time AI frame generation for games on Windows. Pick the game window, and RIFE synthesizes the in-between frames on your graphics card while a click-through overlay presents them in the same place. The game keeps its own input, sound and timing; nothing is injected into it and everything runs locally.

[**Download the latest release**](https://github.com/bozsi-debug/AiFrameGenerator/releases/latest) · [Quick start](#quick-start) · [Command line](#command-line) · [Build from source](#build-from-source) · [Known limits](#known-limits) · [License](LICENSE)

> **Milestone 5** turns the former video player into a game frame generator: a latest-frame scheduler with no delay-line slack, event-driven VRR presentation, a zero-copy TensorRT path, Flow Scale control, high GPU scheduling priority and optional dual-GPU offload.

## Features

- **Game-first pacing.** `GameScheduler` plans output from the newest captured frame instead of estimating a film cadence. There is no frame-delay slack to build up: when a new game frame arrives, the stretch to it is spread over as many refreshes as the chosen mode allows, and the newest real frame is never dropped. Output can be a **2x / 3x / 4x** multiplier (**2×** is the default for a fresh game setup), **Match Display** (every refresh), or a **fixed FPS** target up to the display's rate.
- **Event-driven presentation.** **VRR / G-Sync** is the default (`SyncMode.Vrr`): output frames are timed evenly and handed to the display instead of being quantized to fixed vblank instants. **Low latency (AllowTearing)** presents without waiting for a refresh and has the least delay. **VSync (Fixed)** waits for a fixed refresh interval.
- **Click-through overlay.** The result is shown by a 3-buffer FlipDiscard swap chain placed over the game window, also in borderless fullscreen. **Ctrl+Alt+I** starts and stops generation, **Ctrl+Alt+H** toggles the FPS HUD.
- **Zero-copy TensorRT on NVIDIA RTX.** On an RTX card, TensorRT runs the network while `D3D11CudaBridge` keeps frame analysis and flow-field synthesis on the GPU, avoiding host round trips. If the bridge cannot be used, the engine falls back to host copies automatically. Every other DirectX 12 card uses DirectML.
- **Flow Scale.** Choose how much of the window resolution motion estimation works on: **Automatic (Profile)**, or 50%, 65%, 75%, 85% and 100% presets in the window; the CLI accepts `--flow-scale auto|25..100`. A smaller flow is faster and uses less memory; 100% estimates on the native picture.
- **High GPU priority by default.** The app asks the GPU scheduler to run its work ahead of other programs, so generated frames are not shown a refresh late (`RaiseGpuPriority = true`). Turn it off with the **High GPU priority** toggle or `--no-gpu-priority`.
- **Dual-GPU offload.** On a machine with two cards, **Secondary GPU offload** in the **Graphics card** list runs inference on the second card while the display stays on the first. The CLI equivalent is `--gpu secondary`.
- **Active-game hotkey.** With **Hotkey targets active game** enabled, **Ctrl+Alt+I** starts or stops generation directly on the foreground game, without choosing it in the list first.
- **Live HUD.** **Ctrl+Alt+H** toggles a readout of the game, generated and output rate in the top-left corner of the covered window. The same numbers are in the main window.
- **Optional scene-change detection.** Off by default for games, because a hard restart at cuts costs a little speed. Turn it on if fast cuts in a game blend visibly.
- **Headless CLI.** `InterpolatIt.Cli run` drives the same engine from a terminal for verification and scripting.
- **Leaves no trace.** No background service and no startup entry. Closing the window ends every process it started.

## Quick start

1. Download `AIVideoFrameGeneration-portable.zip` from the [releases](https://github.com/bozsi-debug/AiFrameGenerator/releases/latest) and extract the whole file to a normal folder.
2. Start your game in **windowed** or **borderless fullscreen** mode.
3. Double-click `AIVideoFrameGeneration.exe`. The name is kept from earlier releases; the program is not signed, so Windows may warn about an unknown publisher. Click **More info**, then **Run anyway**.
4. Choose the game window under **Source window** and click **Start frame generation**. **Ctrl+Alt+I** does the same, and targets the active game when **Hotkey targets active game** is on.
5. **Output mode** starts on **Multiplier** with **2×**. Keep it, pick 3× or 4×, or choose **Match display** or a fixed FPS target if you prefer. Leave **Presentation** on **VRR / G-Sync** if your display supports it.
6. On an NVIDIA RTX card, click **Download TensorRT from NVIDIA** once for the zero-copy fast path. It comes directly from NVIDIA under NVIDIA's license.
7. Optional: click **Benchmark** to measure the card and **Share on GitHub…** to add the result to the shared list.

The first time a model and picture size are used with TensorRT, the network is compiled for your card. This takes one to two minutes in the background, and generation keeps running on DirectML meanwhile.

## Requirements

| | |
|---|---|
| Windows | Windows 11 24H2 or newer, 64-bit. Windows 10 22H2 is in beta: it should work, but it has not been tested. |
| Graphics | A DirectX 12 graphics card. TensorRT needs an NVIDIA RTX card of the 20, 30, 40 or 50 series. |
| Display | A VRR / G-Sync / FreeSync display is recommended for the default presentation mode; fixed-refresh displays work with VSync or AllowTearing. |
| Disk | 400 MB, plus about 600 MB for TensorRT |

## Command line

The engine ships a headless host, `InterpolatIt.Cli`. The `run` command covers a window, or takes the game in front, and needs a target:

```text
InterpolatIt.Cli run --title TEXT | --hwnd 0xHEX | --foreground
                   [--passthrough]               capture -> overlay, no AI
                   [--factor 2|3|4] [--model ID] [--backend nv|dml|cpu]
                   [--target-fps N|display]
                   [--max-pixels N]              largest inference size (default 1280x704)
                   [--flow-scale auto|25..100]
                   [--gpu auto|secondary|index|name]
                   [--no-gpu-priority]
                   [--sync vrr|tearing|vsync]    VRR is the default
                   [--hud] [--seconds S] [--log FILE] [--quiet]
                   [--tensorrt DIR [--cache DIR]]
```

`--passthrough` measures capture and presentation without AI, which is useful when checking whether a frame drop comes from the game, the capture or the overlay. `--seconds` bounds a run, and `--log` writes the pacing details for a bug report.

## Measured baseline reference

The numbers below were measured in earlier releases on **film content**, not on games, and are kept only as a hardware baseline for an RTX 2080 SUPER with a 3440 × 1440, 200 Hz display, RIFE 4.6 and TensorRT:

| Output | Displayed FPS | Inference | GPU load |
|---|---|---|---|
| 2× from 24 FPS | 50 | 3.0 ms | 20–25% |
| 120 FPS | 119–121 | 2.5 ms | 33–40% |
| 200 FPS | 199–200 | 2.4 ms | 50–55% |

They are **not** game benchmarks. See [the measurements](docs/advanced-frame-generation.md), [TensorRT against DirectML](docs/tensorrt-benchmark.md) and [the model comparison](docs/store-readiness.md#models) for how they were taken, and [the benchmark results](docs/benchmarks.md) for shared cards. Run **Benchmark** on your own machine for a number that applies to your hardware.

## Known limits

- A game in **exclusive fullscreen** cannot be captured. Use **borderless windowed** (or windowed) mode.
- Windows Graphics Capture cannot read **anti-cheat protected** or **DRM protected** windows. Such games refuse capture, and nothing is injected to work around it.
- The TensorRT runtime and the ONNX RIFE models are **downloaded separately**; they are not part of this repository or the portable ZIP. TensorRT is fetched from NVIDIA only when you ask for it.
- On a **single-GPU** machine, capture, inference and presentation all run on the primary GPU. Secondary GPU offload only appears when a second card is present.
- Match Display is bounded by the display's refresh rate, and a fixed target above it is clamped. When the card cannot keep up, `GameScheduler` drops excess interpolation slots at its latency cap so real frames are always shown, skips generated slots that are already overdue, and — with **Automatic** profile and **Flow scale: Automatic** — lowers the inference pixel budget.
- Integer multipliers produce the most even motion. Fractional ratios alternate between neighbouring slot counts.
- HDR capture is passed through when Windows HDR is on; highlights above SDR white are clipped.

## Build from source

You need Windows 11 and PowerShell. The .NET 10 SDK is used from a portable folder, nothing is installed. Downloads and their checksums are listed in [docs/components.md](docs/components.md).

```powershell
git clone https://github.com/bozsi-debug/AiFrameGenerator.git
cd AiFrameGenerator
powershell -NoProfile -ExecutionPolicy Bypass -File tools/Build.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File tools/Package.ps1
```

`tools/Build.ps1` publishes the engine into `runtime/FrameGeneration` and builds the launcher as `AIVideoFrameGeneration.exe` in the repository root. `tools/Package.ps1` produces `dist/AIVideoFrameGeneration-portable.zip`. The executable name is unchanged from earlier releases.

`engine/` contains the capture, inference, timing and presentation engine, with unit tests in `engine/tests`. `src/` contains the launcher, which keeps the engine in a Windows job object so that it always ends with the window. `tools/` contains the build, packaging, test and model conversion scripts.

## Credits

- [Interpolate-it](https://github.com/Erik84/Interpolate-it) by Erik Robberts, the engine this application is based on. MIT.
- [Practical-RIFE](https://github.com/hzwer/Practical-RIFE) by hzwer, the RIFE networks and weights. MIT.
- [vs-rife](https://github.com/HolyWu/vs-rife) by HolyWu, network definitions and the weight mirror. MIT.
- [ONNX Runtime](https://github.com/microsoft/onnxruntime), Windows ML, DirectML, .NET and [Vortice.Windows](https://github.com/amerkoleci/Vortice.Windows).

The full list with all license texts is in [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt). TensorRT is NVIDIA's proprietary software and is not part of this repository or the download. The program fetches it from NVIDIA only when you ask for it.

## License

[MIT](LICENSE). Not affiliated with NVIDIA, Microsoft or the makers of any game, anti-cheat or DRM product.
