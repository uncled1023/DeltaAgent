<p align="center">
  <img src="src/Interfaces/Web/img/delta.png" alt="Delta" width="96" height="96" />
</p>

<h1 align="center">Delta</h1>

<p align="center">
  <strong>A self-hosted personal AI agent across your web browser, Android phone, Windows desktop, Garmin watch, and smart home.</strong>
</p>

---

**Delta** is a self-hosted personal assistant built on .NET 10. It runs on your own Windows server, thinks with **Claude** (plus local/on-device models when offline), and acts on your home through **Home Assistant**.

Instead of juggling separate chat threads and apps, you and Delta share **one continuous conversation** across every surface. Delta remembers what matters in a structured Notebook, triages email and texts into open loops, watches your calendar, packages, trips, and finances, speaks first when something needs attention, and isolates work/personal data in **end-to-end encrypted workspaces**.

<p align="center">
  <img src="docs/media/delta-orb.gif" alt="Delta's shape-shifting neural-network orb cycling through At rest, Ready, Listening, Thinking, Answering, Done, and Needs you" width="440" />
  <br />
  <sub><strong>Delta's living orb</strong> — a 3D neural network that reorganizes itself into different shapes across Web, Android, Windows Desktop, and Garmin Watch to show what Delta is doing.</sub>
</p>

## Interfaces in Action

### Web UI — Today & Chat

| Today (Daily Brief, Weather, Loops, Trips & Packages) | Chat (Smart Home Tools, Packages & Draft Cards) |
| :---: | :---: |
| <img src="docs/media/web-today.png" alt="Delta Web Today dashboard" /> | <img src="docs/media/web-chat.png" alt="Delta Web Chat with smart home tools, package card, and drafted email" /> |

### Windows Desktop & Mobile

| Windows Desktop (Hovering Orb + `Ctrl+Alt+Space` Panel) | Mobile View (Phone Today Layout) |
| :---: | :---: |
| <img src="docs/media/desktop-panel.png" alt="Delta Windows desktop hovering orb beside the chat panel" height="440" /> | <img src="docs/media/mobile-today.png" alt="Delta mobile Today view with bottom navigation" height="440" /> |

## How It Fits Together

```mermaid
flowchart LR
    subgraph Interfaces["Interfaces (Human-Facing)"]
        Web["Web UI"]
        Phone["Android Phone\n(Voice · Wake Word · Offline AI)"]
        Watch["Garmin Watch\n(FR955)"]
        Desktop["Windows Desktop\n(Floating Orb + Panel)"]
    end

    subgraph Core["Core (Hub & Workspaces)"]
        Agent["Delta.Agent\n(Hub · Orchestrator · Delta Host)"]
        WS["Workspaces\n(Delta-Managed or Standalone)\nE2E Sealed + Separate Keys"]
    end

    subgraph Connectors["Connectors (External Platforms)"]
        HA["Home Assistant\n(MCP Tools · Assist Voice)"]
        Bridge["Message Bridge (Go)\n(Google Messages · Messenger)"]
    end

    Watch --> Phone
    Phone --> Agent
    Web --> Agent
    Desktop --> Agent
    Agent <--> WS
    Agent <--> HA
    Bridge --> Agent
```

Only Delta (and your isolated workspaces) hold service credentials. Client devices pair using revocable one-time codes from Delta's web UI—never storing API keys or Home Assistant tokens on your phone or PC.

---

## Main Features

### Continuous Conversation, Memory & Daily Life
- **One continuous thread, automatically organized into topics** — older turns roll into searchable memories while keeping active context sharp.
- **Notebook & Facts** — remembers preferences, people, addresses, and standing instructions, and learns from your corrections over time.
- **Email & message triage into Open Loops** — reads IMAP mailboxes plus Google Messages & Messenger (via `MessageBridge`), tracks what you're waiting on, and closes loops automatically when replies arrive.
- **Proactive intelligence & Specialist desks** — a background *Watchtower* and specialized desks (`finance`, `people`, `travel`, `review`) surface daily briefs, schedule conflicts, travel updates, due dates, and follow-ups before you miss them.
- **Everyday views** — Today dashboard, Chat, Loops, Trips, Notes (including audio recording & transcription), Shopping list, Packages (carrier tracking), Money (Monarch sync), and Notebook.

### Workspaces & End-to-End Encryption (Sealing)
- **Strict data isolation** — separate *Personal*, *Work*, and organization workspaces each run in their own process, data folder, and model account (e.g., personal Anthropic key vs. company Claude via Microsoft Foundry).
- **End-to-end sealed cards** — sensitive workspace content ("For You") is encrypted directly from the workspace to your approved devices. Delta relays ciphertext it cannot read, while only strictly cleaned summaries reach the personal model.
- **Delta-managed or run anywhere** — run workspaces alongside Delta Core (managed automatically by **Delta Host** from the web UI or phone), or run a standalone workspace (`DeltaWorkspace.exe`) directly on any other machine (a laptop, desktop, or separate system) that has access to that workspace's data—keeping sealed data and credentials local with no admin rights required.

### Multi-Device Interfaces
- **Web UI** (`src/Interfaces/Web/`) — full dark-themed browser app served by Delta itself (Today, Chat, Loops, Trips, Settings, device pairing, and encryption management).
- **Android Phone App** (`src/Interfaces/Phone/`) — .NET MAUI app with Chat, Today, Loops, Trips, Android home-screen widget, Delta as the phone's voice assistant, **Room Mode** (hands-free shared device with guest awareness), custom **"Hey Delta"** on-device wake word (ONNX Runtime + server-side voice retraining), and **full offline fallback** (direct Claude when away from home, or Gemini Nano / Gemma on-device with automatic sync & merge later).
- **Windows Desktop App** (`src/Interfaces/Desktop/`) — lightweight floating orb over your windows with a global hotkey (`Ctrl+Alt+Space`), WebView2 chat panel, screenshot/file paste, and push-to-talk speech recognition.
- **Garmin Watch App** (`src/Interfaces/Watch/`) — Connect IQ app for Forerunner 955 / Solar with quick questions, glance view, notes/reminders, history, and signed phone ↔ watch messaging.

### Smart Home & Messaging Connectors
- **Home Assistant** (`src/Connectors/HomeAssistant/`) — bidirectional integration:
  - Delta controls exposed lights, plugs, thermostat, and media through Home Assistant's **MCP Assist server**.
  - Home Assistant's **Assist** voice satellites talk to Delta via the `delta` custom integration, with guest/presence detection so visitors only get house controls, weather, and general answers.
  - Phone-control scripts/automations (alarms, timers, DND, ringer, flashlight) and an optional local Ollama fallback prompt.
- **Message Bridge** (`src/Connectors/MessageBridge/`) — Go Windows Service (`delta-bridge`) forwarding Google Messages and Facebook Messenger into Delta.

### Self-Hosted Operations & Signed Self-Updates
- **Zero baked-in secrets** — every build is generic; per-install configuration lives in `<data>\setup.json` and the web Settings UI.
- **Cryptographically signed updates** — each Delta server generates its own P-256 update key (`scripts/publish-updates.ps1`) to distribute verified updates to Desktop, standalone Workspace, and Android clients.

---

## Quick Start

> For full step-by-step instructions (including Android, Garmin watch, Home Assistant, Message Bridge, and troubleshooting), see **[docs/operations/setup.md](docs/operations/setup.md)**.

### Prerequisites

| Component | Required Tools |
|---|---|
| **Core Server & Desktop** | Windows 10/11 or Windows Server, [.NET 10 SDK](https://dotnet.microsoft.com/download), an Anthropic API key (or local [Ollama](https://ollama.com/)) |
| **Android Phone** *(optional)* | `dotnet workload install maui-android`, JDK 17, Android SDK |
| **Garmin Watch** *(optional)* | Connect IQ SDK (with `fr955` device), JDK 17, Garmin developer key |
| **Message Bridge** *(optional)* | [Go](https://go.dev/) (`winget install GoLang.Go`) |
| **Home Assistant** *(optional)* | Home Assistant with the Model Context Protocol Server (Assist API) enabled |

### 1. Clone and verify the build

```powershell
git clone https://github.com/uncled1023/DeltaAgent.git
cd DeltaAgent
dotnet test Delta.slnx
```

### 2. Install and start the Delta service

Run PowerShell **as Administrator** on your Windows server:

```powershell
./scripts/install-service.ps1
```

This publishes `Delta.Agent` and installs two Windows Services:
- **`Delta`** — the core agent & web server (listens on port `5180`, runs under isolated `NT SERVICE\Delta`).
- **`DeltaHost`** — manages server-hosted workspaces on signed requests from your approved devices.

> **Tip:** You can specify custom locations with `-InstallDir` and `-DataDir` (putting data on a drive excluded from Windows Defender real-time scanning avoids SQLite WAL scan stalls). To run locally in development without installing a service: `dotnet run --project src/Core/Delta.Agent` (listens on `http://127.0.0.1:5181`).

### 3. Complete first-time setup in the browser

1. Open the URL printed by the installer (e.g. `http://<your-server>:5180`).
2. Create your admin account on first visit.
3. Follow the built-in **Setup Guide** (**Settings → Setup guide**):
   - Pair your phone or desktop device with a 6-digit pairing code.
   - Initialize end-to-end encryption and save your recovery key.
   - Add your Claude / model API key.
   - Create your **Personal** workspace on the server and configure its connectors.
4. *(Optional)* Copy [`src/Core/setup.example.json`](src/Core/setup.example.json) to `<data>\setup.json` to configure Home Assistant, Ollama, calendars, or IMAP mail accounts, then `Restart-Service Delta`.

### 4. Build & pair your clients and connectors

| What you want to add | Command / Guide |
|---|---|
| **Windows Desktop orb** (`Delta.exe`) | `./src/Interfaces/Desktop/build.ps1` → [Desktop setup](docs/operations/setup.md#5-desktop-app) |
| **Standalone Workspace** (`DeltaWorkspace.exe`) | `./src/Interfaces/Desktop/build.ps1 -Workspace` → [Workspaces setup](docs/operations/setup.md#3-workspaces) |
| **Android Phone app** (`Delta.apk`) | `./src/Interfaces/Phone/build.ps1 -Sideload -Configuration Release` → [Phone setup](docs/operations/setup.md#6-android-phone-app) |
| **Garmin FR955 Watch app** (`Delta.prg`) | `./src/Interfaces/Watch/build.ps1` → [Watch setup](docs/operations/setup.md#7-garmin-watch-app) |
| **Home Assistant** | Copy `src/Connectors/HomeAssistant/custom_components/delta/` to HA → [HA setup](docs/connectors/home-assistant.md) |
| **Google Messages & Messenger** | `./scripts/install-bridge.ps1` (as Administrator) → [Bridge setup](docs/operations/setup.md#message-bridge) |

---

## Repository Structure

```text
Delta.slnx                  Root .NET solution (Core, Desktop, Shared, all plain-.NET tests)
src/
  Core/
    Delta.Shared/           Shared net10.0 primitives (E2E sealing format/tripwire, update manifests)
    Delta.Agent/            Core ASP.NET Core service (hub, DeltaHost, workspace engine, Scripts/)
    Delta.Workspace/        Standalone workspace runner for other machines (DeltaWorkspace.exe)
    setup.example.json      Template for per-install server settings
  Interfaces/
    Web/                    Browser UI (HTML/CSS/JS, copied into Delta.Agent wwwroot on build)
    Desktop/                Windows floating orb + WebView2 chat panel (Delta.Desktop)
    Phone/                  .NET MAUI Android app + Bindings/ (Connect IQ, Gemini Nano / Gemma)
    Watch/                  Garmin Connect IQ Monkey C watch app (fr955)
  Connectors/
    HomeAssistant/          HA Assist custom integration, home/phone scripts, fallback prompt
    MessageBridge/          Go Windows Service forwarding Google Messages & Messenger
tests/                      xUnit test suites (Delta.Agent, Desktop, Workspace, Phone)
scripts/                    Server install, move, workspace, bridge, and signed update scripts
tools/
  wakeword/                 openWakeWord "Hey Delta" training & server retraining scripts
  icons/                    Cross-interface icon generator (Phone, Watch, Desktop)
docs/                       Architecture, interfaces, connectors, operations, design, research
```

---

## Documentation

Browse the full documentation map in **[docs/README.md](docs/README.md)**, or jump straight to:

| Topic | Document |
|---|---|
| **Install & build everything** | [docs/operations/setup.md](docs/operations/setup.md) |
| **Core agent, memory & HTTP API** | [docs/architecture/delta.md](docs/architecture/delta.md) |
| **Workspaces & E2E encryption** | [docs/architecture/workspaces.md](docs/architecture/workspaces.md) · [docs/architecture/sealing.md](docs/architecture/sealing.md) |
| **Pairing, auth & self-updates** | [docs/operations/pairing.md](docs/operations/pairing.md) · [docs/operations/updates.md](docs/operations/updates.md) |
| **Home Assistant integration** | [docs/connectors/home-assistant.md](docs/connectors/home-assistant.md) |
| **Voice, wake word & desktop** | [docs/interfaces/voice.md](docs/interfaces/voice.md) · [docs/interfaces/desktop.md](docs/interfaces/desktop.md) |
| **Watch ↔ phone protocol** | [docs/interfaces/protocol.md](docs/interfaces/protocol.md) |
| **Design system & tokens** | [docs/design/README.md](docs/design/README.md) |

---

## Contributing

Contributions are welcome — see [CONTRIBUTING.md](CONTRIBUTING.md) to get started. First-time contributors are asked to sign our short [Contributor License Agreement (CLA)](CLA.md) via a one-line PR comment (you keep copyright to your code).

## License

Copyright (c) 2026 Uncled1023.

Delta is licensed under the **GNU Affero General Public License v3.0 (AGPL-3.0)** — see [LICENSE](LICENSE) for the full text. You are free to self-host, modify, and share Delta under the terms of AGPL-3.0; if you run a modified version as a network service, you must make your modified source code available under the same license.
