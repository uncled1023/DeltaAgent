# Delta Documentation

New to Delta? Start with the [README](../README.md) for an overview and quick start, then follow the [Installation & Setup Guide](operations/setup.md).

## Operations & Getting Started
- [Installing Delta's programs](operations/install.md) — Delta Setup: installing, updating and removing the server, desktop app and standalone workspace, and moving the last two
- [Installation & Setup Guide](operations/setup.md) — End-to-end setup for the server, workspaces, desktop, phone, watch, Home Assistant, and message bridge
- [Pairing & Authentication](operations/pairing.md) — Website admin account, revocable device tokens, watch signing, and workspace pairing
- [Self-Updates](operations/updates.md) — Cryptographically signed builds and automatic device updates (`scripts/publish-updates.ps1`)
- [Backlog](operations/backlog.md) — Open ideas and future work

## Architecture & Core
- [What things are called](architecture/names.md) — The names people see, and the ones the code and these docs use
- [Delta Agent & API](architecture/delta.md) — Core service, continuous conversation, memory, triage, briefs, sync, offline mode, and HTTP API
- [Data & Storage](architecture/data.md) — SQLite databases, EF Core migrations, typed facts, and naming conventions
- [Orchestrator](architecture/orchestrator.md) — Multi-workspace orchestrator architecture ([build plan](architecture/orchestrator-build.md))
- [Workspaces](architecture/workspaces.md) — Siloed, end-to-end encrypted workspace agents (Delta-managed or run on another system)
- [Sealing (E2E Encryption)](architecture/sealing.md) — Cryptographic envelope format, device key directory, and leak tripwire
- [Passkeys](architecture/passkeys.md) — Signing in to the website with a fingerprint, face or PIN
- [Learning](architecture/learning.md) — Corrections, watchtower, patterns, reflection, and self-tuning
- [Learning UI build plan](architecture/learning-ui-build.md) — Pages for goals, life profile, actions, playbooks, wellness and what Delta learns
- [Presence](architecture/presence.md) — Multi-device presence, room mode, guest access, and desktop presence
- [Household](architecture/household.md) — Built; not yet tried on a real install with two people: several people on one install, each with a private Delta, sharing the home

## Interfaces
- [Desktop App](interfaces/desktop.md) — Windows hovering orb and WebView2 chat panel (`src/Interfaces/Desktop/`)
- [Voice & Wake Word](interfaces/voice.md) — Speech-to-text, text-to-speech, desktop mic, and "Hey Delta" wake word
- [Notes & Reminders](interfaces/notes-reminders.md) — Watch & phone quick capture, reminders, history, and glance
- [Phone Control](interfaces/phone-control.md) — Alarms, timers, DND, ringer, and flashlight control
- [Watch ↔ Phone Protocol](interfaces/protocol.md) — Connect IQ message framing, chunking, and HMAC signing

## Connectors
- [Home Assistant](connectors/home-assistant.md) — HA MCP home tools, Assist conversation integration, guest presence, and fallback agent
- [Carrier Tracking](connectors/carrier-tracking.md) — Package tracking integrations

## Design & Research
- [Design System](design/README.md) — Visual language, tokens, component previews, and HTML prototypes
- [Architecture Research Report](research/personal-assistant-agent-architecture.md) — Background research report (source notes in [research/notes/](research/notes/))
