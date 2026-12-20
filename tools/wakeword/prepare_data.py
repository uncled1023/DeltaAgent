"""Downloads and converts everything the "hey delta" training run needs, into a work folder
outside the repo (the data is ~25 GB). Safe to re-run: finished pieces are skipped.

    python prepare_data.py <work folder>

What it fetches:
  - the LibriTTS-R speaker-mixing TTS generator (for synthetic "hey delta" clips in ~900 voices)
  - ~2,000 h of precomputed openWakeWord features of ordinary audio (the generic negatives)
  - ~11 h of precomputed features for false-positive validation
  - MIT room impulse responses (echo/room augmentation)
  - part of AudioSet (speech, music, noise), converted to 16 kHz WAV, for background mixing
"""

import io
import json
import sys
import urllib.request
from pathlib import Path

import numpy as np
import scipy.io.wavfile
import scipy.signal
import soundfile

HF = "https://huggingface.co/datasets"
FEATURES = f"{HF}/davidscripka/openwakeword_features/resolve/main"
RIRS = "davidscripka/MIT_environmental_impulse_responses"
AUDIOSET = f"{HF}/agkphysics/AudioSet/resolve/main/data/bal_train"
GENERATOR = "https://github.com/rhasspy/piper-sample-generator/releases/download/v2.0.0/en_US-libritts_r-medium.pt"
# 8 of the 38 balanced-train parts: ~4,000 ten-second clips, ~11 h of varied background.
AUDIOSET_PARTS = ["00", "05", "10", "15", "20", "25", "30", "35"]


def download(url: str, dest: Path) -> None:
    if dest.exists() and dest.stat().st_size > 0:
        return
    print(f"downloading {dest.name}")
    dest.parent.mkdir(parents=True, exist_ok=True)
    tmp = dest.with_suffix(dest.suffix + ".part")
    with urllib.request.urlopen(url) as response, open(tmp, "wb") as out:
        while chunk := response.read(1 << 22):
            out.write(chunk)
    tmp.replace(dest)


def to_16k_int16(audio: np.ndarray, rate: int) -> np.ndarray:
    if audio.ndim > 1:
        audio = audio.mean(axis=1)
    if rate != 16000:
        g = np.gcd(rate, 16000)
        audio = scipy.signal.resample_poly(audio, 16000 // g, rate // g)
    return (np.clip(audio, -1, 1) * 32767).astype(np.int16)


def main(work: Path) -> None:
    data = work / "data"
    download(GENERATOR, work / "piper-sample-generator" / "models" / "en_US-libritts_r-medium.pt")
    download(f"{FEATURES}/validation_set_features.npy", data / "validation_set_features.npy")
    download(f"{FEATURES}/openwakeword_features_ACAV100M_2000_hrs_16bit.npy",
             data / "openwakeword_features_ACAV100M_2000_hrs_16bit.npy")

    rir_dir = data / "mit_rirs"
    rir_dir.mkdir(parents=True, exist_ok=True)
    with urllib.request.urlopen(f"https://huggingface.co/api/datasets/{RIRS}/tree/main/16khz") as r:
        rirs = [x["path"] for x in json.load(r) if x["path"].endswith(".wav")]
    for path in rirs:
        download(f"{HF}/{RIRS}/resolve/main/{path}", rir_dir / Path(path).name)
    print(f"{len(list(rir_dir.glob('*.wav')))} impulse responses")

    import pyarrow.parquet as pq

    background = data / "audioset_16k"
    background.mkdir(parents=True, exist_ok=True)
    for part in AUDIOSET_PARTS:
        parquet = data / "audioset_parquet" / f"{part}.parquet"
        download(f"{AUDIOSET}/{part}.parquet", parquet)
        done_marker = background / f".part{part}.done"
        if done_marker.exists():
            continue
        print(f"converting AudioSet part {part}")
        table = pq.read_table(parquet, columns=["video_id", "audio"])
        for row in table.to_pylist():
            try:
                audio, rate = soundfile.read(io.BytesIO(row["audio"]["bytes"]), dtype="float32")
            except Exception as ex:  # a few clips are damaged
                print(f"  skipped {row['video_id']}: {ex}")
                continue
            scipy.io.wavfile.write(background / f"{row['video_id']}.wav", 16000, to_16k_int16(audio, rate))
        done_marker.touch()
    print(f"{len(list(background.glob('*.wav')))} background clips")


if __name__ == "__main__":
    if len(sys.argv) < 2:
        raise SystemExit("usage: python prepare_data.py <work folder>")
    main(Path(sys.argv[1]))
