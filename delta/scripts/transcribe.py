"""Transcribes one recording for Delta (Transcriber.cs): a voice note, an in-person conversation, a meeting's audio.

Runs faster-whisper on this machine, so the audio never leaves it. Any format PyAV reads (m4a, mp3, wav, ogg, opus,
webm, mp4...). Prints progress lines ("PROGRESS <seconds done> <seconds total>") and writes the result as JSON:
{"language", "duration", "device", "segments": [{"start", "end", "text"}]}.

    python transcribe.py --audio note.m4a --out note.json [--model small.en] [--device auto|cpu|cuda]
"""

import argparse
import json
import os
import sys
from pathlib import Path


def cuda_dlls() -> None:
    """CTranslate2 needs cuBLAS and cuDNN for the GPU: the venv's torch wheel ships both."""
    try:
        import torch  # noqa: F401  (loads its DLLs)

        lib = Path(torch.__file__).parent / "lib"
        if lib.is_dir() and hasattr(os, "add_dll_directory"):
            os.add_dll_directory(str(lib))
            os.environ["PATH"] = str(lib) + os.pathsep + os.environ.get("PATH", "")
    except Exception:
        pass


def load(model: str, device: str):
    from faster_whisper import WhisperModel

    threads = max(4, min(16, (os.cpu_count() or 8) // 2))
    if device in ("auto", "cuda"):
        cuda_dlls()
        try:
            return WhisperModel(model, device="cuda", compute_type="int8"), "cuda"
        except Exception as e:  # no usable GPU: the CPU does it, slower
            if device == "cuda":
                raise
            print(f"GPU unavailable ({e}); using the CPU", flush=True)
    return WhisperModel(model, device="cpu", compute_type="int8", cpu_threads=threads), "cpu"


def main() -> int:
    p = argparse.ArgumentParser()
    p.add_argument("--audio", required=True)
    p.add_argument("--out", required=True)
    p.add_argument("--model", default="small.en")
    p.add_argument("--device", default="auto")
    p.add_argument("--language", default="en")
    a = p.parse_args()

    whisper, device = load(a.model, a.device)
    segments, info = whisper.transcribe(
        a.audio,
        language=a.language or None,
        beam_size=5,
        vad_filter=True,  # skips the silences of a long recording, and what Whisper would invent in them
        vad_parameters={"min_silence_duration_ms": 700},
        condition_on_previous_text=False,  # one misheard stretch doesn't repeat for the rest of the hour
    )
    total = float(info.duration or 0)
    print(f"PROGRESS 0 {total:.0f}", flush=True)
    out = []
    last = 0.0
    for s in segments:
        text = s.text.strip()
        if text:
            out.append({"start": round(float(s.start), 2), "end": round(float(s.end), 2), "text": text})
        if s.end - last >= 30:
            last = s.end
            print(f"PROGRESS {s.end:.0f} {total:.0f}", flush=True)
    print(f"PROGRESS {total:.0f} {total:.0f}", flush=True)
    Path(a.out).write_text(json.dumps({"language": info.language, "duration": total, "device": device, "segments": out}), encoding="utf-8")
    return 0


if __name__ == "__main__":
    sys.exit(main())
