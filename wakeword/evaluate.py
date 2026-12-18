"""Tests a trained wake word model on audio it never saw in training.

    python evaluate.py --work <work folder> --model runs\\hey_delta\\hey_delta.onnx

- **Recall, unseen voices:** standard Piper voices, not the LibriTTS-R generator used for training.
  They include US, British and non-native (L2-ARCTIC) speakers, saying "hey Delta" at three speeds,
  clean and with held-out background audio at 10 and 5 dB SNR.
- **Sound-alikes:** near-miss phrases in those voices, which should not wake it.
- **False wakes per hour:** AudioSet parts not used in training, played back as one long stream,
  counting wakes at least 2 s apart.

Reports thresholds 0.3 / 0.5 / 0.7 (Settings' More / Normal / Less), each with patience 1 (one
frame above the threshold wakes it) and 2 (two frames in a row), and writes it to <model>.eval.json.
"""

import argparse
import io
import json
import sys
import urllib.request
from pathlib import Path

import numpy as np
import scipy.signal
import soundfile

THRESHOLDS = [0.3, 0.5, 0.7]
HF = "https://huggingface.co"
# (voice dir, speaker ids or None). Single-speaker voices, plus some speakers of the multi-speaker
# ones: L2-ARCTIC is non-native English (Arabic, Mandarin, Hindi, Korean, Spanish, Vietnamese).
VOICES = [
    ("en/en_US/amy", None), ("en/en_US/bryce", None), ("en/en_US/danny", None), ("en/en_US/hfc_female", None),
    ("en/en_US/hfc_male", None), ("en/en_US/joe", None), ("en/en_US/john", None), ("en/en_US/kristin", None),
    ("en/en_US/kusal", None), ("en/en_US/lessac", None), ("en/en_US/norman", None), ("en/en_US/ryan", None),
    ("en/en_US/sam", None), ("en/en_GB/alan", None), ("en/en_GB/alba", None), ("en/en_GB/cori", None),
    ("en/en_GB/jenny_dioco", None), ("en/en_GB/northern_english_male", None),
    ("en/en_GB/southern_english_female", None),
    ("en/en_US/l2arctic", list(range(0, 24, 2))),
    ("en/en_GB/vctk", list(range(0, 109, 9))),
]
PHRASES = ["hey delta", "Hey Delta.", "hey, delta"]
CONFUSABLE = ["hey della", "hey stella", "delta airlines", "hey google", "hey there", "hey dad", "the delta",
              "hey bella", "hey dealer", "health data", "hey melt", "hey alexa", "a delta", "hey delilah",
              "hey, I'll tell ya", "day to day", "hey doctor", "hey dalton"]
HELD_OUT_AUDIOSET = ["02", "37"]  # prepare_data.py trains on 00, 05, ... 35


def fetch(url: str, dest: Path) -> Path:
    if not dest.exists():
        dest.parent.mkdir(parents=True, exist_ok=True)
        with urllib.request.urlopen(url) as r:
            dest.write_bytes(r.read())
    return dest


def voice_file(voice_dir: str, cache: Path) -> Path:
    with urllib.request.urlopen(f"{HF}/api/models/rhasspy/piper-voices/tree/main/{voice_dir}") as r:
        qualities = [Path(x["path"]).name for x in json.load(r)]
    quality = next(q for q in ["medium", "high", "low", "x_low"] if q in qualities)
    with urllib.request.urlopen(f"{HF}/api/models/rhasspy/piper-voices/tree/main/{voice_dir}/{quality}") as r:
        onnx = next(x["path"] for x in json.load(r) if x["path"].endswith(".onnx"))
    base = f"{HF}/rhasspy/piper-voices/resolve/main/{onnx}"
    fetch(base + ".json", cache / (Path(onnx).name + ".json"))
    return fetch(base, cache / Path(onnx).name)


def to_16k(audio: np.ndarray, rate: int) -> np.ndarray:
    if rate != 16000:
        g = np.gcd(rate, 16000)
        audio = scipy.signal.resample_poly(audio, 16000 // g, rate // g)
    return audio.astype(np.float32)


def synthesize(voices, texts, cache: Path):
    from piper import PiperVoice, SynthesisConfig

    clips = []
    for voice_dir, speakers in voices:
        voice = PiperVoice.load(voice_file(voice_dir, cache))
        for speaker in speakers or [None]:
            for text in texts:
                for speed in [0.8, 1.0, 1.2]:
                    cfg = SynthesisConfig(speaker_id=speaker, length_scale=speed)
                    chunks = list(voice.synthesize(text, syn_config=cfg))
                    audio = np.concatenate([c.audio_float_array for c in chunks])
                    clips.append((f"{Path(voice_dir).name}/{speaker}", text, to_16k(audio, chunks[0].sample_rate)))
    return clips


def background(work: Path) -> np.ndarray:
    import pyarrow.parquet as pq

    pieces = []
    for part in HELD_OUT_AUDIOSET:
        parquet = fetch(f"{HF}/datasets/agkphysics/AudioSet/resolve/main/data/bal_train/{part}.parquet",
                        work / "data" / "audioset_parquet" / f"{part}.parquet")
        for row in pq.read_table(parquet, columns=["audio"]).to_pylist():
            try:
                audio, rate = soundfile.read(io.BytesIO(row["audio"]["bytes"]), dtype="float32")
            except Exception:
                continue
            if audio.ndim > 1:
                audio = audio.mean(axis=1)
            pieces.append(to_16k(audio, rate))
    return np.concatenate(pieces)


def mix(clip, noise, snr_db, rng):
    """The clip in 1 s of lead-in and tail, with noise at the given SNR (None = clean)."""
    padded = np.concatenate([np.zeros(16000, np.float32), clip, np.zeros(16000, np.float32)])
    if snr_db is not None:
        start = rng.integers(0, len(noise) - len(padded))
        bg = noise[start:start + len(padded)]
        speech_power = np.mean(clip ** 2) + 1e-9
        bg_power = np.mean(bg ** 2) + 1e-9
        padded = padded + bg * np.sqrt(speech_power / (bg_power * 10 ** (snr_db / 10)))
    peak = np.max(np.abs(padded)) + 1e-9
    return (padded / peak * 0.8 * 32767).astype(np.int16)


def frame_scores(model, audio):
    model.reset()
    name = next(iter(model.models))
    return np.array([float(model.predict(audio[i:i + 1280])[name]) for i in range(0, len(audio) - 1279, 1280)])


def held(scores, patience):
    """Each frame's score as the phone sees it with `patience`: the lowest of the last n frames."""
    if patience <= 1:
        return scores
    windows = np.lib.stride_tricks.sliding_window_view(scores, patience)
    return np.concatenate([np.zeros(patience - 1), windows.min(axis=1)])


def wakes(scores, threshold, debounce_frames=25):
    count, last = 0, -10 ** 9
    for f in np.flatnonzero(scores >= threshold):
        if f - last >= debounce_frames:
            count, last = count + 1, f
    return count


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--work", required=True)
    parser.add_argument("--model", default=r"runs\hey_delta\hey_delta.onnx")
    args = parser.parse_args()
    work = Path(args.work)
    model_path = (work / args.model).resolve()

    from openwakeword.model import Model
    model = Model(wakeword_models=[str(model_path)], inference_framework="onnx")
    rng = np.random.default_rng(0)
    cache = work / "data" / "piper_voices"

    print("loading held-out background audio", flush=True)
    noise = background(work)
    hours = len(noise) / 16000 / 3600

    print("synthesizing unseen voices", flush=True)
    positives = synthesize(VOICES, PHRASES, cache)
    negatives = synthesize(VOICES, CONFUSABLE, cache)
    print(f"{len(positives)} positive clips, {len(negatives)} sound-alike clips, {hours:.1f} h background", flush=True)

    pos_scores = {snr: [frame_scores(model, mix(c, noise, snr, rng)) for _, _, c in positives] for snr in [None, 10, 5]}
    neg_scores = [frame_scores(model, mix(c, noise, None, rng)) for _, _, c in negatives]
    stream = (noise / (np.max(np.abs(noise)) + 1e-9) * 0.8 * 32767).astype(np.int16)
    stream_scores = frame_scores(model, stream)

    report = {"model": str(model_path), "background_hours": hours}
    for patience in [1, 2]:
        r = {"recall": {}, "sound_alike_wakes": {}, "false_wakes_per_hour": {}}
        for snr, runs in pos_scores.items():
            peaks = np.array([held(s, patience).max() for s in runs])
            key = "clean" if snr is None else f"{snr} dB"
            r["recall"][key] = {str(t): float(np.mean(peaks >= t)) for t in THRESHOLDS}
            r["recall"][key]["voices_missed_at_0.5"] = sorted({who for (who, _, _), p in zip(positives, peaks) if p < 0.5})
        peaks = np.array([held(s, patience).max() for s in neg_scores])
        r["sound_alike_wakes"] = {str(t): float(np.mean(peaks >= t)) for t in THRESHOLDS}
        by_phrase = {}
        for (_, text, _), p in zip(negatives, peaks):
            by_phrase.setdefault(text, []).append(p)
        r["sound_alike_wakes"]["by_phrase_at_0.5"] = {k: float(np.mean(np.array(v) >= 0.5)) for k, v in by_phrase.items()}
        r["false_wakes_per_hour"] = {str(t): wakes(held(stream_scores, patience), t) / hours for t in THRESHOLDS}
        report[f"patience_{patience}"] = r

    json.dump(report, open(str(model_path) + ".eval.json", "w"), indent=2)
    print(json.dumps(report, indent=2))


if __name__ == "__main__":
    sys.exit(main())
