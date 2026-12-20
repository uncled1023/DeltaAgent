# Delta

**Delta** is a self-hosted personal agent. It's a .NET service on the home
server that thinks with **Claude** and acts through **Home Assistant**. You
and Delta share one continuous conversation. It keeps a Notebook of what it
knows about you, triages your email and texts into open loops, plans trips,
and speaks first with briefs and reminders. See [docs/architecture/delta.md](docs/architecture/delta.md).

You reach Delta through its interfaces and connectors:
- **Web interface** (`src/Interfaces/Web/`): Delta's own browser UI (served by
  the core service) with Today, Chat, Loops, Trips, Settings, and device pairing.
- **Android phone app** (`src/Interfaces/Phone/`): the main mobile client, with
  chat, Today, Loops, Trips, voice, wake word ("Hey Delta"), and Delta as the
  phone's assistant.
  - Simple commands (lights, weather, time) go straight to Home Assistant's
    built-in intents, which answer instantly.
  - If Delta can't be reached, the phone answers on its own: Claude directly
    when there's internet, otherwise Gemini Nano or a downloaded Gemma model.
    Changes sync and merge with the server later. See
    [docs/architecture/delta.md](docs/architecture/delta.md#working-without-delta-offline).
- **Desktop app** (`src/Interfaces/Desktop/`): Windows hovering orb and chat
  panel ([docs/interfaces/desktop.md](docs/interfaces/desktop.md)).
- **Garmin watch app** (`src/Interfaces/Watch/`, Forerunner 955 / Solar): a
  trigger and a display. The FR955 has no microphone or speaker, so all the
  audio happens on the phone.
- **Home Assistant connector** (`src/Connectors/HomeAssistant/`): Delta's hands
  (devices, calendar, lists, phone control) plus the `delta` HA Assist
  conversation integration and fallback Ollama prompt.
- **Message bridge connector** (`src/Connectors/MessageBridge/`): `delta-bridge`
  (Go), which feeds Google Messages and Messenger into Delta.

```text
Delta.slnx                  root .NET solution (Core, Desktop, Shared, all plain-.NET tests)
src/
  Core/
    Delta.Shared/           shared .NET primitives (sealing format/tripwire, signed update manifests)
    Delta.Agent/            core service: hub, Delta Host, workspace engine (ASP.NET Core, Windows Service)
    Delta.Workspace/        standalone laptop workspace runner (DeltaWorkspace.exe)
  Interfaces/
    Web/                    web UI assets (HTML/CSS/JS, copied into Delta.Agent wwwroot on build)
    Desktop/                Windows floating orb + WebView2 chat panel (Delta.Desktop)
    Phone/                  .NET MAUI Android app + native bindings (Connect IQ, Gemini Nano / Gemma)
    Watch/                  Garmin Connect IQ watch app (Monkey C, fr955)
  Connectors/
    HomeAssistant/          HA custom integration (custom_components/delta), scripts, automations, fallback prompt
    MessageBridge/          delta-bridge (Go) for Google Messages & Messenger
tests/                      plain-.NET xUnit test suites (Delta.Agent, Desktop, Workspace, Phone)
scripts/                    server install, ops, move, and signed update publishing scripts
tools/
  wakeword/                 training and retraining the "hey Delta" wake word model (openWakeWord)
  icons/                    cross-interface icon generator (Phone, Watch, Desktop from Web shapes.js)
docs/                       architecture, interfaces, connectors, operations, design system, and research
```

- Documentation index: [docs/README.md](docs/README.md)
- The agent, its API, and running the service: [docs/architecture/delta.md](docs/architecture/delta.md)
- Building and installing the server, desktop, phone, and watch apps: [docs/operations/setup.md](docs/operations/setup.md)
- How devices get updates from Delta (signed with each install's own key): [docs/operations/updates.md](docs/operations/updates.md)
- Home Assistant, Ollama, and the fallback agent: [docs/connectors/home-assistant.md](docs/connectors/home-assistant.md)
- The watch ↔ phone message format: [docs/interfaces/protocol.md](docs/interfaces/protocol.md)
- Pairing the phone with Delta and the watch with the phone: [docs/operations/pairing.md](docs/operations/pairing.md)

## Status

| Area | What | State |
|------|------|-------|
| Delta 1 | Agent service (Claude + HA tools), one continuous conversation with topics packaged into memories, chat screen as the app home ([docs/architecture/delta.md](docs/architecture/delta.md)) | Service running; thread and topics tested; chat screen installed, not yet tried by hand |
| Offline | The phone answers and makes changes without Delta: sync and merge, Claude direct, Gemini Nano, Gemma, a rule layer ([docs/architecture/delta.md](docs/architecture/delta.md#working-without-delta-offline)) | Server deployed, merge and phone logic unit-tested; the on-device models not yet tried on the phone |
| Watch 1 | Spike: watch `ping` → phone `pong` | ✅ Verified 2026-11-23 on a real FR955 + Android phone (wireless, sideloaded) |
| Watch 2 | Text loop: watch quick question → phone → Home Assistant (Ollama) → scrollable reply | ✅ Verified 2026-11-23 on the real FR955 + Pixel 9 Pro (local Ministral 3 3B via HA) |
| Voice | Talk → record → STT → answer → TTS + watch ([docs/interfaces/voice.md](docs/interfaces/voice.md)) | ✅ Works on the devices, in the foreground and with the phone locked |
| Watch 4 | Notes, reminders, history, glance ([docs/interfaces/notes-reminders.md](docs/interfaces/notes-reminders.md)) | Built; phone checked over adb and the glance in the simulator; not yet tested on the devices |
| Pairing | Delta is the hub and holds every service credential. The phone pairs with Delta using a one-time code from Delta's website (revocable device token); the watch pairs with the phone (code comparison, signed messages both ways) ([docs/operations/pairing.md](docs/operations/pairing.md)) | Server, phone and watch build; pairing and signing unit-tested (the watch's MAC checked in the simulator); not yet tried on the devices |
| Web | Delta's own website in the app's theme. It has an admin account, created on the first visit; chat (orb + conversation); and Settings (account, pairing and devices, signed-in browsers, model, briefings, bridges, mail, usage) ([docs/operations/pairing.md](docs/operations/pairing.md#the-website-and-its-account)) | Deployed at delta.example.com. Tried against a scratch server: setup, sign-in and sign-out, pairing a phone with a website code, phone tokens refused admin calls, streaming chat |
| Polish | Error states, battery, sideload | – |

## Layout

- **Core** (`src/Core/`):
  - `Delta.Shared`: shared `net10.0` library (`Delta.Sealing`, `Delta.Updates`) referenced by the server, desktop, and phone apps.
  - `Delta.Agent`: the service (hub, `DeltaHost`, and workspace spoke engine). Covers the conversation, topics and memory, tools, email/text triage, proactive briefs, sync, and HTTP API. Includes audio/STT helper scripts in `Scripts/`.
  - `Delta.Workspace`: `DeltaWorkspace.exe`, a standalone workspace runner for a laptop (no administrator needed).
- **Interfaces** (`src/Interfaces/`):
  - `Web/`: Delta's browser UI (`index.html`, `panel.html`, `css/`, `js/`, `img/`), packaged into `Delta.Agent`'s `wwwroot/` on build.
  - `Desktop/` ([docs/interfaces/desktop.md](docs/interfaces/desktop.md)): `Delta.Desktop`, Delta hovering over your windows with a WebView2 chat panel. `build.ps1` builds `Delta.exe` (and `-Workspace` builds `DeltaWorkspace.exe`).
  - `Phone/`:
    - `Delta.Phone`: .NET MAUI Android app (`Assistant/`, `Voice/`, `WatchLink/`, `Sealing/`, `Platforms/Android/`).
    - `Bindings/Garmin.ConnectIQ.Binding`: binds the Garmin Connect IQ AAR from Maven Central (`Garmin.CIQ`).
    - `Bindings/OnDeviceAI.Binding`: binds ML Kit GenAI (Gemini Nano) and LiteRT-LM (Gemma).
    - `Delta.Phone.slnx`: dedicated solution for Android/MAUI builds.
  - `Watch/`: Connect IQ Monkey C watch app (`source/`, `resources/`, `manifest.xml`, `monkey.jungle`, `build.ps1`).
- **Connectors** (`src/Connectors/`):
  - `HomeAssistant/`: `custom_components/delta/` (HA Assist conversation agent), phone-control and home scripts/automations, and fallback agent prompt. See [docs/connectors/home-assistant.md](docs/connectors/home-assistant.md) and [docs/interfaces/phone-control.md](docs/interfaces/phone-control.md).
  - `MessageBridge/`: `delta-bridge` (Go), forwarding Google Messages and Messenger into Delta.
- **Tests** (`tests/`):
  - `Delta.Agent.Tests`, `Delta.Desktop.Tests`, `Delta.Workspace.Tests`, and `Delta.Phone.Tests` — all run with `dotnet test Delta.slnx` (no Android SDK required).
- **Scripts** (`scripts/`):
  - `install-service.ps1`, `install-bridge.ps1`, `install-workspace.ps1`, `move-delta.ps1`, `delta-paths.ps1`, and `publish-updates.ps1`.
- **Tools** (`tools/`):
  - `wakeword/`: openWakeWord training and retraining scripts ([tools/wakeword/README.md](tools/wakeword/README.md)).
  - `icons/make_icons.py`: renders Phone, Watch, and Desktop icons from `src/Interfaces/Web/js/shapes.js`.

## License

MIT. See [LICENSE](LICENSE).
