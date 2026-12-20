# Voice (Phase 3)

The FR955 has no microphone or speaker, so the phone does all the audio:

```
watch START ─▶ phone: SpeechRecognizer (on-device first, then the default/cloud one)
            ◀─ "listening" / "heard" / "thinking"
phone ─▶ Home Assistant ─▶ reply ─▶ watch (short, in parts) + text-to-speech (full)
```

## Watch controls

Taps on the screen do nothing except wake it. The watch turns the backlight
on by itself when it starts listening and when a reply arrives. Before this,
the tap that woke the backlight counted as START and restarted the question.

- **START:** talk. Ignored while a question is still on its way. Press it
  again to finish early.
- **BACK:** while listening or waiting, cancels and goes home. On a reply,
  error or history entry, goes home. On the home screen, exits the app.
- **Hold UP:** the menu: Tell me more, Talk, Quick questions, Ping phone.
- **UP/DOWN or swipe:** scroll the reply.
- **Red dot at the top:** the phone's microphone is on.

## Phone pieces

- **`Voice/SpeechListener`:** one-shot `SpeechRecognizer`.
  - On Android 12+ it first tries `createOnDeviceSpeechRecognizer`. On the
    Pixel that's Android System Intelligence: private, and it works offline.
  - If the language isn't available on the device, it retries once with the
    default recognizer, which may use Google's servers.
- **`Voice/ReplySpeaker`:** MAUI `TextToSpeech`, with markdown and emoji
  stripped. The setting **Read replies aloud** can be Never, Only with
  headphones connected (the default), or Always.
- **`Voice/AudioRouting`:** detects headphones, and on a best-effort basis
  routes capture to a Bluetooth headset's mic (`setCommunicationDevice`).
  The recognizer runs in a Google system process and may ignore this route.
  If so, the phone's own mic is used. Not verified yet.
- **`AssistantService`:** a foreground service of type `microphone`, with a
  notification and a Stop action. It's started after **Connect** while the
  app is on screen. Android only lets a background app open the mic when such
  a service was started from the foreground.
  - If Android kills the app, open it once to start the service again.
    Android blocks restarting a microphone service from the background.

## Hey Delta

Say **"hey Delta"** to start a turn without touching anything. Turn it on in **Settings → Voice →
Hey Delta**. It's off by default.

```
mic (16 kHz, 80 ms frames) ─▶ mel spectrogram ─▶ speech embedding ─▶ hey_delta model ─▶ score ≥ threshold?
                                                                                          │
           screen on, Delta is the phone's assistant ◀─ beep ──────────────────────────────┘
             └▶ Delta's overlay opens over the current app and listens
           otherwise (screen off, in a pocket)
             └▶ hands-free turn, like START on the watch: listen, answer out loud, reply on the watch
```

- **`Platforms/Android/WakeWordListener`:** runs in `AssistantService`.
  - Reads the mic with `AudioRecord` (`VOICE_RECOGNITION` source) and scores every 80 ms.
  - Lets go of the mic whenever Delta needs it: `SpeechListener` holds it while recognising, and
    it stays off while a reply is read aloud, so Delta's own voice can't wake it.
  - After a pause it clears its audio history, so nothing from before the pause can trigger it.
  - **Skips quiet audio.** The models only run when the audio is clearly louder than the background
    noise level (`QuietGate`). The gate counts a frame as loud when it's 6 dB above that level,
    which follows quieter frames at once and climbs about 3 dB/s toward steady noise. It stays open
    1.5 s after the last loud frame.
  - While quiet it keeps the last 26 frames (2 s). When sound starts it replays them, so a phrase
    after silence scores exactly as it would with non-stop processing (`WakeWordTests` checks
    this).
  - Settings shows the share of audio the models ran on.
- **`Voice/WakeWordDetector`:** openWakeWord's streaming feature pipeline, ported to C# on ONNX
  Runtime. `WakeWordTests` checks it frame by frame against openWakeWord's Python code.
- **Models:** `Resources/Raw/wakeword/`. Training and retraining are in
  [tools/wakeword/README.md](../../tools/wakeword/README.md).
- **Sensitivity:** Less, Normal or More. The score must reach a threshold, on 2 frames in a row
  for Less and Normal:

  | Setting | Trigger | Unseen voices, clean / 10 dB noise | Sound-alikes that wake it | False wakes per hour |
  |---|---|---|---|---|
  | Less | ≥ 0.7, 2 frames | 77% / 68% | 4% | 0 in 1.9 h |
  | Normal | ≥ 0.5, 2 frames | 81% / 72% | 6% | 0 in 1.9 h |
  | More | ≥ 0.3, 1 frame | 94% / 81% | 13% | 1.6 |

  Measured by `tools/wakeword/evaluate.py` on synthetic voices and audio the model never trained on.
  See [tools/wakeword/README.md](../../tools/wakeword/README.md#results).
- **Waking:** a buzz (a notification vibration, so it isn't skipped when touch haptics are off) and a
  beep, then Delta's panel, listening. With the screen off it turns the screen on and the panel
  shows over the lock screen. Android only lets the phone's assistant open that panel, so Delta must
  be the Digital assistant app; otherwise it answers hands-free, and Settings says so.
- **The panel keeps the screen on** while it listens, thinks or answers, and for 10 s after. Without
  that, the lock screen's 10 s timeout turned the screen off mid-turn, which closes the panel.
- **Follow-up questions:** when you spoke and the answer ends with a question
  (`ReplyChunker.EndsWithQuestion`), the panel buzzes and listens again for your answer.
- **Teach it your voice** (Settings → Voice → Hey Delta) records 20 takes of "hey Delta" and 5 things
  that shouldn't wake it, for retraining (`train_hey_delta.py --personal`). **Keep recordings for
  tuning** saves what the listener hears. Both stay on the phone, in its app folder.
- **Hands-free replies are always read aloud.** You asked by voice, so it answers by voice,
  whatever **Read replies aloud** says. Errors ("I didn't catch that.") are spoken too.
- **Only while charging / Wi‑Fi only** (Settings → Voice → Hey Delta): the listener can be limited
  to when the phone is plugged in (charging or full on the charger), to when it's on Wi‑Fi rather
  than Wi‑Fi or mobile data, or both. When a condition isn't met it lets go of the mic (no mic dot,
  no battery spent on it) and Settings says "Paused until the phone is charging". It checks every
  5 s while listening and every 2 s while waiting, and at once when either setting changes.
- **The service notification** says "Listening for “hey Delta”" while the listener is on, or when
  it will start ("starts when the phone is on Wi‑Fi").

Limits:
- Android keeps the low-power hotword chip that "Hey Google" uses for built-in assistants. Delta
  listens with the main CPU, so it costs some battery, and Android shows its mic-in-use dot the
  whole time.
- While another app records (a call, a voice memo), Android gives Delta silence, so it can't wake.
- After a reboot or after Android kills the app, open Delta once. A microphone service can't
  restart itself from the background.
- No audio leaves the phone until Delta is woken. The wake word is recognised entirely on the
  phone.

## When recording ends

The phone opens the mic as soon as the request arrives. The watch's "speak
now" buzz comes about 1–2 s later.

1. **You finish speaking:** the recognizer's own end-of-speech detection
   stops it after a pause. We ask for about 1.5 s of silence, but Google's
   recognizer may use its own value.
   - **A pause mid-sentence isn't the end** (`Voice/Unfinished`): if what was
     heard stops on a word a request can't end on ("the", "and", "um", a
     trailing comma, or "to"/"for"/"with"… outside a question), the phone
     listens again and joins the two halves. If nothing more comes, what was
     said goes as it is. Everywhere Delta listens (the overlay, the chat mic,
     the watch); Stop still ends it at once.
2. **Nobody has spoken yet:** the recognizer gives up on its own after a few
   seconds. Until the watch has acknowledged the "listening" cue, plus a
   4 s grace period (`CueGrace`), the phone restarts it instead. You can wait
   for the buzz before you start talking.
3. **START on the watch:** stop now and use what was said.
4. **BACK on the watch:** cancel.
5. **30 s cap** for the whole session.

## Latency

Each phone → watch message takes about 1.4–1.9 s before the watch confirms
it. Measured 2026-11-23 with the FR955 and the Pixel 9 Pro.
- The phone no longer waits for that confirmation on the
  listening/heard/thinking status messages. Before this change, the wait
  added about 3 s before the question even reached Home Assistant.
- The speech recognizer is created once and reused, which saves the bind to
  the speech service on every request.
- With headphones connected, a short beep plays the moment the mic is open.
  The watch's buzz still arrives about 1–2 s later over Bluetooth.
- The phone log has `Mic ready … ms after the request` and `→ watch (… ms)`
  lines for measuring.

## Permissions

The app asks for these on the first Connect:
- **Microphone**
- **Notifications:** Android 13+ needs this permission to show the service's
  notification.

If you deny the microphone, Talk shows an error on the watch.

## Not verified yet / known gaps

- Recording with the earbuds' mic instead of the phone's (see above).
- Recording while the screen is locked, using only the foreground service.
- Talking to an agent in several turns. Every question is a new conversation
  for now, which keeps tool calls reliable on the small local model.

## Spike: direct BLE link (2026-11-23)

The Garmin Connect message relay costs about 1.5 s per message, so this
spike tries a direct Bluetooth LE link instead:
- **Phone:** `WatchLink/BleLink.cs`, a GATT server that advertises service
  `b338e1fe-…`.
- **Watch:** `BleSpike.mc`, a Connect IQ `BluetoothLowEnergy` central. It was
  under "BLE test" in the hold-UP menu.

The spike code was removed after the test. It's preserved in commit
`3a2e70c`.

The test scans, connects, enables notifications and sends 10 two-byte pings,
then shows the min, average and max round trip.

Known risks, from Garmin's API docs and its developer forums:
- Writes are at most 20 bytes, so longer messages must be chunked. There is
  no MTU API.
- Only one Bluetooth request can be outstanding at a time.
- The pairing is lost each time the watch app restarts.
- Several developers report that a Connect IQ app can't connect to the phone
  the watch is already linked to through Garmin Connect. The one reported
  success required turning off the watch's phone connection first.

**Result (2026-11-23, FR955 + Pixel 9 Pro): doesn't work while the watch is
linked to the phone through Garmin Connect.**
- The watch found the phone's advertisement.
- `pairDevice()` then reused the watch's existing BLE link to the phone:
  Android logged `onConnectionUpdated` for the watch's address on our GATT
  server.
- `onConnectedStateChanged` never fired on the watch, and the test timed out
  while connecting.

This matches the forum reports. The only known workaround is turning off the
watch's phone connection, which also stops Garmin Connect (and our
messaging), so it isn't usable. Garmin Connect messaging stays the transport.
To keep it fast, don't wait for acknowledgements and keep the number of
messages low.

## The desktop app

Press the microphone in the [desktop app](desktop.md) and speak. The page records until you stop (`js/mic.js` tells speech
from the room's own noise) and sends it to `POST /api/hear`. Delta turns it into words itself and the page asks them like
typed ones. The recording is deleted as soon as it has been read.

This doesn't use Home Assistant's speech to text or the one for recordings. A recording can hold the graphics card for half
an hour, and a question can't wait behind that, so `Ears.cs` keeps a small Whisper model of its own loaded (`ListenModel`,
`small.en`, about 400 MB of the card's memory; on the processor if the card can't). It loads in about 8 seconds, starting when
the microphone opens, and is let go after 15 minutes without a question. After that a question takes under a second.
