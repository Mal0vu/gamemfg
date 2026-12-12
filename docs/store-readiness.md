# Store readiness

Groundwork for a free Microsoft Store release. State of 2026-12-07, measured on an RTX 2080 SUPER, driver 621.47, 3440 × 1440 at 200 Hz.

## Audit

- **Code.** C# on .NET 10 with WPF, plus a small .NET Framework launcher that holds the worker in a Job Object. `engine/src` has `Timing` (pacing), `Core` (capture, Direct3D 11, inference, overlay), `App` and `Cli`. The engine derives from Interpolate-it (MIT).
- **Models.** One ONNX file per network in `runtime/FrameGeneration/models`, opened with a fixed picture size. The files return motion and a mask, and a shader composes the picture.
- **Engines.** DirectML runs through ONNX Runtime 1.28.3 and DirectML 1.15.4, both from Windows ML 2.5.96. TensorRT is the **classic TensorRT 10.14.1.48**, called directly through its C++ interfaces. It is neither the ONNX Runtime TensorRT provider nor TensorRT for RTX.
- **Choice.** Automatic uses TensorRT on a supported RTX card once it is installed. DirectML runs otherwise, and also while TensorRT compiles.
- **TensorRT files.** `nvinfer_10.dll`, `nvonnxparser_10.dll` and one `nvinfer_builder_resource_smXX_10.dll` in `data/tensorrt`, 566 MB here. They are downloaded by the user and are not in the portable ZIP.
- **Cache.** Compiled networks are in `data/capture/cache/tensorrt`, about 12 MB each. The name holds model hash, size, GPU, TensorRT version and optimization level.
- **Origin of the models before this work.** RIFE 4.6 and 4.25 from the Interpolate-it 1.1.1 release.

## Done

- **Registry.** `rife-models.json` in `Core` is the only model list. Interface, engine, build and tests read it. `tools/convert_rife.py` converts missing models and records the result. Weights are the Practical-RIFE ones from the vs-rife mirror, pinned by SHA-256. Practical-RIFE's own Google Drive files were not compared with the mirror.
- **Interface.** Model list with hints, a System block, and an About and licenses window. Hints exist in English and Hungarian. English is the default, and `"Language": "hu"` in `data/capture/settings.json` selects Hungarian.
- **Hardware.** RTX cards are offered TensorRT. GTX 10 and 16, AMD and Intel get DirectML only. GTX 16 cards could use TensorRT in the previous build. `SystemReport` holds the same data as JSON for a later report feature.
- **Log.** Each start writes `data/capture/last-session.log` with a line every 5 seconds while processing. It stays on the PC.

## Models

All nine are available. Each matched the original network in PyTorch and passed a load and one-inference test on both engines. The times are for a single first inference, so they vary between runs.

| RIFE | TensorRT load | TensorRT inference | DirectML inference | At a fixed output rate |
|---|---|---|---|---|
| 4.6 (default) | 137 ms | 2.4 ms | 4.7 ms | runs itself |
| 4.7 | 56 ms | 4.3 ms | 6.9 ms | runs itself |
| 4.9 | 46 ms | 3.4 ms | 6.9 ms | **4.6 runs instead** |
| 4.10 | 46 ms | 3.9 ms | 8.9 ms | **4.6 runs instead** |
| 4.22 | 63 ms | 4.8 ms | 9.7 ms | **4.6 runs instead** |
| 4.22 lite | 59 ms | 3.5 ms | 7.5 ms | **4.6 runs instead** |
| 4.25 | 87 ms | 4.5 ms | 8.3 ms | **4.6 runs instead** |
| 4.25 lite (640 × 384) | 74 ms | 4.3 ms | 7.2 ms | runs itself |
| 4.26 | 68 ms | 5.0 ms | 8.9 ms | **4.6 runs instead** |

Other sizes are 768 × 320. The first TensorRT compilation took 45–101 seconds per model. The lite versions are lighter than their full versions and still slower than 4.6.

The replacement is the existing pacing rule and was left unchanged. Most versions return the nearest real frame when the wanted moment is within about 5% of it, which makes motion slightly uneven. The window now says when it applies. Comparing models at 200 FPS needs a decision to change this rule.

## Open risks

1. **NVIDIA libraries.** The TensorRT license allows passing on `nvinfer` and `nvinfer_plugin` inside an application. It does not name the parser and builder libraries, so they cannot simply be bundled. [Store policy 7.20](https://learn.microsoft.com/en-us/windows/apps/publish/store-policies) limits dynamic inclusion of code (10.2.2), limits offers of secondary software (10.2.3) and requires dependencies for primary functionality to be disclosed (10.2.4). Whether the present download passes certification is unknown. A DirectML-only first release avoids the question.
2. **TensorRT for RTX.** NVIDIA's SDK documentation covers Turing but advises a separate Turing engine, while the ready-made ONNX Runtime provider names RTX 30 and newer. A migration needs its own engine and measurements for RTX 20. Not started.
3. **Engine cache.** The name covers TensorRT version, GPU and model, but not the display driver. A refused file is deleted and compiled again later. Old files are never cleaned up, and each new TensorRT version would leave its predecessors behind.
4. **Package folder.** An MSIX package is read-only. Settings, cache, log and TensorRT are written next to the program and must move to the user's local application data.
5. **Reach.** Windows 11 24H2 is tested. Windows 10 22H2 is in beta and untested. Only one graphics card has been tested.
6. **Identity.** Name, icon and store texts need a check. The window icon is still the one of Interpolate-it.
7. **Later work.** The optimizer button and the 30 or 60 minute live test are not started.

## Live check

A film in Comet at 200 FPS with RIFE 4.6 and TensorRT on 2026-12-07, same build and session, different scenes.

| Filter duplicate frames | Time | Displayed FPS | Inference | Delay | Late, dropped or missed |
|---|---|---|---|---|---|
| on | 287 s | mean 195.6, minimum 153 | 2.3 ms | 59 ms | 1512 (5.3 per second) |
| off | 186 s | mean 199.1, minimum 192 | 2.3 ms | 57 ms | 81 (0.4 per second) |

The filter took real film frames for repeats in calm scenes. The pacing code was the same as in the previous build.

**Corrected afterwards.** A frame with little change now counts as a repeat only if it comes well before the next film frame is due, or in a regular pattern of new picture and copies. An unchanged picture is also left out after 0.4 seconds. The filter is off by default. Unit tests cover calm film scenes, 30 in 60 FPS streams, 2:3 pulldown, fading toolbars and paused video. In a 20 second run at 200 FPS on a synthetic clip with busy and calm scenes the corrected filter left out no frame, and drops occurred only while starting. A film in Comet has not been measured with the corrected filter.
