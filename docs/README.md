# Delta Documentation

## Architecture & Core
- [Delta Agent & API](architecture/delta.md) — Core service, continuous conversation, memory, triage, briefs, sync, and HTTP API
- [Data & Storage](architecture/data.md) — SQLite databases, EF Core migrations, facts, and naming rules
- [Orchestrator](architecture/orchestrator.md) — Multi-workspace orchestrator architecture ([build plan](architecture/orchestrator-build.md))
- [Workspaces](architecture/workspaces.md) — Siloed, end-to-end encrypted workspace agents (server & laptop)
- [Sealing (E2E Encryption)](architecture/sealing.md) — Cryptographic envelope format, device keys, and tripwire
- [Learning](architecture/learning.md) — Corrections, watchtower, patterns, reflection, and self-tuning
- [Presence](architecture/presence.md) — Multi-device presence, room mode, guests, and desktop presence

## Interfaces
- [Desktop](interfaces/desktop.md) — Windows hovering orb and chat panel (`src/Interfaces/Desktop/`)
- [Voice & Wake Word](interfaces/voice.md) — Speech-to-text, text-to-speech, and "Hey Delta" wake word
- [Notes & Reminders](interfaces/notes-reminders.md) — Watch & phone quick capture, reminders, history, and glance
- [Phone Control](interfaces/phone-control.md) — Alarms, timers, DND, ringer, and flashlight control
- [Watch ↔ Phone Protocol](interfaces/protocol.md) — Connect IQ message framing, chunking, and signing

## Connectors
- [Home Assistant](connectors/home-assistant.md) — HA MCP home tools, Assist conversation integration, and fallback agent
- [Carrier Tracking](connectors/carrier-tracking.md) — Package tracking integrations

## Operations
- [Setup & Building](operations/setup.md) — Building and installing the server, desktop, phone, and watch apps
- [Pairing & Authentication](operations/pairing.md) — Website admin account, device tokens, and watch pairing
- [Self-Updates](operations/updates.md) — Signed builds and update delivery (`scripts/publish-updates.ps1`)
- [Backlog](operations/backlog.md) — Open ideas and future work

## Design & Research
- [Design System](design/README.md) — Visual language, tokens, component previews, and HTML prototypes
- [Architecture Research Report](research/personal-assistant-agent-architecture.md) — Background research report (sources in [research/notes/](research/notes/))
