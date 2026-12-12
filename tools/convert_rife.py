"""Developer tool: convert RIFE checkpoints to the ONNX files the application loads.

Reads the model registry (engine/src/InterpolatIt.Core/Inference/rife-models.json), converts every model that has no
ONNX file, checks each result on DirectML against PyTorch, and writes the outcome back. A model that fails stays
"not-converted" with the reason. The checkpoints are the Practical-RIFE ones (MIT, hzwer) as mirrored by vs-rife, and
must match the SHA-256 pinned in the registry. Needs an NVIDIA GPU. Nothing here ships with the application.

    uv venv --python 3.12 .work/convert/venv
    uv pip install --python .work/convert/venv/Scripts/python.exe torch==2.11.0 --index-url https://download.pytorch.org/whl/cu128
    uv pip install --python .work/convert/venv/Scripts/python.exe numpy==2.4.4 pillow onnx==1.23.2 onnxscript==0.7.2 onnxruntime-directml==1.24.4
    .work/convert/venv/Scripts/python.exe -I tools/convert_rife.py [--model 4.26] [--force]
"""
import argparse
import hashlib
import json
import sys
import urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
REGISTRY = ROOT / "engine/src/InterpolatIt.Core/Inference/rife-models.json"
MODELS = ROOT / "engine/models"
WEIGHTS = ROOT / ".work/convert/weights"
DEFAULT_END_ERROR = 0.65  # pixels, RIFE 4.6 in smallest_timestep()
sys.path.insert(0, str(ROOT / "engine/tools/export"))

import torch  # noqa: E402

import export_rife_flow as export  # noqa: E402
from measure_timestep_linearity import pan_shift, texture  # noqa: E402
from rife_arch import FlowOnly, build_net  # noqa: E402
from rife_arch.flow_only import compose  # noqa: E402


def fetch(model: dict) -> Path:
    path = WEIGHTS / f"flownet_v{model['version']}.pkl"
    if not path.exists():
        WEIGHTS.mkdir(parents=True, exist_ok=True)
        urllib.request.urlretrieve(model["weights"], path)
    if hashlib.sha256(path.read_bytes()).hexdigest() != model["weightsSha256"]:
        raise RuntimeError("The downloaded weights do not match their pinned SHA-256.")
    return path


@torch.no_grad()
def smallest_timestep(net, step: int = 20) -> float:
    """How near to a real frame the network still moves the picture, for a pan of 20 pixels.

    Close to 0 and 1 many versions return the nearest frame unchanged, which is an error of t * 20 pixels. The default
    model is rated 0.05. A model gets the same rating when it is as accurate as the default at both ends, otherwise the
    first t whose error is clearly smaller. It is never below 0.05: the application replaces a model by a more linear
    one where timesteps are arbitrary, and nothing may replace the default.
    """
    h, w, x0 = 768, 1280, 200
    wide = texture(h, w, "cuda")
    a, b = wide[..., x0:x0 + w].clone(), wide[..., x0 + step:x0 + step + w].clone()
    wrapper = FlowOnly(net, torch.float32).eval()
    errors = {}
    for i in range(1, 20):
        flow, logit = wrapper(a, b, torch.full((1, 1, 1, 1), i / 20, device="cuda"))
        errors[i] = abs(pan_shift(compose(a, b, flow, logit), wide, x0, step) - i / 20 * step)
    print("  pan error in pixels by t: " + " ".join(f"{i / 20:.2f}:{e:.2f}" for i, e in errors.items()))
    if max(errors[1], errors[19]) <= DEFAULT_END_ERROR:
        return 0.05
    for i in range(2, 10):
        if max(errors[i], errors[20 - i]) <= 0.6:
            return i / 20
    raise RuntimeError("The network does not follow the timestep.")


def convert(model: dict) -> None:
    version = model["version"]
    net, _ = export.load_net(version, fetch(model))
    net = net.cuda()
    problems = export.check_wrapper_matches_upstream(net, torch.device("cuda"))
    if problems:
        raise RuntimeError("; ".join(problems))

    wrapper = FlowOnly(build_net(version), torch.float16)
    wrapper.net.load_state_dict(net.state_dict())
    wrapper = wrapper.cuda().eval()
    wrapper.net.half()
    path = MODELS / f"rife-v{version}-flow-fp16.onnx"
    staged = path.with_suffix(".staged.onnx")
    try:
        with torch.no_grad():
            # Opset 18: DirectML has no GridSample for opset 20 and would run it on the CPU.
            exporter = export.export_onnx(wrapper, staged, torch.device("cuda"), 18, legacy=False)
        info = export.finalize(staged, {"rife_version": version, "precision": "fp16", "multiple": model["multiple"],
                                        "exporter": exporter, "interpolatit_format": 1})
        problems = export.check_onnx(staged, net, torch.device("cuda"), "DmlExecutionProvider", (1.0, 1.0, 45.0))
        if problems:
            raise RuntimeError("; ".join(problems))
        model["timestepMin"] = smallest_timestep(net)
        staged.replace(path)
    finally:
        staged.unlink(missing_ok=True)
    model["files"]["fp16"] = {"path": path.name, "sha256": info["sha256"], "bytes": info["bytes"]}
    model["status"], model["reason"] = "available", None


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--model", action="append", help="version, such as 4.26 or 4.25.lite (default: all missing)")
    parser.add_argument("--force", action="store_true", help="convert again although a file exists")
    args = parser.parse_args()
    registry = json.loads(REGISTRY.read_text(encoding="utf-8"))
    failed = 0
    for model in registry["models"]:
        if args.model and model["version"] not in args.model:
            continue
        if model["status"] == "available" and not args.force:
            continue
        print(f"RIFE {model['version']}", flush=True)
        try:
            convert(model)
            print(f"  available, timestep range from {model['timestepMin']}", flush=True)
        except Exception as error:  # noqa: BLE001 - the outcome of each model is recorded
            failed += 1
            model["status"], model["reason"] = "not-converted", "Conversion failed: " + str(error).splitlines()[0][:300]
            model["files"].pop("fp16", None)
            print("  " + model["reason"], flush=True)
        REGISTRY.write_text(json.dumps(registry, indent=2) + "\n", encoding="utf-8", newline="\n")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
