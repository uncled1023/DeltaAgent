# Delta

**Delta** is a self-hosted personal agent. It's a .NET service on the home
server that thinks with **Claude** and acts through **Home Assistant**. You
and Delta share one continuous conversation. It keeps a Notebook of what it
knows about you, triages your email and texts into open loops, plans trips,
and speaks first with briefs and reminders. See [docs/delta.md](docs/delta.md).

You reach Delta through these clients:
- **Android phone app** (`phone/`): the main client, with chat, Today,
  Loops, Trips, voice, and Delta as the phone's assistant.
  - Simple commands (lights, weather, time) go straight to Home Assistant's
    built-in intents, which answer instantly.
  - If Delta can't be reached, the phone answers on its own: Claude directly
    when there's internet, otherwise Gemini Nano or a downloaded Gemma model.
    Changes sync and merge with the server later. See
    [docs/delta.md](docs/delta.md#working-without-delta-offline).
- **Garmin watch app** (`watch/`, Forerunner 955 / Solar): a trigger and a
  display. The FR955 has no microphone or speaker, so all the audio happens
  on the phone.
- **Home Assistant** (`homeassistant/`): Delta's hands (devices, calendar,
  lists, phone control). A local Ollama agent, "Delta fallback", also
  answers when Delta itself is down.

```
delta/          the Delta agent service (ASP.NET Core, Windows Service, Claude + HA tools)
phone/          .NET MAUI Android app + bindings (Garmin Connect IQ Mobile SDK, on-device AI)
watch/          Connect IQ watch app (Monkey C, fr955)
homeassistant/  HA scripts/automations (phone control) and the fallback agent's prompt
wakeword/       training and retraining the "hey Delta" wake word model (openWakeWord)
docs/           Delta, setup, protocol, Home Assistant, voice, design
reports/        research: personal agent architecture (sources in research_notes/)
```

- The agent, its API, and running the service: [docs/delta.md](docs/delta.md)
- Building and installing the phone and watch apps: [docs/setup.md](docs/setup.md)
- How devices get updates from Delta (signed with each install's own key): [docs/updates.md](docs/updates.md)
- Home Assistant, Ollama, and the fallback agent: [docs/home-assistant.md](docs/home-assistant.md)
- The watch ↔ phone message format: [docs/protocol.md](docs/protocol.md)
- Pairing the phone with Delta and the watch with the phone: [docs/pairing.md](docs/pairing.md)

## Status

| Area | What | State |
|------|------|-------|
| Delta 1 | Agent service (Claude + HA tools), one continuous conversation with topics packaged into memories, chat screen as the app home ([docs/delta.md](docs/delta.md)) | Service running; thread and topics tested; chat screen installed, not yet tried by hand |
| Offline | The phone answers and makes changes without Delta: sync and merge, Claude direct, Gemini Nano, Gemma, a rule layer ([docs/delta.md](docs/delta.md#working-without-delta-offline)) | Server deployed, merge and phone logic unit-tested; the on-device models not yet tried on the phone |
| Watch 1 | Spike: watch `ping` → phone `pong` | ✅ Verified 2026-11-23 on a real FR955 + Android phone (wireless, sideloaded) |
| Watch 2 | Text loop: watch quick question → phone → Home Assistant (Ollama) → scrollable reply | ✅ Verified 2026-11-23 on the real FR955 + Pixel 9 Pro (local Ministral 3 3B via HA) |
| Voice | Talk → record → STT → answer → TTS + watch ([docs/voice.md](docs/voice.md)) | ✅ Works on the devices, in the foreground and with the phone locked |
| Watch 4 | Notes, reminders, history, glance ([docs/notes-reminders.md](docs/notes-reminders.md)) | Built; phone checked over adb and the glance in the simulator; not yet tested on the devices |
| Pairing | Delta is the hub and holds every service credential. The phone pairs with Delta using a one-time code from Delta's website (revocable device token); the watch pairs with the phone (code comparison, signed messages both ways) ([docs/pairing.md](docs/pairing.md)) | Server, phone and watch build; pairing and signing unit-tested (the watch's MAC checked in the simulator); not yet tried on the devices |
| Web | Delta's own website in the app's theme. It has an admin account, created on the first visit; chat (orb + conversation); and Settings (account, pairing and devices, signed-in browsers, model, briefings, bridges, mail, usage) ([docs/pairing.md](docs/pairing.md#the-website-and-its-account)) | Deployed at delta.example.com. Tried against a scratch server: setup, sign-in and sign-out, pairing a phone with a website code, phone tokens refused admin calls, streaming chat |
| Polish | Error states, battery, sideload | – |

## Layout

- **Delta** (`delta/`):
  - `Delta.Agent`: the service. It covers the conversation, topics and
    memory, the tools, email/text triage, proactive briefs, sync and the
    HTTP API.
  - `Delta.Tests`: xUnit tests for the service.
  - `Bridge`: `delta-bridge` (Go), which feeds Google Messages and
    Messenger into Delta.
  - `install-service.ps1` / `install-bridge.ps1`: build and install them as
    the `Delta`, `DeltaHost` and `DeltaBridge` Windows Services.
    `install-workspace.ps1` installs a workspace as a service on a server.
    On Delta's own server, Delta Host does that from the website or the phone.
- **Desktop** (`desktop/`, [docs/desktop.md](docs/desktop.md)): `Delta.Desktop`,
  Delta on a computer's screen, and `Delta.Workspace`, `DeltaWorkspace.exe`,
  a workspace on a laptop (no administrator needed). `build.ps1` makes both.
- **Phone app** (`phone/Delta.Phone`):
  - `Assistant/`: `DeltaClient`, the Delta API and the phone's only
    connection. Delta alone holds the Home Assistant and other service
    credentials. `AssistantSettings` keeps addresses in Preferences and the
    device token from pairing in SecureStorage ([docs/pairing.md](docs/pairing.md)).
    `ReminderParser` turns "call mom at 5 pm" into a task and a time.
  - `Assistant/Offline`, `Assistant/Local`, `Platforms/Android/Offline`:
    working without Delta. These hold the journal, saved responses and sync;
    the local tools, rule layer, Claude direct and on-device agent; and
    Gemini Nano, Gemma and the phone's own alarms.
  - `Voice/`: `SpeechListener` (speech-to-text), `ReplySpeaker`
    (text-to-speech), `AudioRouting` (headphones and the headset mic).
    `Platforms/Android/AssistantService.cs` is the microphone foreground
    service.
  - "Hey Delta": `Voice/WakeWordDetector` (the model, on ONNX Runtime) and
    `Platforms/Android/WakeWordListener` (the mic and the quiet gate);
    `WakeWordModels` and `VoiceTrainingPage` retrain it on your voice. See
    [docs/voice.md](docs/voice.md#hey-delta) and [wakeword/](wakeword/README.md).
  - `Platforms/Android/Assist/`: Delta as the phone's assistant (the voice
    interaction service and its overlay sheet).
  - `WatchLink/`: `ConnectIQBridge` wraps the SDK. `WatchMessageRouter`
    handles ping, ask and more. `ReplyChunker` splits replies into
    watch-sized parts. `JavaConvert` converts Java ⇄ .NET values.
- **Bindings:**
  - `phone/Garmin.ConnectIQ.Binding` binds the Garmin AAR, pulled from
    Maven Central at build time (C# namespace `Garmin.CIQ`).
  - `phone/OnDeviceAI.Binding` binds ML Kit GenAI (Gemini Nano) and
    LiteRT-LM (Gemma).
- **Phone tests** (`phone/Delta.Phone.Tests`): xUnit tests for the
  platform-independent phone code (`dotnet test`).
- **Watch** (`watch/source/`):
  - `DeltaApp.mc`: thin app class, also loaded by the glance.
  - `Assistant.mc`: app state, Communications and the protocol.
  - `History.mc`: the last 10 exchanges, in app storage.
  - `GlanceView.mc`: the glance.
  - `MainView.mc`: word-wrapped, scrollable reply view.
  - `MainDelegate.mc`: buttons.
  - `Menus.mc`: quick questions and the actions menu.
- **Home Assistant** (`homeassistant/`): the phone-control scripts (alarms,
  timers, reminders, DND, ringer, flashlight), the reminder automation and
  the fallback agent's prompt. See [docs/phone-control.md](docs/phone-control.md).

## License

MIT. See [LICENSE](LICENSE).
