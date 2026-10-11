# /// script
# requires-python = ">=3.12,<3.13"
# dependencies = ["torch", "transformers<5", "onnx"]
# ///
"""Exports Chinese-CLIP ViT-L/14@336 as the FP16 ONNX models content search loads.

    uv run bin\\Scripts\\ChineseClip.py bin\\Models\\ChineseClip

The management window runs it this way (Install models); uv also fetches Python when needed.

Writes visual.onnx (pixel_values [n,3,336,336] -> embedding [n,768]), textual.onnx
(input_ids, attention_mask [n,seq] -> embedding [n,768]) and vocab.txt. Inputs and outputs are
float32; the weights are FP16, exported from a half() model (converting a float32 ONNX afterwards
breaks on Conv). Embeddings are not normalized.
"""
import os
import shutil
import sys
import warnings

import torch
from huggingface_hub import hf_hub_download
from transformers import ChineseCLIPModel

REPO = "OFA-Sys/chinese-clip-vit-large-patch14-336px"

# The export's deprecation and tracer warnings would replace the step shown in the management window.
warnings.filterwarnings("ignore")


class Visual(torch.nn.Module):
    def __init__(self, model):
        super().__init__()
        self.model = model

    def forward(self, pixel_values):
        pooled = self.model.vision_model(pixel_values=pixel_values.half()).pooler_output
        return self.model.visual_projection(pooled).float()


class Textual(torch.nn.Module):
    def __init__(self, model):
        super().__init__()
        self.model = model

    def forward(self, input_ids, attention_mask):
        # Chinese-CLIP projects the [CLS] hidden state; its text model has no pooler.
        out = self.model.text_model(input_ids=input_ids, attention_mask=attention_mask, token_type_ids=torch.zeros_like(input_ids))
        return self.model.text_projection(out.last_hidden_state[:, 0, :]).float()


def main(target):
    os.makedirs(target, exist_ok=True)
    print(f"Downloading {REPO}")
    model = ChineseCLIPModel.from_pretrained(REPO).eval().half()
    size = model.config.vision_config.image_size
    with torch.no_grad():
        print("Exporting visual.onnx")
        torch.onnx.export(Visual(model), (torch.randn(1, 3, size, size),), os.path.join(target, "visual.onnx"),
                          input_names=["pixel_values"], output_names=["embedding"],
                          dynamic_axes={"pixel_values": {0: "batch"}, "embedding": {0: "batch"}}, opset_version=17, dynamo=False)
        ids = torch.ones(1, 52, dtype=torch.long)
        print("Exporting textual.onnx")
        torch.onnx.export(Textual(model), (ids, ids), os.path.join(target, "textual.onnx"),
                          input_names=["input_ids", "attention_mask"], output_names=["embedding"],
                          dynamic_axes={"input_ids": {0: "batch", 1: "seq"}, "attention_mask": {0: "batch", 1: "seq"}, "embedding": {0: "batch"}},
                          opset_version=17, dynamo=False)
    shutil.copy(hf_hub_download(REPO, "vocab.txt"), os.path.join(target, "vocab.txt"))
    print(f"Exported to {os.path.abspath(target)}")


if __name__ == "__main__":
    main(sys.argv[1] if len(sys.argv) > 1 else os.path.join("bin", "Models", "ChineseClip"))
