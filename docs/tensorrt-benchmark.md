# Standard TensorRT RIFE comparison

The local benchmark uses the repository's published RIFE 4.6 and 4.25 FP16 ONNX files, at 640×384 and 832×448. Each case uses the same fixed input shapes and deterministic frame pair at timestep 0.5. The synchronized host timings cover TensorRT enqueue and execution with device-resident bindings. They exclude CUDA context startup, engine build, uploads, downloads, capture, synthesis and presentation. The result is a standalone TensorRT inference diagnostic.

The host reported a GeForce RTX 2080 SUPER, compute capability 7.5 and driver 621.47. The TensorRT 10.x support matrix covers SM 7.5, and the 10.14.1 CUDA 12 build requires an NVIDIA Windows driver of at least the R537 branch. The runtime package contains a dedicated `nvinfer_builder_resource_sm75_10.dll`. Python 3.10.11 x64 was already available. See [TensorRT 10.x support matrix](https://docs.nvidia.com/deeplearning/tensorrt/10.x.x/getting-started/support-matrix.html) and [10.14.1 release notes](https://docs.nvidia.com/deeplearning/tensorrt/10.x.x/getting-started/release-notes-10/10.14.1.html).

| Wheel | Source | SHA-256 |
|---|---|---|
| `tensorrt_cu12_libs-10.14.1.48-py2.py3-none-win_amd64.whl` | [NVIDIA package index](https://pypi.nvidia.com/tensorrt-cu12-libs/) | `4585a3e8ff288ab63699f40566d9931dae663e3baa242c6c5b2e0b2262f1d777` |
| `tensorrt_cu12_bindings-10.14.1.48-cp310-none-win_amd64.whl` | [NVIDIA package index](https://pypi.nvidia.com/tensorrt-cu12-bindings/) | `6a9ab65ab15992b6806ce411f87bf8a4bebdb506a2b92dd2098b1db32e8ebc99` |
| `nvidia_cuda_runtime_cu12-12.9.79-py3-none-win_amd64.whl` | [NVIDIA release on PyPI](https://pypi.org/project/nvidia-cuda-runtime-cu12/12.9.79/) | `8e018af8fa02363876860388bd10ccb89eb9ab8fb0aa749aaf58430a9f7c4891` |

TensorRT and CUDA wheel metadata identify the binary distributions as proprietary NVIDIA software. Their license text travels with the extracted wheel metadata. The CUDA wheel matches the runtime component of [CUDA Toolkit 12.9 Update 1](https://docs.nvidia.com/cuda/archive/12.9.1/cuda-toolkit-release-notes/index.html). Only the PTX and SM 7.5 builder resources were extracted from the TensorRT native libraries wheel. The wheels, extracted directories, CUDA JIT cache, engines and results stay under this ignored benchmark directory.

Run from the repository root with the existing CPython 3.10 x64 executable.

```powershell
py -3.10 -I tools/Benchmark-TensorRT.py
```

## Results

Measured on 2026-12-06. The TensorRT column is this script (network only). The other two come from the application's own sessions and include the transfers between CPU and GPU, measured with `InterpolatIt.Bench`.

| Network | TensorRT, network only | TensorRT in the application | DirectML in the application |
|---|---|---|---|
| RIFE 4.6, 640 × 384 | 1.9 ms | not measured | 4.0 ms |
| RIFE 4.6, 768 × 320 | not measured | 2.7 ms | 4.3 ms |
| RIFE 4.6, 832 × 448 | 2.2 ms | 3.0–3.2 ms (levels 1 and 2) | 5.9–6.2 ms |
| RIFE 4.6, 960 × 384 | not measured | 3.5 ms | 5.8 ms |
| RIFE 4.25, 640 × 384 | 3.4 ms | not measured | 7.6 ms |
| RIFE 4.25, 832 × 448 | 4.5 ms | not measured | 11.7 ms |

For RIFE 4.6 the flow from both engines differed by 0.006–0.008 pixels in the median and at most 0.16 pixels at the 99th percentile. Compiling one network took 41–89 seconds, and lower optimization levels were no faster to compile. TensorRT is the default where it is installed.

Since 1.0.1 networks are built strongly typed: every layer keeps the precision of the ONNX file, and the fp32 warp stays fp32. On the RTX 2080 SUPER this compiled in 28–34 seconds instead of 45–101, ran RIFE 4.6 at 2.5 ms at 768 × 320 and 3.2 ms at 832 × 448 or 960 × 384, and differed from DirectML by 0.04–0.05 pixels at the 99th percentile. Each network must pass `FlowSelfTest` before use.
