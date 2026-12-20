# Home Assistant: Delta's hands, and Delta as HA's agent

Only Delta holds a Home Assistant token; the phone has none ([pairing.md](../operations/pairing.md)). The two work both ways:
- **Delta drives the house** through HA's own tools for language models: HA's Model Context Protocol server, set to
  the Assist API. Delta sees and controls exactly what's exposed to Assist (`HomeTools.cs`).
- **HA's Assist talks to Delta.** The `delta` custom integration is HA's conversation agent: anything said to Assist
  (voice devices, the HA app's Assist button, the conversation API) goes to Delta, and its reply is spoken.
- **Instant commands.** For questions from the watch, Delta first tries HA's built-in intent agent, which answers
  simple commands in about 0.1 s (`HomeCommandsFirst` in appsettings, `["watch"]`).

```
watch ──Connect IQ──▶ phone ──HTTPS──▶ Delta ──MCP (Assist API)──▶ Home Assistant ──▶ lights, plugs, thermostat, media
                                         ▲  └──▶ built-in intents (watch: instant)
HA Assist (voice, app) ──delta integration──┘
```

## Delta's home tools (HA's MCP server)

- **The integration:** HA → Settings → Devices & services → **Model Context Protocol Server**, with "all LLM APIs"
  off and only **Device control** (`assist`) on. The other API ("Home Assistant") adds `call_action`, config, logs and
  templates: far wider than Delta's narrow tools, so it stays off.
- **Endpoint:** `POST <HA>/api/mcp` (stateless JSON-RPC), with Delta's own non-admin HA token
  (`<data>\ha-token.txt`).
- **The tools:** Delta loads HA's list at startup and every 10 minutes, and names each `home_` + its intent in snake
  case: `homeGetLiveContext`, `homeTurnOn`, `homeTurnOff`, `homeLightSet`, `homeMediaPause`,
  `homeSetVolume`, `homeThermostatSet`, `homeThermostatPreset` and `homeThermostatStatus` (scripts exposed to
  Assist)...
- **Left out:** HA's calendar, to-do, time and satellite-timer tools, and the `phone_*` scripts: Delta has its own.
  Also HA's `HassClimateSetTemperature`: it sends one temperature, which the Nest ignores in heat-cool (and HA still
  says it worked). `script.thermostat_set` sets the range instead.
- **What it can reach is HA's Assist exposure list** (Settings → Voice assistants → Expose). Names, areas and
  aliases come from HA, so an alias there ("Dining room" on the Dining area) is how to teach Delta a name.
- **Checking:** `Delta.Agent.exe tool homeGetLiveContext "{\"area\":\"Dining\"}"` prints what Delta sees;
  `route-check` includes three home requests.

## HA's agent: the `delta` integration

Source: `src/Connectors/HomeAssistant/custom_components/delta/`, installed in HA's `/src/Connectors/HomeAssistant/custom_components/delta/`.

1. On Delta's website: Settings → **Pair a new device** (a six-digit code, good for 10 minutes).
2. In HA: Settings → Devices & services → Add integration → **Delta**. Address `http://192.168.1.50:5180` (the
   firewall rule "Delta assistant (LAN, TCP 5180)" lets the LAN in), and the code.
3. HA pairs as a device of kind `homeassistant` ("Home Assistant" under Your devices on the website, removable
   there). It keeps only that Delta token. If the token is removed, HA asks to pair again (reauth).
4. Settings → Voice assistants → the **Home Assistant** pipeline → Conversation agent **Delta** (`conversation.delta`),
   with "Prefer handling commands locally" off: Delta answers everything. Paired and set 2026-11-28. (The REST
   `api/conversation/process` uses HA's built-in agent unless the call names `agent_id: conversation.delta`; voice
   devices and the Assist dialog use the pipeline.)

Each request goes to `POST /api/ask` with `source: "assist"` and the **area** of the voice device it came from (its
satellite entity's or device's area). Delta's prompt then says "here", "this room" or an unqualified "the lights" mean
that area. A reply ending in a question keeps the voice device listening.

**Who's asking** (2026-12-16, [presence.md](../architecture/presence.md)): anyone can talk to a voice device, so whoever does is a guest. They
get the house (lights, plugs, fans, media, thermostat), the weather and general questions, and nothing of yours. Ask for
something of yours and your phone asks "Is that you?"; tap **It's me** and ask again. It stays yours until it's been quiet for
5 minutes. That goes for Assist in HA's app too, since Delta can't tell whose phone it's on: use Delta's own app there.
- **Without a tap:** a voice device you made **always mine** on Delta's website (Settings → Devices), or any voice device with a
  room (area) in HA while you're the only person HA has at home and "Guests are over" is off.
- The integration (1.1.0) sends which device was asked (`body`: the satellite, the device, or the HA user for the app) and its
  name. An older version sends only the area, which then tells them apart.
- **Timers** ("set a timer for 10 minutes") are handled by HA on the voice device and never reach Delta.
- Its token can only ask (`POST /api/ask`, `GET /api/me`).

## Setting up the house for Delta

- **Expose only what Delta should control.** Room light groups, lamps, a few outdoor
  plugs and the thermostat. Leave out plugs for servers, workstations, fridges,
  freezers, the furnace, water heater and laundry ("turn everything off" must never
  reach them), Zigbee permit-join switches, inaccurate sensors and duplicate media
  players.
- **Thermostat:** a Nest Learning (3rd gen), heat and AC, through the Google Nest
  integration, e.g. `climate.hallway_nest` with aliases Thermostat, Nest, Heat,
  AC. It runs in heat-cool, a range: it heats below the low and cools above the high,
  at least 3 °F apart.
- **Setting it:** `script.thermostat_set` (low and/or high °F; the other stays, the gap
  kept; heat-only or cool-only mode takes a single setpoint) — "cool at 72", "make it
  warmer". `script.thermostat_status` reads the mode, range, inside temperature and
  humidity, and what it's doing (HA's live context leaves the range out).
- **Presets:** `script.thermostat_preset` (`src/Connectors/HomeAssistant/scripts_home.yaml`) puts every
  thermostat in heat-cool with a preset's range from helpers
  `input_number.thermostat_<preset>_low/high` (e.g. home, bedtime, away). Your
  automations and Delta both use it.
- **Nest race:** sending "heat-cool" and then the range 0.6 s apart, even when the Nest
  was already in heat-cool, made Google report the new range while the Nest kept its
  old one (a mode switch makes it reload its saved range). Both scripts change the mode
  only when needed and wait for it to settle, then start `script.thermostat_verify` in
  the background: after 3 minutes, if it's over 1° below the low (or above the high)
  and not heating (cooling), or the reported range differs, it re-sends the range
  (twice at most), logging a warning, then leaves a persistent notification.
- **Schedules:** if your automations set presets on a schedule, delete the Nest's own
  schedule and keep Auto-Schedule off in the Google Home app, so the two don't fight.

## Adding the Nest (Learning 3rd gen)

Added 2026-11-28. It has no Matter, so it joins through HA's **Google Nest** integration (Google's Smart Device
Management API): Google Device Access (one-time US$5), a Google Cloud project with the SDM API and an OAuth client
(Web application) whose redirect URI is exactly `https://my.home-assistant.io/redirect/oauth` (HA doesn't store a
redirect; a mistyped one is fixed on the OAuth client in Google Cloud), a Device Access project with that client ID,
then HA → Add integration → Google Nest. HA keeps the client ID and secret as the application credential "HA Client".

## The Ollama fallback agent (from 2026-11-23, unused)

- **HA:** HASS OS 2026.8.1, a Hyper-V VM on the server at `192.168.1.30:8123`.
- **Ollama:** 0.40.16, running on the Windows host with a GTX 1060 6 GB.
  - Listens on `0.0.0.0:11434`, set through the machine env var `OLLAMA_HOST`.
  - Windows Firewall rule **"Ollama from Home Assistant"** allows TCP 11434
    only from `192.168.1.30`, and only on the `vEthernet (VLAN 20)` adapter.
  - To undo, remove the env var and the rule, then restart Ollama.
- **HA Ollama integration:** URL `http://192.168.1.50:11434`.
- **Conversation agents** (all use the same settings: "Assist" AI tools,
  context 16384, max history 10, keep alive -1, think off, and a watch-sized
  prompt):

  | Agent entity | Model | Notes |
  |---|---|---|
  | `conversation.delta_fallback` | `ministral-3:3b` | **Default.** Answered all 8 of 8 test questions, ~2–3 s |
  | `conversation.delta_fallback_qwen3_4b` | `qwen3:4b-instruct-2507-q4_K_M` | Said tomorrow's calendar was empty |
  | `conversation.test_ministral_3_3b` | `ministral-3:3b` | Duplicate made during testing |
  | `conversation.test_qwen3_5_4b` | `qwen3.5:4b` | Missed the weather tool call and got a weekday wrong |

- **Exposed to Assist:** about 68 entities (lights, plugs, temperature
  sensors, 5 media players, the shopping list, the weather, and two
  calendars).
  - Unavailable entities, Emby sessions, browser_mod tabs and a few noisy
    switches were un-exposed to keep the prompt small.
  - The previous exposure list is backed up at
    `%USERPROFILE%\.hass\assist-exposure-backup-2026-11-23.json`.

## Agent prompt

```
You are a voice assistant for Home Assistant.
Answer questions about the world truthfully.
Answer in plain text. Keep it simple and to the point.
Your replies are shown on a small smartwatch screen and may be read aloud: answer in one to three short sentences unless the user asks for more detail. Do not use markdown, bullet lists, tables or emoji.
For anything about the home, the weather, calendars or to-do lists, call the matching tool to get live data before answering. Never say that you will check something without calling a tool in the same turn, and never claim you cannot access the calendar or weather.
```

## Lessons from testing

- **Keep the exposed list small.** With 225 entities exposed (140 of them
  unavailable), replies took 5–12 s. The model also announced tool calls it
  never made.
- **Start a new conversation for each question.** When questions reused one
  `conversation_id`, the 4B model stopped calling tools after a few plain-text
  answers.
- **Use the built-in agent first.** It answers "what's the weather like" and
  device commands in about 0.1 s, and returns `no_valid_targets` /
  `no_intent_match` quickly when it doesn't understand. That makes it a cheap
  first step before the LLM.
- **Expect a slow first reply.** The first request after a model loads takes
  30–40 s; after that, 2–5 s. Keep alive -1 keeps the model loaded. If you
  switch between agents that use different models, Ollama swaps models in the
  6 GB of VRAM.

## Phone app settings

None for Home Assistant. The phone pairs with Delta instead ([pairing.md](../operations/pairing.md)).
If an older version of the app had an HA token saved, the update deletes it. Revoke that
token in HA too: your profile → Security → Long-lived access tokens.
