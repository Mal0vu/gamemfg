# Component sources and build preparation

| Component | Source | Use |
|---|---|---|
| Interpolate-it | [Commit 667a643d3493535d5bc3f30d6d43b87c1fd63f0e](https://github.com/Erik84/Interpolate-it/tree/667a643d3493535d5bc3f30d6d43b87c1fd63f0e), [MIT license](../engine/LICENSE) | Window enumeration and capture, D3D11 overlay, GPU shaders, frame pacing, RIFE support and test tools. The independent app adds its own control window and capture lifecycle. |
| RIFE 4.6 and 4.25 | [Interpolate-it v1.1.1](https://github.com/Erik84/Interpolate-it/releases/tag/v1.1.1), [upstream third-party notices](../engine/THIRD-PARTY-NOTICES.md) | MIT-licensed weights attributed to Practical-RIFE and vs-rife. The v1.1.1 ONNX flow exports are used unchanged. |
| Windows ML and DirectML | [Microsoft.Windows.AI.MachineLearning 2.5.96](https://www.nuget.org/packages/Microsoft.Windows.AI.MachineLearning/2.5.96) | Microsoft Windows ML Runtime license. The pinned Windows ML package contains the local DirectML provider and ONNX Runtime. |
| D3D11 and DXGI bindings | [Vortice.Windows](https://github.com/amerkoleci/Vortice.Windows) | MIT. Uses the pinned Vortice 3.8.3 packages and their NuGet dependencies. |
| .NET SDK, runtime and WPF | [Microsoft .NET 10 release metadata](https://dotnetcli.blob.core.windows.net/dotnet/release-metadata/10.0/releases.json) | Uses the .NET 10.0.404 SDK ZIP and self-contained .NET 10 runtime. MIT. |
| TensorRT 10.14.1.48 | [NVIDIA package index](https://pypi.nvidia.com/tensorrt-cu12-libs/), NVIDIA license saved as `LICENSE.txt` next to the libraries | Optional. Downloaded by the user into `data/tensorrt`, checked against pinned SHA-256 values in `TensorRtInstallation.cs`. NVIDIA's license does not cover passing on the compiler libraries, so the portable ZIP excludes them. |
| TensorRT interface layout | [NVIDIA/TensorRT v10.14 headers](https://github.com/NVIDIA/TensorRT/tree/v10.14/include), Apache-2.0 | Reference for the calls in `TensorRtApi.cs`. They are valid for this version only. |
| NVML | [NVIDIA Management Library](https://developer.nvidia.com/management-library-nvml) | Reads the installed NVIDIA driver's board telemetry. |
| Inno Unpacker | [Portable console package ui_2_2_14](https://github.com/jrathlev/InnoUnpacker-Windows-GUI/releases/tag/ui_2_2_14) | Unpacks the models from the v1.1.1 release. Build preparation only. |

The application runs TensorRT or DirectML on the adapter used for capture and presentation. The test card is an RTX 2080 SUPER, compute capability 7.5. NVIDIA documents its separate "TensorRT for RTX" provider for RTX 30 and newer, so the application uses standard TensorRT. The production route skips Windows ML catalog acquisition of vendor providers.

The other RIFE versions are converted from the Practical-RIFE weights (MIT) mirrored by [vs-rife](https://github.com/HolyWu/vs-rife/releases/tag/model). Addresses and SHA-256 values are in `engine/src/InterpolatIt.Core/Inference/rife-models.json`. The network definitions follow vs-rife commit 3488617283db7c428a83ba4a19382285da698b6a.

## Prepare a fresh checkout

1. Download the [SDK ZIP](https://builds.dotnet.microsoft.com/dotnet/Sdk/10.0.404/dotnet-sdk-10.0.404-win-x64.zip), verify its SHA-512 below and extract it under `.work/dotnet`.
2. Download the [model source archive](https://github.com/Erik84/Interpolate-it/releases/download/v1.1.1/Interpolate-it-Setup.exe) and [portable extractor](https://github.com/jrathlev/InnoUnpacker-Windows-GUI/releases/download/ui_2_2_14/innounp-2.zip). Verify both SHA-256 digests and extract the extractor into `.work/innounp`.
3. Make an `engine/models` directory. From the project root, extract the model files using the portable extractor.

```powershell
New-Item -ItemType Directory -Force engine/models | Out-Null
& ./.work/innounp/innounp.exe -e "-d$((Resolve-Path engine/models).Path)" .work/Interpolate-it-Setup-v1.1.1.exe '*-flow-fp16.onnx'
```

4. Convert the remaining models as described at the top of `tools/convert_rife.py`, with `--force --model` for each missing version. An NVIDIA card is needed. A new conversion can differ in its bytes, and the script then updates the registry.
5. Run `tools/Build.ps1`.

The build restores the package versions in `engine/Directory.Packages.props` into `.work/nuget`. Package notices are included in the published runtime.

| Archive | Digest |
|---|---|
| `dotnet-sdk-10.0.404-win-x64.zip` | SHA-512 `330ddd2665b43cd2e428216a0d8ea1ac7bb19b5434fdc530e62010dc3b52823a620bf95489d628e1ed6f5122401793ee4887cca4a019122361a1231497f632ee` |
| `Interpolate-it-Setup-v1.1.1.exe` | SHA-256 `182c99fafb433a28350a65a43c01ad168e43348a6fbcf9214aa33bd332704755` |
| `innounp-2.zip` | SHA-256 `078ddb005aa17e669f0b5545980bff92200f7401418174172dca0d75f9e5d8f0` |
