"""Compare the published RIFE FP16 models in a local standard TensorRT runtime."""

import argparse
from contextlib import ExitStack
import ctypes as c
import hashlib
import json
import math
import os
from pathlib import Path
import statistics
import struct
import sys
import time


ROOT = Path(__file__).resolve().parents[1]
WORK = ROOT / ".work" / "tensorrt-10.14.1.48"
PINNED_RUNTIME = "10.14.1.48"
GPU = "NVIDIA GeForce RTX 2080 SUPER"
SIZE_T = c.c_size_t
DEVICE_PTR = c.c_uint64
STREAM = c.c_void_p


class Cuda:
    def __init__(self):
        self.api = c.WinDLL(os.path.join(os.environ["SystemRoot"], "System32", "nvcuda.dll"))
        pointer = c.POINTER
        args = {
            "cuInit": [c.c_uint],
            "cuDriverGetVersion": [pointer(c.c_int)],
            "cuDeviceGet": [pointer(c.c_int), c.c_int],
            "cuDeviceGetName": [c.c_void_p, c.c_int, c.c_int],
            "cuDeviceGetAttribute": [pointer(c.c_int), c.c_int, c.c_int],
            "cuDevicePrimaryCtxRetain": [pointer(c.c_void_p), c.c_int],
            "cuDevicePrimaryCtxRelease_v2": [c.c_int],
            "cuCtxSetCurrent": [c.c_void_p],
            "cuStreamCreate": [pointer(STREAM), c.c_uint],
            "cuStreamDestroy_v2": [STREAM],
            "cuStreamSynchronize": [STREAM],
            "cuMemAlloc_v2": [pointer(DEVICE_PTR), SIZE_T],
            "cuMemFree_v2": [DEVICE_PTR],
            "cuMemcpyHtoD_v2": [DEVICE_PTR, c.c_void_p, SIZE_T],
            "cuMemcpyDtoH_v2": [c.c_void_p, DEVICE_PTR, SIZE_T],
            "cuGetErrorString": [c.c_int, pointer(c.c_char_p)],
        }
        for name, signature in args.items():
            fn = getattr(self.api, name)
            fn.argtypes = signature
            fn.restype = c.c_int

    def call(self, operation, *args):
        result = getattr(self.api, operation)(*args)
        if result:
            message = c.c_char_p()
            self.api.cuGetErrorString(result, c.byref(message))
            raise RuntimeError(f"{operation}: CUDA error {result}: {message.value!r}")

    def device(self, ordinal):
        self.call("cuInit", 0)
        device = c.c_int()
        self.call("cuDeviceGet", c.byref(device), ordinal)
        name = c.create_string_buffer(256)
        self.call("cuDeviceGetName", name, len(name), device)
        major, minor = c.c_int(), c.c_int()
        self.call("cuDeviceGetAttribute", c.byref(major), 75, device)
        self.call("cuDeviceGetAttribute", c.byref(minor), 76, device)
        label = name.value.decode("ascii")
        if label != GPU or (major.value, minor.value) != (7, 5):
            raise RuntimeError(f"Unexpected benchmark GPU {label}, SM {major.value}.{minor.value}")
        version = c.c_int()
        self.call("cuDriverGetVersion", c.byref(version))
        return device, label, version.value

    def allocate(self, stack, length):
        ptr = DEVICE_PTR()
        self.call("cuMemAlloc_v2", c.byref(ptr), length)
        stack.callback(self.call, "cuMemFree_v2", ptr)
        return ptr


def load_trt(stack):
    packages = WORK / "packages"
    paths = {path.parent for path in packages.rglob("*.dll")}
    if not any((path / "nvinfer_10.dll").is_file() for path in paths):
        raise RuntimeError("The checked TensorRT libraries have not been extracted.")
    for path in sorted(paths):
        stack.enter_context(os.add_dll_directory(str(path)))
    sys.path.insert(0, str(packages))
    import tensorrt_bindings as trt
    if not (trt.__version__ == PINNED_RUNTIME or PINNED_RUNTIME.startswith(trt.__version__ + ".")):
        raise RuntimeError(f"Unexpected TensorRT version {trt.__version__}")
    return trt


def dimension(text):
    w, h = map(int, text.lower().split("x"))
    if w <= 0 or h <= 0 or w % 64 or h % 64:
        raise ValueError(f"{text} is not a pair of positive multiples of 64")
    return w, h


def make_engine(trt, runtime, log, model, shape, cache_path, optimization):
    if cache_path.is_file():
        engine = runtime.deserialize_cuda_engine(cache_path.read_bytes())
        if engine is None:
            raise RuntimeError(f"Cannot deserialize {cache_path}")
        return engine, None
    started = time.perf_counter()
    builder = trt.Builder(log)
    network = builder.create_network()
    parser = trt.OnnxParser(network, log)
    if not parser.parse(model.read_bytes()):
        raise RuntimeError("\n".join(str(parser.get_error(i)) for i in range(parser.num_errors)))
    config = builder.create_builder_config()
    config.set_flag(trt.BuilderFlag.FP16)
    config.builder_optimization_level = optimization
    config.set_memory_pool_limit(trt.MemoryPoolType.WORKSPACE, 1024 * 1024 * 1024)
    config.max_aux_streams = 0
    # Fixed shapes match how the application specializes a session to its inference size.
    for i in range(network.num_inputs):
        tensor = network.get_input(i)
        if tensor.name in ("img0", "img1"):
            tensor.shape = shape
    serialized = builder.build_serialized_network(network, config)
    if serialized is None:
        raise RuntimeError(f"TensorRT failed to build {model.name} for {shape}")
    contents = bytes(serialized)
    engine = runtime.deserialize_cuda_engine(contents)
    if engine is None:
        raise RuntimeError("TensorRT could not deserialize the newly built engine.")
    cache_path.write_bytes(contents)
    return engine, time.perf_counter() - started


def test_inputs(width, height):
    a = bytearray()
    b = bytearray()
    for channel in range(3):
        for y in range(height):
            for x in range(width):
                a += struct.pack("<e", ((x * 3 + y * 5 + channel * 17) & 255) / 255)
                b += struct.pack("<e", (((x - 3) * 3 + y * 5 + channel * 17) & 255) / 255)
    return {"img0": bytes(a), "img1": bytes(b), "timestep": struct.pack("<e", 0.5)}


def benchmark(trt, cuda, runtime, log, model, width, height, samples, warmup, optimization):
    model_hash = hashlib.sha256(model.read_bytes()).hexdigest()
    cache_path = WORK / f"{model.stem}-{model_hash[:12]}-{width}x{height}-sm75-o{optimization}.plan"
    shape = (1, 3, height, width)
    engine, build_seconds = make_engine(trt, runtime, log, model, shape, cache_path, optimization)
    print(f"Engine {cache_path.name} ready, build seconds {build_seconds}", flush=True)
    with ExitStack() as stack:
        stream = STREAM()
        cuda.call("cuStreamCreate", c.byref(stream), 1)
        stack.callback(cuda.call, "cuStreamDestroy_v2", stream)
        ctx = engine.create_execution_context()
        if ctx is None:
            raise RuntimeError("TensorRT could not create an execution context.")
        inputs = test_inputs(width, height)
        outputs = {}
        for i in range(engine.num_io_tensors):
            name = engine.get_tensor_name(i)
            dtype = engine.get_tensor_dtype(name)
            dims = tuple(ctx.get_tensor_shape(name))
            if dtype != trt.DataType.HALF or any(d <= 0 for d in dims):
                raise RuntimeError(f"Unexpected tensor details {name}: {dtype} {dims}")
            length = 2 * math.prod(dims)
            ptr = cuda.allocate(stack, length)
            ctx.set_tensor_address(name, ptr.value)     # raises on failure and returns None
            if name in inputs:
                data = inputs[name]
                if len(data) != length:
                    raise RuntimeError(f"Unexpected input size for {name}: {len(data)} != {length}")
                cuda.call("cuMemcpyHtoD_v2", ptr, data, length)
            else:
                outputs[name] = (ptr, length)
        if outputs.keys() != {"flow", "mask_logit"}:
            raise RuntimeError(f"Unexpected model output names {list(outputs)}.")

        def inference():
            if not ctx.execute_async_v3(stream.value):
                raise RuntimeError("TensorRT enqueue failed.")
            cuda.call("cuStreamSynchronize", stream)

        for _ in range(warmup):
            inference()
        timings = []
        for _ in range(samples):
            start = time.perf_counter_ns()
            inference()
            timings.append((time.perf_counter_ns() - start) / 1e6)
        output_ranges = {}
        for name, (ptr, length) in outputs.items():
            data = c.create_string_buffer(length)
            cuda.call("cuMemcpyDtoH_v2", data, ptr, length)
            values = [value for (value,) in struct.iter_unpack("<e", data)]
            if not all(map(math.isfinite, values)) or min(values) == max(values):
                raise RuntimeError(f"TensorRT returned invalid or constant output for {name}.")
            output_ranges[name] = [min(values), max(values)]
        del ctx

    timings.sort()
    return {
        "model": model.name,
        "model_sha256": model_hash,
        "width": width,
        "height": height,
        "warmup": warmup,
        "samples": samples,
        "median_ms": statistics.median(timings),
        "p95_ms": timings[math.ceil(0.95 * len(timings)) - 1],
        "build_seconds": build_seconds,
        "output_ranges": output_ranges,
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--size", type=dimension, action="append")
    parser.add_argument("--model", choices=("4.6", "4.25"), action="append")
    parser.add_argument("--samples", type=int, default=120)
    parser.add_argument("--warmup", type=int, default=40)
    parser.add_argument("--optimization", type=int, choices=range(6), default=3)
    parser.add_argument("--device", type=int, default=0)
    parser.add_argument("--output", type=Path, default=WORK / "results.json")
    args = parser.parse_args()
    if args.samples < 1 or args.warmup < 1:
        parser.error("--samples and --warmup must be positive")

    cuda_cache = WORK / "cuda-cache"
    cuda_cache.mkdir(exist_ok=True)
    os.environ["CUDA_CACHE_PATH"] = str(cuda_cache)
    with ExitStack() as stack:
        trt = load_trt(stack)
        cuda = Cuda()
        device, label, driver = cuda.device(args.device)
        context = c.c_void_p()
        cuda.call("cuDevicePrimaryCtxRetain", c.byref(context), device)
        stack.callback(cuda.call, "cuDevicePrimaryCtxRelease_v2", device)
        cuda.call("cuCtxSetCurrent", context)
        stack.callback(cuda.call, "cuCtxSetCurrent", None)
        logger = trt.Logger(trt.Logger.WARNING)
        trt.init_libnvinfer_plugins(logger, "")
        runtime = trt.Runtime(logger)
        result = {
            "gpu": label,
            "cuda_driver_api_version": driver,
            "sm": "7.5",
            "tensorrt": trt.__version__,
            "requested_distribution": PINNED_RUNTIME,
            "optimization_level": args.optimization,
            "timing": "host wall clock, single-stream synchronized GPU inference, device-resident bindings",
            "cases": [],
        }
        failures = []
        for width, height in args.size or ((640, 384), (832, 448)):
            for version in args.model or ("4.6", "4.25"):
                model = ROOT / "engine" / "models" / f"rife-v{version}-flow-fp16.onnx"
                print(f"Starting {model.name} {width}x{height}", flush=True)
                try:
                    case = benchmark(trt, cuda, runtime, logger, model, width, height,
                                     args.samples, args.warmup, args.optimization)
                except RuntimeError as error:
                    failures.append(f"{model.name} {width}x{height}: {error}")
                    print(failures[-1], file=sys.stderr, flush=True)
                    continue
                result["cases"].append(case)
                print(json.dumps(case, sort_keys=True), flush=True)
        if failures:
            result["failures"] = failures
        args.output.write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8")
        del runtime
        return bool(failures)


if __name__ == "__main__":
    sys.exit(main())
