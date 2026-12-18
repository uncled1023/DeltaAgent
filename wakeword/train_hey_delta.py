"""Trains Delta's "hey delta" wake word with openWakeWord, on Windows.

openWakeWord's own train.py is Linux-only (it imports an old fork of the TTS sample generator and
feeds training batches through worker processes that can't be pickled on Windows). This driver
runs the same recipe, using its model and data code, with those two pieces done the Windows way:
current piper-sample-generator (whose 22.05 kHz output is resampled to 16 kHz here) and an
in-process, thread-prefetched batch loader.

    python train_hey_delta.py --work <work folder> --generate --augment --train

Steps can be run separately and re-run: generation tops up to the configured counts, feature
files are reused unless --overwrite.
"""

import argparse
import logging
import os
import queue
import shutil
import sys
import threading
import uuid
from pathlib import Path

import numpy as np
import scipy.io.wavfile
import scipy.signal
import torch
import yaml

logging.basicConfig(level=logging.INFO, format="%(asctime)s %(levelname)s %(message)s")
for noisy in ("piper_sample_generator", "piper_sample_generator.__main__", "matplotlib", "numba"):
    logging.getLogger(noisy).setLevel(logging.WARNING)

LOG = logging.getLogger("hey_delta")


# ---- 1. synthetic clips ----------------------------------------------------------------------

def resample_dir_to_16k(raw: Path, dest: Path) -> None:
    """Moves each 22.05 kHz clip in raw/ to dest/ at 16 kHz (what openWakeWord trains on)."""
    for wav in raw.glob("*.wav"):
        try:
            rate, audio = scipy.io.wavfile.read(wav)
        except Exception:  # cut off mid-write by an interrupted run
            wav.unlink()
            continue
        if rate != 16000:
            g = np.gcd(rate, 16000)
            audio = scipy.signal.resample_poly(audio.astype(np.float32), 16000 // g, rate // g)
            audio = np.clip(audio, -32768, 32767).astype(np.int16)
        scipy.io.wavfile.write(dest / wav.name, 16000, audio)
        wav.unlink()


def generate(texts, n_wanted, dest: Path, cfg, batch_size, noise):
    from piper_sample_generator.__main__ import generate_samples

    dest.mkdir(parents=True, exist_ok=True)
    have = len(list(dest.glob("*.wav")))
    if have >= 0.95 * n_wanted:
        LOG.info("%s: %d clips already, skipping", dest.name, have)
        return
    raw = dest.parent / (dest.name + "_raw")
    if raw.exists():
        resample_dir_to_16k(raw, dest)  # an interrupted run's leftovers
        have = len(list(dest.glob("*.wav")))
    raw.mkdir(exist_ok=True)
    remaining = n_wanted - have
    LOG.info("%s: generating %d clips", dest.name, remaining)
    # In chunks, so an interruption loses at most one chunk and progress is visible.
    chunk = 2000
    while remaining > 0:
        n = min(chunk, remaining)
        generate_samples(
            text=texts,
            output_dir=raw,
            model=cfg["generator_model"],
            max_samples=n,
            batch_size=batch_size,
            noise_scales=[noise],
            noise_scale_ws=[noise],
            length_scales=[0.75, 1.0, 1.25],
            slerp_weights=[0.0, 0.5, 1.0],
            max_speakers=cfg.get("max_speakers"),
            file_names=[uuid.uuid4().hex + ".wav" for _ in range(n)],
        )
        resample_dir_to_16k(raw, dest)
        torch.cuda.empty_cache()
        remaining -= n
        LOG.info("%s: %d left", dest.name, remaining)
    shutil.rmtree(raw, ignore_errors=True)


def adversarial_texts(cfg, n):
    from openwakeword.data import generate_adversarial_texts

    texts = list(cfg.get("custom_negative_phrases", []))
    for phrase in cfg["target_phrase"]:
        texts.extend(generate_adversarial_texts(
            input_text=phrase, N=n // len(cfg["target_phrase"]),
            include_partial_phrase=1.0, include_input_words=0.2))
    return texts


def step_generate(cfg, dirs):
    batch = cfg["tts_batch_size"]
    generate(cfg["target_phrase"], cfg["n_samples"], dirs["positive_train"], cfg, batch, 0.98)
    generate(cfg["target_phrase"], cfg["n_samples_val"], dirs["positive_test"], cfg, batch, 1.0)
    # Adversarial phrases are longer, so smaller batches (half fits a 6 GB GPU).
    generate(adversarial_texts(cfg, cfg["n_samples"]), cfg["n_samples"], dirs["negative_train"], cfg,
             max(1, batch // 2), 0.98)
    generate(adversarial_texts(cfg, cfg["n_samples_val"]), cfg["n_samples_val"], dirs["negative_test"], cfg,
             max(1, batch // 2), 1.0)
    if cfg.get("hard_negative_phrases"):
        generate(cfg["hard_negative_phrases"], cfg["n_hard_negative"], dirs["hardneg_train"], cfg,
                 max(1, batch // 2), 0.98)
        generate(cfg["hard_negative_phrases"], cfg["n_hard_negative_val"], dirs["hardneg_test"], cfg,
                 max(1, batch // 2), 1.0)


# ---- 2. augmentation + features ---------------------------------------------------------------

def clip_length(dirs) -> int:
    """Training window: ~median positive clip + 750 ms, at least 2 s (openWakeWord's rule)."""
    clips = list(dirs["positive_test"].glob("*.wav"))
    rng = np.random.default_rng(0)
    lengths = [scipy.io.wavfile.read(clips[i])[1].shape[0] for i in rng.integers(0, len(clips), 50)]
    total = int(round(np.median(lengths) / 1000) * 1000) + 12000
    if total < 32000 or abs(total - 32000) <= 4000:
        total = 32000
    return total


def compute_features_from_generator(generator, n_total, clip_duration, output_file, ncpu):
    """openWakeWord's utils.compute_features_from_generator, Windows-safe.

    The original trims unused rows by writing a copy and deleting the original while its own
    memory-map of that file is still open, which Windows refuses. This writes into a memmap, closes
    it, and only then trims (when the generator came up short).
    """
    from numpy.lib.format import open_memmap
    from openwakeword.utils import AudioFeatures
    from tqdm import tqdm

    F = AudioFeatures(device="cpu")
    rows, cols = F.get_embedding_shape(clip_duration / 16000)
    fp = open_memmap(output_file, mode="w+", dtype=np.float32, shape=(n_total, rows, cols))
    filled = 0
    for audio in tqdm(generator, desc="Computing features"):
        if filled >= n_total:
            break
        features = F.embed_clips(audio, batch_size=audio.shape[0], ncpu=ncpu)[: n_total - filled]
        fp[filled:filled + features.shape[0]] = features
        filled += features.shape[0]
        fp.flush()
    del fp  # close the mapping before touching the file again
    if filled < n_total:
        full = np.load(output_file, mmap_mode="r")
        trimmed = np.array(full[:filled])
        del full
        np.save(output_file, trimmed)
    LOG.info("%s: %d rows", Path(output_file).name, filled)


def step_augment(cfg, dirs, out: Path, overwrite: bool):
    from openwakeword.data import augment_clips

    total = clip_length(dirs)
    LOG.info("clip window: %d samples", total)
    rirs = [str(p) for d in cfg["rir_paths"] for p in Path(d).glob("*.wav")]
    background = []
    for d, dup in zip(cfg["background_paths"], cfg["background_paths_duplication_rate"]):
        background.extend([str(p) for p in Path(d).glob("*.wav")] * dup)
    LOG.info("%d impulse responses, %d background clips", len(rirs), len(background))

    names = ["positive_train", "negative_train", "positive_test", "negative_test"]
    if cfg.get("hard_negative_phrases"):
        names += ["hardneg_train", "hardneg_test"]
    for name in names:
        target = out / f"{name.replace('_', '_features_')}.npy"
        if target.exists() and not overwrite:
            LOG.info("%s exists, skipping", target.name)
            continue
        clips = [str(p) for p in dirs[name].glob("*.wav")] * cfg["augmentation_rounds"]
        np.random.shuffle(clips)
        gen = augment_clips(clips, total_length=total, batch_size=cfg["augmentation_batch_size"],
                            background_clip_paths=background, RIR_paths=rirs)
        LOG.info("features for %s (%d clips)", name, len(clips))
        compute_features_from_generator(gen, n_total=len(clips), clip_duration=total,
                                        output_file=str(target), ncpu=max(1, (os.cpu_count() or 2) // 2))

    if cfg.get("negative_audio_paths"):
        target = out / "audioset_negative_features.npy"
        if target.exists() and not overwrite:
            LOG.info("%s exists, skipping", target.name)
        else:
            clips = [p for d in cfg["negative_audio_paths"] for p in Path(d).glob("*.wav")]
            LOG.info("features for real negative audio (%d clips)", len(clips))
            compute_features_from_generator(real_audio_batches(clips), n_total=len(clips),
                                            clip_duration=REAL_CLIP, output_file=str(target),
                                            ncpu=max(1, (os.cpu_count() or 2) // 2))


REAL_CLIP = 160000  # AudioSet clips are 10 s


def real_audio_batches(clips, batch=32):
    """Real recordings as they are (no augmentation), cut or padded to 10 s, in batches."""
    for i in range(0, len(clips), batch):
        rows = []
        for path in clips[i:i + batch]:
            _, audio = scipy.io.wavfile.read(path)
            audio = audio[:REAL_CLIP]
            rows.append(np.pad(audio, (0, REAL_CLIP - len(audio))).astype(np.int16))
        yield np.stack(rows)


# ---- 2b. your own voice ---------------------------------------------------------------------------

POSITIVE_KEYS = ("positive", "user_positive")


def speech_span(audio: np.ndarray, pad: float = 0.25, max_seconds: float = 1.9) -> np.ndarray:
    """Cuts a take down to where the speech is (frames 12 dB over the take's quietest), padded."""
    frames = [audio[i:i + 1280].astype(np.float64) for i in range(0, len(audio) - 1279, 1280)]
    level = np.array([20 * np.log10(np.sqrt(np.mean(f ** 2)) / 32768 + 1e-9) for f in frames])
    loud = np.flatnonzero(level > level.min() + 12)
    if len(loud) == 0:
        return audio[: int(max_seconds * 16000)]
    start = max(0, loud[0] * 1280 - int(pad * 16000))
    end = min(len(audio), (loud[-1] + 1) * 1280 + int(pad * 16000))
    if end - start > max_seconds * 16000:
        end = start + int(max_seconds * 16000)  # keep the start: the phrase is what matters
    return audio[start:end]


def step_personal(cfg, dirs, out: Path, overwrite: bool):
    """Features from the phone's "Teach it your voice" takes and the listener's own recordings.

    Your "hey Delta" takes (except a few held out for testing) become positives and the "not_*"
    takes negatives, each augmented `repeats` times (noise, rooms, EQ, level). The listener's
    recordings that Whisper found no "hey delta" in become real negatives from your home.
    """
    from openwakeword.data import augment_clips

    p = cfg["personal"]
    total = clip_length(dirs)
    rirs = [str(x) for d in cfg["rir_paths"] for x in Path(d).glob("*.wav")]
    background = [str(x) for d in cfg["background_paths"] for x in Path(d).glob("*.wav")]
    takes = sorted(Path(p["voice_dir"]).rglob("*.wav"))
    held_out = lambda f: any(h in f.stem for h in p["holdout"])
    sets = {
        "user_positive": [f for f in takes if f.stem.startswith("hey_delta") and not held_out(f)],
        "user_holdout": [f for f in takes if f.stem.startswith("hey_delta") and held_out(f)],
        "user_negative": [f for f in takes if f.stem.startswith("not_")],
    }
    for name, files in sets.items():
        clips_dir = out / f"{name}_clips"
        clips_dir.mkdir(exist_ok=True)
        for f in files:
            _, audio = scipy.io.wavfile.read(f)
            scipy.io.wavfile.write(clips_dir / f"{f.parent.name}_{f.name}", 16000, speech_span(audio))
        LOG.info("%s: %d takes", name, len(files))

    for name in ["user_positive", "user_negative"]:
        target = out / f"{name}_features.npy"
        if target.exists() and not overwrite:
            LOG.info("%s exists, skipping", target.name)
            continue
        clips = [str(x) for x in (out / f"{name}_clips").glob("*.wav")] * p["repeats"]
        np.random.shuffle(clips)
        gen = augment_clips(clips, total_length=total, batch_size=cfg["augmentation_batch_size"],
                            background_clip_paths=background, RIR_paths=rirs)
        LOG.info("features for %s (%d augmented clips)", name, len(clips))
        compute_features_from_generator(gen, n_total=len(clips), clip_duration=total, output_file=str(target),
                                        ncpu=max(1, (os.cpu_count() or 2) // 2))

    target = out / "room_negative_features.npy"
    if not target.exists() or overwrite:
        exclude = set(Path(p["room_exclude_file"]).read_text(encoding="utf-8").split()) if Path(p["room_exclude_file"]).exists() else set()
        room = [x for x in Path(p["room_dir"]).rglob("*.wav") if x.name not in exclude]
        LOG.info("room negatives: %d recordings (%d left out: they contain the wake word)", len(room), len(exclude))
        compute_features_from_generator(real_audio_batches(room), n_total=len(room), clip_duration=REAL_CLIP,
                                        output_file=str(target), ncpu=max(1, (os.cpu_count() or 2) // 2))


# ---- 3. training -------------------------------------------------------------------------------

class Prefetch(torch.utils.data.IterableDataset):
    """Builds batches on a background thread (Windows can't hand the generator to worker processes)."""

    def __init__(self, generator, depth=32):
        self.q: queue.Queue = queue.Queue(maxsize=depth)

        def fill():
            for item in generator:
                self.q.put(item)

        threading.Thread(target=fill, daemon=True).start()

    def __iter__(self):
        while True:
            yield self.q.get()


def step_train(cfg, out: Path):
    from openwakeword.data import mmap_batch_generator
    from openwakeword.train import Model

    input_shape = np.load(out / "positive_features_test.npy", mmap_mode="r").shape[1:]
    LOG.info("model input %s", input_shape)
    oww = Model(n_classes=1, input_shape=input_shape, model_type=cfg["model_type"],
                layer_dim=cfg["layer_size"], seconds_per_example=1280 * input_shape[0] / 16000)

    def to_windows(x, n=input_shape[0]):
        # The generic negatives are stored as long feature runs; cut them into model-sized windows.
        if x.shape[1] != n:
            x = np.vstack(x)
            return np.array([x[i:i + n, :] for i in range(0, x.shape[0] - n, n)])
        return x

    files = dict(cfg["feature_data_files"])
    data_transforms = {key: to_windows for key in files}
    files["positive"] = str(out / "positive_features_train.npy")
    files["adversarial_negative"] = str(out / "negative_features_train.npy")
    if (out / "hardneg_features_train.npy").exists():
        files["hard_negative"] = str(out / "hardneg_features_train.npy")
    if (out / "audioset_negative_features.npy").exists():
        files["audioset_negative"] = str(out / "audioset_negative_features.npy")
        data_transforms["audioset_negative"] = to_windows  # 10 s runs, cut into model-sized windows
    for name in ["user_positive", "user_negative"]:
        if (out / f"{name}_features.npy").exists():
            files[name] = str(out / f"{name}_features.npy")
    if (out / "room_negative_features.npy").exists():
        files["room_negative"] = str(out / "room_negative_features.npy")
        data_transforms["room_negative"] = to_windows
    label_transforms = {key: (lambda x: [1 for _ in x]) if key in POSITIVE_KEYS else (lambda x: [0 for _ in x])
                        for key in files}

    per_class = {key: n for key, n in cfg["batch_n_per_class"].items() if key in files}
    LOG.info("batch: %s", per_class)
    batches = mmap_batch_generator(files, n_per_class=per_class,
                                   data_transform_funcs=data_transforms, label_transform_funcs=label_transforms)
    X_train = torch.utils.data.DataLoader(Prefetch(batches), batch_size=None, num_workers=0)

    fp = np.load(cfg["false_positive_validation_data_path"])
    fp = np.array([fp[i:i + input_shape[0]] for i in range(0, fp.shape[0] - input_shape[0], 1)])
    X_val_fp = torch.utils.data.DataLoader(
        torch.utils.data.TensorDataset(torch.from_numpy(fp), torch.zeros(fp.shape[0])), batch_size=len(fp))

    pos = np.load(out / "positive_features_test.npy")
    neg = np.load(out / "negative_features_test.npy")
    if (out / "hardneg_features_test.npy").exists():
        neg = np.vstack((neg, np.load(out / "hardneg_features_test.npy")))
    labels = np.hstack((np.ones(pos.shape[0]), np.zeros(neg.shape[0]))).astype(np.float32)
    X_val = torch.utils.data.DataLoader(
        torch.utils.data.TensorDataset(torch.from_numpy(np.vstack((pos, neg))), torch.from_numpy(labels)),
        batch_size=len(labels))

    best = oww.auto_train(X_train=X_train, X_val=X_val, false_positive_val_data=X_val_fp,
                          steps=cfg["steps"], max_negative_weight=cfg["max_negative_weight"],
                          target_fp_per_hour=cfg["target_false_positives_per_hour"])
    oww.export_model(model=best, model_name=cfg["model_name"], output_dir=str(out))
    LOG.info("saved %s", out / f"{cfg['model_name']}.onnx")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--work", required=True)
    parser.add_argument("--config", default=str(Path(__file__).with_name("hey_delta.yml")))
    parser.add_argument("--generate", action="store_true")
    parser.add_argument("--augment", action="store_true")
    parser.add_argument("--personal", action="store_true", help="features from your own recordings (config 'personal')")
    parser.add_argument("--train", action="store_true")
    parser.add_argument("--overwrite", action="store_true", help="recompute feature files")
    args = parser.parse_args()

    cfg = yaml.safe_load(open(args.config, encoding="utf-8"))
    os.chdir(args.work)  # config paths are relative to the work folder
    out = Path(cfg["output_dir"]).resolve() / cfg["model_name"]
    out.mkdir(parents=True, exist_ok=True)
    dirs = {name: out / name for name in ["positive_train", "positive_test", "negative_train", "negative_test",
                                          "hardneg_train", "hardneg_test"]}
    LOG.info("work %s, CUDA %s", os.getcwd(), torch.cuda.is_available())

    if args.generate:
        step_generate(cfg, dirs)
    if args.augment:
        step_augment(cfg, dirs, out, args.overwrite)
    if args.personal:
        step_personal(cfg, dirs, out, args.overwrite)
    if args.train:
        step_train(cfg, out)


if __name__ == "__main__":
    sys.exit(main())
