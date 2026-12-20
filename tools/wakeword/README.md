# "Hey Delta" wake word

The model that lets the phone wake on **"hey Delta"**. It is an
[openWakeWord](https://github.com/dscripka/openWakeWord) model, trained on synthetic speech. How the
phone uses it is in [docs/voice.md](../../docs/interfaces/voice.md#hey-delta).

The three ONNX files the phone runs live in
`src/Interfaces/Phone/Delta.Phone/Resources/Raw/wakeword/`:

| File | What | From |
|------|------|------|
| `melspectrogram.onnx` | audio → 32-bin mel spectrogram | openWakeWord v0.5.1 release |
| `embedding_model.onnx` | 76 mel frames → 96-value speech embedding (Google's `speech_embedding`) | openWakeWord v0.5.1 release |
| `hey_delta.onnx` | 16 embeddings (1.28 s) → wake score 0..1 | trained here |

## How it's trained

1. **Positives:** about 50,000 clips of "hey delta" from the LibriTTS-R generator in
   [piper-sample-generator](https://github.com/rhasspy/piper-sample-generator). The generator blends
   pairs of its ~900 voices, at three speeds.
2. **Adversarial negatives:** about 50,000 clips of phrases that sound close but shouldn't wake it.
   - phonetic neighbours and the partial phrases "hey" and "delta" (made by openWakeWord)
   - the phrases in `hey_delta.yml`: the other assistants, "Delta airlines", "hey Della" and so on
3. **Augmentation:** each clip, twice over, gets:
   - background audio mixed in: about 11 h of AudioSet speech, music and noise
   - one of 270 MIT room echoes
   - EQ, distortion, pitch and gain changes
4. **Generic negatives:** about 2,000 h of everyday audio (ACAV100M), as precomputed features.
5. **Validation:** about 11 h of mixed audio, used to measure false wakes per hour.

6. **Hard negatives:** 25,000 more clips of the phrases under `hard_negative_phrases`, mostly the word
   "delta" in other company ("the delta", "Delta airlines", "ask Delta about it") and near-misses
   ("hey Dalton", "hey Della"). They're kept as their own set with a fixed share of every batch.
   Mixed into the automatic sound-alikes, each phrase appeared about once, and the first model
   woke on "the delta" 40% of the time.
7. **Real audio as negatives:** the same ~11 h of AudioSet, as features without augmentation.

The model itself is openWakeWord's small fully connected network (layer size 64). It's trained in
three cycles that raise the weight on negatives. The checkpoints with the best recall at the target
false-wake rate are averaged into the final model.

## Retraining

Needs Windows, Python 3.10, an NVIDIA GPU (a 6 GB GTX 1060 works) and about 40 GB of disk for the
work folder. The work folder lives outside the repo: Delta uses `wakeword-training` in its data
folder unless `WakeWordWork` in its `setup.json` says otherwise. Set it up once:

```powershell
$work = "$env:ProgramData\Delta\wakeword-training"   # or wherever WakeWordWork points
git clone https://github.com/dscripka/openWakeWord.git $work\openWakeWord
git clone https://github.com/rhasspy/piper-sample-generator.git $work\piper-sample-generator
python -m venv $work\.venv
& $work\.venv\Scripts\pip install torch==2.5.1 torchaudio==2.5.1 --index-url https://download.pytorch.org/whl/cu124
& $work\.venv\Scripts\pip install -r tools\wakeword\requirements.txt
& $work\.venv\Scripts\pip install --no-deps -e $work\openWakeWord -e $work\piper-sample-generator
# piper-sample-generator's piper_train package sits at its repo root, outside the installed package
Set-Content $work\.venv\Lib\site-packages\piper_sg_root.pth "$work\piper-sample-generator"
& $work\.venv\Scripts\python -c "import openwakeword.utils as u; u.download_models([])"
& $work\.venv\Scripts\python tools\wakeword\prepare_data.py $work
```

`torch` is pinned to 2.5.1. Newer torchaudio dropped the audio I/O that openWakeWord's
augmentation (speechbrain, torch-audiomentations) uses.

Then train. Each step can be re-run: generation tops up to the configured counts, and feature
files are reused unless you pass `--overwrite`.

```powershell
& $work\.venv\Scripts\python tools\wakeword\train_hey_delta.py --work $work --generate --augment --train
```

On the home server's GTX 1060 and 24-core Xeon, generation takes about 1.5 h, augmentation and
features about 1 h, and training about 1 h.

The result is `$work\runs\hey_delta\hey_delta.onnx`. Copy it to
`src/Interfaces/Phone/Delta.Phone/Resources/Raw/wakeword/`. Then regenerate the test fixture, so the C#
port is checked against the new model:

```powershell
& $work\.venv\Scripts\python tools\wakeword\reference_scores.py `
    tests\Delta.Phone.Tests\Fixtures\wakeword\hey_delta_clip.wav `
    src\Interfaces\Phone\Delta.Phone\Resources\Raw\wakeword\hey_delta.onnx `
    tests\Delta.Phone.Tests\Fixtures\wakeword\hey_delta_clip.json
dotnet test tests\Delta.Phone.Tests --filter WakeWordTests
```

## Retraining from the phone

**Settings → Voice → Hey Delta → Retrain with my voice** does the whole loop on its own:

1. **Upload:** the phone sends Delta every recording it doesn't have yet.
   - the "Teach it your voice" takes
   - what the listener kept, when "Keep recordings for tuning" is on

   It uses `PUT /api/wakeword/recordings/…`, and Delta stores them in `wakeword` in its data folder.
2. **Train:** `POST /api/wakeword/retrain` starts Delta's `WakeWordTrainer`. It runs
   `retrain.py` (published with Delta, from this folder) with the work folder's venv, on the GPU.
   - **Label:** Whisper (`small.en`, on the CPU) marks which recordings contain "hey Delta" and
     where it ends. Only that yes/no and the time go in `labels.json`; transcripts aren't kept.
   - **Hold out:** a stable quarter of the recordings, and every `_04` / `_08` take, for judging.
   - **Features:** your takes, augmented to about 20,000 clips, plus the "hey Delta"s found in
     real use as positives. Your "should not wake" takes are augmented the same way, and the
     recordings without "hey Delta" go in as your home's own negatives.
   - **Train** on those plus the synthetic data already in the work folder, about 45 minutes.
   - **Judge** against the current model on the held-out audio, at the phone's Normal setting:
     how many "hey Delta"s it catches and how many times it wakes falsely.
3. **Keep or reject:** the new model is kept (`models/hey_delta_vN.onnx`) only if it catches at
   least as many, wakes falsely no more often, and is better on at least one of the two. Either
   way Delta sends a notification with the numbers.
4. **Install:** the phone downloads a kept model (`GET /api/wakeword/model`) into its files folder
   and restarts the listener on it. No app update is needed.

Settings shows the retrain's progress and which model is in use. The first retrain also labels
every recording, about 5 s each. After that only new recordings need labelling.

## Results

`evaluate.py` tests the model on audio it never trained on:
- **Unseen voices:** 44 standard Piper voices, not the LibriTTS-R generator. They're US, British
  (VCTK) and non-native (L2-ARCTIC) speakers, saying "hey Delta" at three speeds, clean and over
  held-out AudioSet noise.
- **Sound-alikes:** 18 phrases in the same voices.
- **False wakes:** 1.9 h of AudioSet parts that weren't used in training.

"Patience 2" means 2 frames in a row must reach the threshold, which is what Less and Normal use
on the phone.

| Model (2026-11-26) | Trigger | Clean | 10 dB | 5 dB | Sound-alikes | False wakes per hour |
|---|---|---|---|---|---|---|
| v1 (no hard negatives, layer 32) | 0.5, 1 frame | 90% | 78% | 65% | 14% | 3.7 |
| v1 | 0.5, 2 frames | 83% | 71% | 58% | 7% | 1.6 |
| **v2 (shipped)** | 0.5, 1 frame | 91% | 79% | 67% | 11% | 1.1 |
| **v2** | **0.5, 2 frames (Normal)** | **81%** | **72%** | **58%** | **6%** | **0** |
| v2 | 0.3, 1 frame (More) | 94% | 81% | 70% | 13% | 1.6 |
| v2 | 0.7, 2 frames (Less) | 77% | 68% | 55% | 4% | 0 |

Two caveats:
- **Accents:** most misses are the L2-ARCTIC non-native voices; native US and British voices do
  better.
- **Near-identical sounds still wake it at Normal:** "hey Dalton" (33%), "a delta" with "a" said
  "ay" (23%), "the delta" (16%). "Delta airlines" (4%) and "hey Della" (1%) are mostly gone.

The voices are synthetic. Real-world numbers depend on your voice, your mic and your rooms.

## Tuning

- **False wakes from a particular phrase:** add it to `hard_negative_phrases` and retrain.
- **Misses:** try the "More" sensitivity in Settings first. It wakes on one frame at 0.3, where
  Normal needs two frames in a row at 0.5; "Less" needs two at 0.7. The values are
  `WakeWordListener.Trigger`.
- **Your own voice:** recordings of you saying "hey Delta" on the phone would let openWakeWord
  train a small speaker-specific verifier on top of this model. That isn't built yet.
