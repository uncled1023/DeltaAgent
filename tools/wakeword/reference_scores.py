"""Scores a WAV frame by frame with openWakeWord's own Python streaming code, as the reference the
phone's C# port (WakeWordDetector) is tested against.

    python reference_scores.py clip.wav model.onnx out.json

The WAV must be 16 kHz mono 16-bit. Writes {"scores": [...]}, one per 1280-sample frame.
"""

import json
import sys

import numpy as np
import scipy.io.wavfile
from openwakeword.model import Model


def main(wav: str, model_path: str, out: str) -> None:
    rate, audio = scipy.io.wavfile.read(wav)
    assert rate == 16000 and audio.dtype == np.int16 and audio.ndim == 1, "need 16 kHz mono int16"
    model = Model(wakeword_models=[model_path], inference_framework="onnx")
    name = next(iter(model.models))
    scores = []
    for start in range(0, len(audio) - 1279, 1280):
        scores.append(float(model.predict(audio[start:start + 1280])[name]))
    json.dump({"scores": scores}, open(out, "w"))
    print(f"{len(scores)} frames, max {max(scores):.3f} at frame {int(np.argmax(scores))}")


if __name__ == "__main__":
    main(*sys.argv[1:4])
