"""Retrains "hey Delta" on your own recordings and decides whether the new model is better.

Delta runs this when you tap "Retrain with my voice" (Settings → Voice → Hey Delta):

    python retrain.py --work <work folder> --voice <dir> --room <dir> \\
        --current <current model.onnx> --out <job dir>

1. **Label** the listener's recordings (`--room`) with Whisper, on this machine: does each one
   contain "hey Delta", and where it ends. Only that is kept (labels.json), not what was said.
2. **Split:** a stable quarter of the recordings, and the `_04` / `_08` takes of each style, are
   held out for judging.
3. **Features** from your takes (`--voice`), augmented, plus the "hey Delta"s found in recordings
   (positives) and the recordings without one (your home, as negatives).
4. **Train** on those plus the synthetic data already prepared in the work folder.
5. **Judge** the new model against `--current` on the held-out audio, at the phone's Normal
   setting (0.5 on two frames in a row). It's accepted only if it catches at least as many and
   wakes falsely no more often, and is better on at least one of the two.

Progress goes to stdout as "STEP <name>: <detail>" lines; the verdict to <out>/result.json, and
an accepted model to <out>/candidate.onnx.
"""

import argparse
import hashlib
import json
import os
import re
import shutil
import sys
from pathlib import Path

import numpy as np
import scipy.io.wavfile

os.environ.setdefault("KMP_DUPLICATE_LIB_OK", "TRUE")  # torch and ctranslate2 each bring OpenMP

sys.path.insert(0, str(Path(__file__).parent))
import train_hey_delta as t  # noqa: E402

# "hey Delta" as Whisper writes it ("Hey, Delta.", "Hi Delta"); not "a delta" or "the delta".
WAKE = re.compile(r"\b(hey|hay|hi)[,.!]?\s+delta\b", re.IGNORECASE)
HOLDOUT_TAKES = ("_04", "_08")


def step(name, detail=""):
    print(f"STEP {name}: {detail}", flush=True)


def held_out_recording(name: str) -> bool:
    return int(hashlib.sha1(name.encode()).hexdigest(), 16) % 4 == 0


def held_out_take(path: Path) -> bool:
    return path.stem.endswith(HOLDOUT_TAKES)


# ---- 1. labels --------------------------------------------------------------------------------

def label(room: Path, labels_file: Path) -> dict:
    labels = json.loads(labels_file.read_text()) if labels_file.exists() else {}
    todo = [p for p in sorted(room.glob("*.wav")) if p.name not in labels]
    step("label", f"{len(todo)} new recordings to check ({len(labels)} already labelled)")
    if todo:
        from faster_whisper import WhisperModel

        whisper = WhisperModel("small.en", device="cpu", compute_type="int8", cpu_threads=8)
        for i, path in enumerate(todo):
            try:
                segments, _ = whisper.transcribe(str(path), beam_size=3, word_timestamps=True,
                                                 condition_on_previous_text=False)
                words = [w for s in segments for w in (s.words or [])]
            except Exception:  # damaged file
                labels[path.name] = {"wake": False, "bad": True}
                continue
            text = " ".join(w.word.strip() for w in words)
            ends = []
            for m in WAKE.finditer(text):
                # The word "delta" that closes this match: find its end time.
                upto = len(text[: m.end()].split())
                ends.append(round(float(words[upto - 1].end), 2))
            labels[path.name] = {"wake": bool(ends), "ends": ends}
            if (i + 1) % 25 == 0:
                step("label", f"{i + 1} of {len(todo)}")
                labels_file.write_text(json.dumps(labels))
        labels_file.write_text(json.dumps(labels))
    return labels


# ---- 3. personal features -----------------------------------------------------------------------

def personal_features(cfg, dirs, out: Path, voice: Path, room: Path, labels: dict):
    from openwakeword.data import augment_clips

    total = t.clip_length(dirs)
    rirs = [str(x) for d in cfg["rir_paths"] for x in Path(d).glob("*.wav")]
    background = [str(x) for d in cfg["background_paths"] for x in Path(d).glob("*.wav")]
    takes = sorted(voice.rglob("*.wav"))

    clip_sets = {"user_positive": [], "user_negative": []}
    for f in takes:
        if held_out_take(f):
            continue
        kind = "user_negative" if f.stem.startswith("not_") else "user_positive" if f.stem.startswith("hey_delta") else None
        if kind:
            clip_sets[kind].append(t.speech_span(scipy.io.wavfile.read(f)[1]))
    # "hey Delta" said for real, found in the listener's recordings: 1.6 s up to the end of "delta".
    live = 0
    for name, lab in labels.items():
        if lab.get("wake") and not held_out_recording(name) and (room / name).exists():
            audio = scipy.io.wavfile.read(room / name)[1]
            for end in lab["ends"]:
                stop = min(len(audio), int((end + 0.2) * 16000))
                clip = audio[max(0, stop - int(1.8 * 16000)):stop]
                if len(clip) > 8000:
                    clip_sets["user_positive"].append(clip)
                    live += 1
    step("features", f"{len(clip_sets['user_positive'])} of your \"hey Delta\"s ({live} from real use), "
                     f"{len(clip_sets['user_negative'])} \"shouldn't wake\" takes")

    for name, clips in clip_sets.items():
        target = out / f"{name}_features.npy"
        target.unlink(missing_ok=True)
        if not clips:
            continue
        clip_dir = out / f"{name}_clips"
        shutil.rmtree(clip_dir, ignore_errors=True)
        clip_dir.mkdir()
        for i, clip in enumerate(clips):
            scipy.io.wavfile.write(clip_dir / f"{i:04d}.wav", 16000, clip.astype(np.int16))
        # ~20,000 augmented clips however many takes there are (at most 1,000 per take).
        repeats = max(1, min(1000, 20000 // len(clips)))
        paths = [str(p) for p in clip_dir.glob("*.wav")] * repeats
        np.random.shuffle(paths)
        gen = augment_clips(paths, total_length=total, batch_size=cfg["augmentation_batch_size"],
                            background_clip_paths=background, RIR_paths=rirs)
        step("features", f"{name}: {len(paths)} augmented clips")
        t.compute_features_from_generator(gen, n_total=len(paths), clip_duration=total, output_file=str(target),
                                          ncpu=max(1, (os.cpu_count() or 2) // 2))

    target = out / "room_negative_features.npy"
    target.unlink(missing_ok=True)
    quiet = [room / n for n, lab in labels.items()
             if not lab.get("wake") and not lab.get("bad") and not held_out_recording(n) and (room / n).exists()]
    if quiet:
        step("features", f"{len(quiet)} recordings from your home as negatives")
        t.compute_features_from_generator(t.real_audio_batches(quiet), n_total=len(quiet), clip_duration=t.REAL_CLIP,
                                          output_file=str(target), ncpu=max(1, (os.cpu_count() or 2) // 2))


# ---- 5. judging ---------------------------------------------------------------------------------

def normal_peak(model, audio: np.ndarray) -> float:
    """The highest score the phone's Normal setting would act on (the lower of 2 frames in a row)."""
    name = next(iter(model.models))
    padded = np.concatenate([np.zeros(16000, np.int16), audio.astype(np.int16), np.zeros(16000, np.int16)])
    model.reset()
    scores = np.array([model.predict(padded[i:i + 1280])[name] for i in range(0, len(padded) - 1279, 1280)])
    return float(np.minimum(scores[1:], scores[:-1]).max())


def judge(model_path: Path, voice: Path, room: Path, labels: dict) -> dict:
    from openwakeword.model import Model

    model = Model(wakeword_models=[str(model_path)], inference_framework="onnx")
    should, shouldnt = [], []
    for f in sorted(voice.rglob("*.wav")):
        if f.stem.startswith("not_"):
            shouldnt.append(("take " + f.stem, normal_peak(model, scipy.io.wavfile.read(f)[1])))
        elif f.stem.startswith("hey_delta") and held_out_take(f):
            should.append(("take " + f.stem, normal_peak(model, scipy.io.wavfile.read(f)[1])))
    for name, lab in labels.items():
        if held_out_recording(name) and not lab.get("bad") and (room / name).exists():
            peak = normal_peak(model, scipy.io.wavfile.read(room / name)[1])
            (should if lab.get("wake") else shouldnt).append((name, peak))
    caught = sum(p >= 0.5 for _, p in should)
    false = sum(p >= 0.5 for _, p in shouldnt)
    return {"caught": caught, "of": len(should), "false_wakes": false, "checked": len(shouldnt),
            "missed": [n for n, p in should if p < 0.5], "woke_on": [n for n, p in shouldnt if p >= 0.5]}


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--work", required=True)
    ap.add_argument("--voice", required=True)
    ap.add_argument("--room", required=True)
    ap.add_argument("--current", required=True)
    ap.add_argument("--out", required=True)
    ap.add_argument("--config", default=str(Path(__file__).with_name("hey_delta.yml")))
    args = ap.parse_args()

    import yaml
    cfg = yaml.safe_load(open(args.config, encoding="utf-8"))
    voice, room, out_dir = Path(args.voice).resolve(), Path(args.room).resolve(), Path(args.out).resolve()
    current = Path(args.current).resolve()
    out_dir.mkdir(parents=True, exist_ok=True)
    os.chdir(args.work)
    runs = Path(cfg["output_dir"]).resolve() / cfg["model_name"]
    dirs = {name: runs / name for name in ["positive_train", "positive_test", "negative_train", "negative_test",
                                          "hardneg_train", "hardneg_test"]}
    if not (runs / "positive_features_train.npy").exists():
        raise SystemExit("The synthetic training data isn't prepared in the work folder (see wakeword/README.md).")

    labels = label(room, Path(args.work) / "labels.json")
    personal_features(cfg, dirs, runs, voice, room, labels)

    step("train", "training the new model (about 45 minutes)")
    t.step_train(cfg, runs)
    candidate = out_dir / "candidate.onnx"
    shutil.copy(runs / f"{cfg['model_name']}.onnx", candidate)

    step("judge", "comparing it with the current model on audio it didn't train on")
    new, old = judge(candidate, voice, room, labels), judge(current, voice, room, labels)
    not_worse = new["caught"] >= old["caught"] and new["false_wakes"] <= old["false_wakes"]
    better = new["caught"] > old["caught"] or new["false_wakes"] < old["false_wakes"]
    accepted = not_worse and (better or new == old)
    if accepted:
        reason = (f"Catches {new['caught']} of {new['of']} (was {old['caught']}), "
                  f"false wakes {new['false_wakes']} of {new['checked']} (was {old['false_wakes']}).")
    elif new["caught"] < old["caught"]:
        reason = f"It caught fewer: {new['caught']} of {new['of']} against {old['caught']}. Kept the current model."
    else:
        reason = (f"It woke falsely more often: {new['false_wakes']} times against {old['false_wakes']} "
                  f"(on {', '.join(new['woke_on'][:3])}). Kept the current model.")
    result = {"accepted": accepted, "reason": reason, "new": new, "current": old}
    (out_dir / "result.json").write_text(json.dumps(result, indent=1))
    step("done", reason)


if __name__ == "__main__":
    main()
