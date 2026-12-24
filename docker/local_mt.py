"""Local, offline machine translation (M2M100 on CTranslate2).

Used instead of the unofficial Google endpoint, which rate-limits (HTTP 429).
"""
import glob
import os
import re

import ctranslate2
import sentencepiece as spm
from huggingface_hub import snapshot_download

_MODEL = os.environ.get("MT_MODEL", "")
_SOURCE = os.environ.get("MT_SOURCE_LANG", "es")
_CACHE = os.environ.get("MODEL_CACHE", "/models")

_translator = None
_tokenizer = None


def enabled() -> bool:
    return _MODEL not in ("", "none")


def load() -> None:
    global _translator, _tokenizer
    pattern = f"{_CACHE}/models--{_MODEL.replace('/', '--')}/snapshots/*/model.bin"
    matches = glob.glob(pattern)
    if not matches:  # first run: about 2.5 GB
        snapshot_download(_MODEL, cache_dir=_CACHE, allow_patterns=["*.bin", "*.json", "*.model", "*.txt"])
        matches = glob.glob(pattern)
    path = os.path.dirname(matches[0])
    device = os.environ.get("DEVICE", "cpu")
    _tokenizer = spm.SentencePieceProcessor(f"{path}/sentencepiece.bpe.model")
    _translator = ctranslate2.Translator(
        path, device=device, compute_type=os.environ.get("COMPUTE_TYPE", "int8"))
    translate("Hola.", "pt")  # warm up


def translate(text: str, target: str) -> str:
    # One sentence at a time: the model drops or invents content when a chunk
    # mixes sentence fragments.
    sentences = [s for s in re.split(r"(?<=[.?!])\s+", text.strip()) if s]
    if not sentences:
        return text
    batch = [[f"__{_SOURCE}__", *_tokenizer.encode(s, out_type=str), "</s>"]
             for s in sentences]
    results = _translator.translate_batch(
        batch, target_prefix=[[f"__{target}__"]] * len(batch), beam_size=4,
        max_decoding_length=200, no_repeat_ngram_size=4)
    return " ".join(_tokenizer.decode(r.hypotheses[0][1:]) for r in results)
