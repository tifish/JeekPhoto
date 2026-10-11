# /// script
# requires-python = ">=3.12"
# dependencies = ["onnx", "numpy"]
# ///
"""Downloads InsightFace buffalo_l (SCRFD-10G detection, ArcFace R50 recognition) for people search.

    uv run bin\\Scripts\\Faces.py bin\\Models\\Faces

The management window runs it this way (Install models); uv also fetches Python when needed.

Writes detection.onnx and recognition.onnx. The models are InsightFace's, for non-commercial use
only (https://github.com/deepinsight/insightface#license), which is why they are downloaded rather
than kept in the repository. Immich publishes them as ONNX on Hugging Face.

The recognition model ends in a BatchNormalization over the [n, 512] features, which DirectML
rejects; it follows a Gemm, so it is folded into the Gemm's weights (same output).
"""
import os
import sys
import urllib.request

import numpy as np
import onnx
from onnx import numpy_helper

BASE = "https://huggingface.co/immich-app/buffalo_l/resolve/main"


def download(name, target):
    shown = -1

    def report(blocks, block_size, total):
        nonlocal shown
        percent = min(blocks * block_size, total) * 100 // total if total > 0 else 0
        if percent != shown:
            shown = percent
            print(f"\rDownloading {name}: {percent}%", end="", flush=True)

    urllib.request.urlretrieve(f"{BASE}/{name}", target, report)
    print()


def fold_final_batch_norm(path):
    model = onnx.load(path)
    graph = model.graph
    bn = graph.node[-1]
    gemm = graph.node[-2]
    if bn.op_type != "BatchNormalization" or gemm.op_type != "Gemm" or bn.input[0] != gemm.output[0]:
        raise SystemExit("Unexpected recognition model: it does not end in Gemm + BatchNormalization")
    inits = {i.name: i for i in graph.initializer}
    value = lambda name: numpy_helper.to_array(inits[name]).astype(np.float64)
    eps = next(a.f for a in bn.attribute if a.name == "epsilon")
    k = value(bn.input[1]) / np.sqrt(value(bn.input[4]) + eps)
    weight = value(gemm.input[1])  # [512, in] with transB = 1
    bias = value(gemm.input[2])
    new_weight = (weight * k[:, None]).astype(np.float32)
    new_bias = (bias * k + value(bn.input[2]) - value(bn.input[3]) * k).astype(np.float32)
    inits[gemm.input[1]].CopyFrom(numpy_helper.from_array(new_weight, gemm.input[1]))
    inits[gemm.input[2]].CopyFrom(numpy_helper.from_array(new_bias, gemm.input[2]))
    gemm.output[0] = bn.output[0]
    graph.node.remove(bn)
    for name in bn.input[1:]:
        graph.initializer.remove(inits[name])
    # The output is declared as [1, 512]; DirectML trusts that and fails on larger batches.
    del graph.value_info[:]
    graph.output[0].type.tensor_type.shape.dim[0].dim_param = "batch"
    onnx.checker.check_model(model)
    onnx.save(model, path)


def main(target):
    os.makedirs(target, exist_ok=True)
    download("detection/model.onnx", os.path.join(target, "detection.onnx"))
    recognition = os.path.join(target, "recognition.onnx")
    download("recognition/model.onnx", recognition)
    fold_final_batch_norm(recognition)
    print(f"Saved to {os.path.abspath(target)}")


if __name__ == "__main__":
    main(sys.argv[1] if len(sys.argv) > 1 else os.path.join("bin", "Models", "Faces"))
