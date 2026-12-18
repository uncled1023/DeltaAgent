# Home Assistant (2025.x–2026.x) as the hub of a personal AI assistant

Context: user runs HA OS 2026.8 and Ollama on a 6 GB GTX 1060 with a ~3B model. The latest HA release found was 2026.11 (docs reference 2026.11.3). No 2026.12 release was found. Features marked "2026.9+" are newer than the user's 2026.8 install and need an upgrade.

## 1. LLM conversation agents, AI Tasks, tool calling, prompts, history, streaming, memory

### Takeaway
HA has first-party conversation-agent integrations for Ollama, OpenAI, Google Gemini, Anthropic and, from 2026.8, llama.cpp. Each one exposes tools through "AI tools" (LLM APIs). Two are built in: "Device control" (Assist) and the admin-only "Home Assistant" API. Integrations and MCP servers can add more. AI Task (2025.7/2025.8) adds single-shot, stateless LLM jobs with structured output for automations. HA core has no native long-term memory: memory comes only from custom integrations.

### Cited Findings
**Integrations and options**
- Ollama options:
  - Model: default `qwen3:4b-instruct`.
  - Instructions: templated.
  - AI tools: "Device control" (only entities exposed to Assist) or "Home Assistant" (everything, admin-only, not usable by voice satellites).
  - Context window size: default 8192, minimum 2048. Exposed entities count toward it.
  - Max history messages: default 20; 0 keeps all.
  - Keep alive: default -1, which keeps the model loaded.
  - "Think before responding": off by default; thinking is visible under "Show details".
  — [HA Ollama docs](https://www.home-assistant.io/integrations/ollama/)
- Ollama caveats:
  - Only models with tool support can use AI tools.
  - Some smaller models chat worse when tools are selected. The documented workaround is a second agent with the same model and no tools, used for chat.
  - Docs advise: "Expose only the entities you need," because small local models make more mistakes.
  — [HA Ollama docs](https://www.home-assistant.io/integrations/ollama/)
- Ollama AI Task entities accept images only as attachments. Instructions and AI tools are not available to AI tasks. — [HA Ollama docs](https://www.home-assistant.io/integrations/ollama/)
- Sentence triggers run before the conversation agent. They do not run when `conversation.process` is called directly or for follow-up answers. — [HA Ollama docs](https://www.home-assistant.io/integrations/ollama/); [HA Anthropic docs](https://www.home-assistant.io/integrations/anthropic/)
- Anthropic integration (introduced 2024.9):
  - Options: instructions, AI tools, a "Recommended settings" toggle, model, max tokens (includes thinking), caching strategy (Disabled / System prompt / Full, 5-minute cache).
  - Thinking type: Disabled / Enabled / Adaptive / "Between tool calls". Separate thinking budget and Effort settings.
  - Server-side tools: code execution, web search (max searches, optional home location), web fetch, and a "Tool search tool" that loads tools on demand.
  - AI Task: supports PDF attachments and structured output.
  - Not supported: Anthropic memory tool, MCP connector, Files API, compaction, context editing, Agent Skills, 1-hour caching, batch, citations display.
  - "Conversation sessions in Assist expire after 5 minutes."
  — [HA Anthropic docs](https://www.home-assistant.io/integrations/anthropic/)
- 2026.11 Anthropic changes: default model switched to Haiku 5.5, `between_tools` thinking type, effort and thinking type separated, reconfigure flow added. — [2026.11 changelog](https://www.home-assistant.io/changelogs/core-2026.11/)
- 2026.8 added a native llama.cpp integration: "Use a local llama.cpp server, or any OpenAI-compatible endpoint, as a conversation agent." — search summary of [2026.10 release blog](https://www.home-assistant.io/blog/2026/10/07/release-202610/) and related pages. I did not fetch the 2026.8 release post directly.
- 2026.10 changes:
  - OpenAI added GPT-6 Astra and GPT-Image-2.5 models.
  - Gemini (2026.10.2) gained generation parameters and complete WAV TTS responses.
  - The Settings > System "AI tasks" page was renamed **"AI"** and gained a Model Context Protocol card.
  — [2026.10 release blog](https://www.home-assistant.io/blog/2026/10/07/release-202610/)
- 2026.4: Assist can show the agent's reasoning and tool calls in the details view. — [Community guide "So You Want to AI in HA"](https://community.home-assistant.io/t/so-you-want-to-ai-in-home-assistant/1021777)

**AI Task**
- AI Task entity introduced in 2025.7. Actions:
  - `ai_task.generate_data`: text, or structured output via `structure` with per-field `description`, `required` and `selector`.
  - `ai_task.generate_image`: returns `.url`; URLs expire after 1 hour.
  - `ai_task.evaluate`: questions with `type: noul` return a probability at `.answers.<q>.noul`.
  - `ai_task.clear_images`.
  - Common parameters: `task_name`, `instructions` (templated), `attachments` (`media_content_id` such as `media-source://camera/...`), `entity_id` (optional; falls back to preferred entities set under Settings > System > AI > "AI suggestions").
  — [HA AI Task docs](https://www.home-assistant.io/integrations/ai_task/)
- Hard limit: "Each task is a single job. There's no conversation, and AI tasks can't control devices or use AI tools." — [HA AI Task docs](https://www.home-assistant.io/integrations/ai_task/)
- 2026.11 added evaluation tasks, a `clear_images` action, and "AI task generation permissions". — [2026.11 changelog](https://www.home-assistant.io/changelogs/core-2026.11/)
- The AI "Suggest" button (names, descriptions, labels for automations and scripts) shipped in 2025.8 and needs an AI Task entity. Providers include Ollama, OpenAI, Google, Anthropic and OpenRouter. — [HA blog Sep 2025](https://www.home-assistant.io/blog/2025/09/11/ai-in-home-assistant)

**LLM API and tool calling (developer view)**
- An LLM API is a set of tools plus a prompt. Built-in APIs:
  - `assist` ("Device control"): exposed entities, no admin actions.
  - `homeassistant`: registries, logs, automations, config entries; admin-only.
  - Selecting several APIs merges them for the model.
  — [HA LLM API dev docs](https://contributors.home-assistant.io/core/internals/llm-api/)
- Custom integrations can contribute tools through an `llm.py` platform (`async_get_tools`) or register a whole custom `llm.API`.
  - Tool names must be prefixed `domain__name`; unprefixed names stop working in 2027.3.
  - Tools carry MCP-style annotations (`read_only`, `destructive`, `idempotent`, `open_world`).
  - Returning a plain dict is deprecated until 2027.11.
  — [HA LLM API dev docs](https://contributors.home-assistant.io/core/internals/llm-api/)
- 2026.11 added config LLM tools (GetConfigEntries, ReloadConfigEntry, system info, SearchIntegrations). — [2026.11 changelog](https://www.home-assistant.io/changelogs/core-2026.11/)
- 2026.11 conversation changes:
  - "Only let the user who started a conversation continue it".
  - "Process one message per conversation at a time".
  - "Reuse the LLM API instance and system prompt between turns".
  - "Send streamed assistant content to chat log subscribers".
  - "Keep discarded local intent attempts out of the chat log".
  — [2026.11 changelog](https://www.home-assistant.io/changelogs/core-2026.11/)
- 2026.10: KNX and Music Assistant ship their own AI tool sets. Music Assistant's AI search now returns a result list for the model to choose from instead of playing the first hit. — [2026.10 release blog](https://www.home-assistant.io/blog/2026/10/07/release-202610/)

**"Prefer handling commands locally" and shared history**
- With the option on, HA's built-in intent matcher handles the request first. Only unmatched requests go to the LLM. — [HA blog Sep 2025](https://www.home-assistant.io/blog/2025/09/11/ai-in-home-assistant); [Speech-to-Phrase blog Feb 2025](https://home-assistant.io/blog/2025/02/13/voice-chapter-9-speech-to-phrase)
- Recent locally handled commands are shared with the LLM agent, so follow-ups like "Add rice" after "Add milk to my shopping list" work. — [HA blog Sep 2025](https://www.home-assistant.io/blog/2025/09/11/ai-in-home-assistant)
- Each Assist device can use a different LLM. — [HA blog Sep 2025](https://www.home-assistant.io/blog/2025/09/11/ai-in-home-assistant)
- Forum reports of problems with "prefer local":
  - Commands still reach the LLM.
  - Latency rose from about 2.5 s to about 52 s with it on.
  — [Forum thread](https://community.home-assistant.io/t/why-prefer-handling-commands-locally-increases-the-time-from-2-5s-to-52s/947662); [Forum thread](https://community.home-assistant.io/t/prefer-handling-commands-locally-does-not-seem-to-work/1016858)

**Streaming**
- Streaming TTS: Piper and HA Cloud TTS start speaking after the LLM's first few words. Time to first audio fell from 6.62 s to 0.51 s on cloud and from 5.31 s to 0.56 s on Piper. Benchmark: Ollama gemma3:4b on an RTX 3090. — [HA blog Sep 2025](https://www.home-assistant.io/blog/2025/09/11/ai-in-home-assistant)

**Memory**
- HA core has no native long-term memory feature. The community guide treats memory as something the builder supplies (DB, summaries, vector store, or HA entities). — [Community guide](https://community.home-assistant.io/t/so-you-want-to-ai-in-home-assistant/1021777)
- Community memory add-ons:
  - Home Mind: semantic memory agent, v0.8.0 dated 2026-02-09. — [Forum](https://community.home-assistant.io/t/home-mind-conversation-agent-with-persistent-semantic-memory/984251)
  - PERMEAR: local memory/salience layer, HACS. — [Forum](https://community.home-assistant.io/t/custom-integration-permear-local-memory-system-for-home-assistant-agents/1013888)
  - "Memory": stores facts as Markdown files and registers its own LLM API with 3 tools. — [smarthomeassistent.de](https://www.smarthomeassistent.de/home-assistant-memory-assist-langzeitgedaechtnis/)
  - Pyscript plus SQLite long-term memory. — [Forum](https://community.home-assistant.io/t/voice-assistant-long-term-memory/935090)
  - Home Generative Agent (LangGraph-based). — [GitHub](https://github.com/goruck/home-generative-agent)
- LLM Vision (custom) keeps an event "memory" and a Timeline of analyzed camera events. A third-party review lists v1.7.2 as released 3 Sep 2026, with inconsistent dates. — [LLM Vision wiki](https://github.com/valentinfrlch/ha-llmvision/wiki); [PromptQuorum review](https://www.promptquorum.com/power-local-llm/llm-vision-review)

### Inferences
- Without a custom integration, memory can only be approximated:
  - Write facts into helpers or a to-do list, then inject them into the agent's templated Instructions.
  - Or raise "Max history messages". History still resets when the session expires (5 minutes).
- Scripts as tools: from prior knowledge, scripts exposed to Assist become tools. Their description and `fields` map to the tool description and parameters, and a script's response variable is returned to the model. The specific docs page returned 404, so this is not re-verified (see Gaps).
- Tool use on the user's 1060 (6 GB):
  - A 3–4B model fits in VRAM at an 8k context, near the minimum.
  - Each exposed entity inflates the prompt, so keep the Assist exposure list small. Consider two agents: a tool-enabled one with few entities and a chat-only one.
  - The default `qwen3:4b-instruct` is the officially chosen small tool model.
- Personal-agent work like email triage and briefing summaries fits AI Task (stateless, structured output) well. Agentic multi-step reasoning with tools fits the conversation agent better.

### Gaps
- I could not fetch an official page describing script-to-tool mapping; the `/voice_control/expose-scripts/` URL is a 404.
- The exact release that introduced token streaming in the chat UI was not confirmed. From prior knowledge it is around 2025.3; unverified.
- No official per-entity token cost figures were found.
- There is no documented maximum number of tool-call iterations per turn.

## 2. MCP: Server (HA exposes tools) and Client (HA agents use external MCP servers)

### Takeaway
Both integrations exist (introduced 2025.2, maintained by @allenporter, Silver quality). The server supports tools and prompts over HTTP with OAuth 2.0 + PKCE. It has a one-click setup card from 2026.10, and clients include Claude, ChatGPT, Claude Code and Codex. The client supports only tools (no prompts or resources) over Streamable HTTP or SSE, network-only. Stdio servers need a proxy such as mcp-proxy.

### Cited Findings
**MCP Server**
- Exposes "AI tool sets":
  - Device control: exposed entities.
  - Home Assistant: all entities, logs, history, integrations, any action; admin-only.
  - Integration sets such as KNX.
  — [HA MCP Server docs](https://www.home-assistant.io/integrations/mcp_server/)
- Also exposes one prompt and one resource, `homeassistant://assist/context-snapshot`. The resource is available only when Device control is exposed. — [HA MCP Server docs](https://www.home-assistant.io/integrations/mcp_server/)
- URLs: main `/api/mcp`, plus one per tool set (for example `/api/mcp/assist`).
  - Options: expose all AI tools (default on), require admin (default on), read-only (default off).
  - The per-set URLs ignore these options and are never read-only.
  — [HA MCP Server docs](https://www.home-assistant.io/integrations/mcp_server/)
- Each LLM API has a Streamable HTTP endpoint at `/api/mcp/<API ID>`. Assist is open; other APIs need an admin token. — [HA LLM API dev docs](https://contributors.home-assistant.io/core/internals/llm-api/)
- Auth:
  - OAuth 2.0 with PKCE and Client ID Metadata Documents. There is no client secret; any text works if a client demands one.
  - No RFC 7591 Dynamic Client Registration.
  - The client ID must be the AI app's base URL (for example `https://claude.ai`).
  - Reverse-proxy header mismatches (`X-Forwarded-Host`/`-Proto`) cause issuer errors.
  — [HA MCP Server docs](https://www.home-assistant.io/integrations/mcp_server/)
- Supported clients: Claude (web and Desktop, via custom connector), ChatGPT, Claude Code (`claude mcp add --transport http`, HTTPS required), Codex, OpenCode. Cloud clients need HA reachable from the internet (Nabu Casa or similar). — [HA MCP Server docs](https://www.home-assistant.io/integrations/mcp_server/)
- Not supported: sampling, notifications. Used by 9.1% of installs. — [HA MCP Server docs](https://www.home-assistant.io/integrations/mcp_server/)
- 2026.10:
  - Settings > System > AI has an MCP card that turns the server on in one click and lists copyable URLs.
  - New setups expose everything (including future tool sets) and are admin-only by default.
  - The MCP client auto-discovers apps (add-ons) that run their own MCP server.
  — [2026.10 release blog](https://www.home-assistant.io/blog/2026/10/07/release-202610/)

**MCP Client**
- The only option is the server URL. HA tries Streamable HTTP, then falls back to SSE.
  - It cannot launch stdio servers; use mcp-proxy.
  - If the server needs OAuth, HA asks for a client ID and secret and stores them as Application Credentials.
  — [HA MCP client docs](https://www.home-assistant.io/integrations/mcp/)
- Attaching to an agent: agent settings > AI tools > select the MCP server, alongside Device control. Tools apply from the next conversation.
  - Tool list refreshes every 30 minutes.
  - Tools only: prompts, resources, sampling and notifications are not supported.
  - Setup fails if the server offers no tools.
  — [HA MCP client docs](https://www.home-assistant.io/integrations/mcp/)
- Example uses from HA: news, to-do lists, a vinyl catalog. — [HA blog Sep 2025](https://www.home-assistant.io/blog/2025/09/11/ai-in-home-assistant)

### Inferences
- A personal assistant could run its own MCP server (email, Garmin data, memory) over HTTP on the LAN, and an HA Ollama or Anthropic agent would gain those tools.
- MCP tools are not usable from AI Task (no tools), only from conversation agents.
- Because the MCP client has no "resources" support, memory or context must be pulled through tool calls.
- Each added MCP tool adds schema tokens to every turn. That matters for an 8k-context 3B model. The Anthropic "Tool search tool" option mitigates this for cloud use.

### Gaps
- I did not research the community "hass-mcp" (voska) or other third-party MCP servers for HA. The built-in server largely supersedes them.

## 3. Email: reading and triage

### Takeaway
HA cannot read Gmail through the Google Mail integration, which only sends or drafts mail and sets a vacation responder. Reading mail goes through the core **IMAP** integration: an unread-count sensor, an `imap_content` event per message with up to 2048 bytes of body by default, and actions to fetch, move, mark seen or delete. Gmail works over IMAP with an app password. Microsoft 365/Outlook.com IMAP is not usable (no OAuth2).

### Cited Findings
- Google Mail (2023.2, cloud polling):
  - `notify.<account>` sends plain-text mail with cc/bcc/from/alias. `send: false` creates a draft.
  - `google_mail.set_vacation`.
  - No reading, listing or search is documented.
  - Needs your own Google Cloud OAuth client; credentials expire every 7 days if the app stays in "Testing".
  — [HA Google Mail docs](https://www.home-assistant.io/integrations/google_mail/)
- IMAP sensor counts unread mail by default, using a configurable search string (`ALL`, `FROM`, `SUBJECT`, Gmail `X-GM-RAW`). — [HA IMAP docs](https://www.home-assistant.io/integrations/imap/)
- `imap_content` event: fields `server, username, search, folder, text, sender, subject, date, headers, custom, initial, parts, uid`.
  - `text` is clipped to 2048 bytes by default. Events over 32168 bytes are skipped.
  - A custom template can flag messages (`custom: true`).
  — [HA IMAP docs](https://www.home-assistant.io/integrations/imap/)
- IMAP actions: `imap.fetch` (body and part metadata), `imap.fetch_part` (attachment), `imap.move`, `imap.seen`, `imap.delete`. IMAP-Push is on by default. — [HA IMAP docs](https://www.home-assistant.io/integrations/imap/)
- Gmail needs 2-step verification and a 16-character App Password on `imap.gmail.com:993`. Microsoft 365/Live cannot be used. — [HA IMAP docs](https://www.home-assistant.io/integrations/imap/)

### Inferences
- A practical HA-native triage pattern:
  1. An automation triggers on the `imap_content` event.
  2. `imap.fetch` gets the full body by `uid`.
  3. `ai_task.generate_data` returns a structured result (category, urgency, one-line summary, action needed).
  4. Act on it: notify the phone via the companion app, `imap.move` or `imap.seen`, and/or add a To-do item.
- "Summarize my unread emails" on demand would need a script. The script would iterate unread messages (the event or sensor only gives counts and new messages), pass the text to AI Task, and be exposed to the conversation agent as a tool.
- The event model is push-per-new-message. Batch queries are awkward, so a dedicated external email MCP server may be cleaner for full inbox search.

### Gaps
- I found no official or community blueprint specifically for "LLM summarize unread email" in HA 2026.
- I found no Gmail-API read integration in core. Custom options were not researched.

## 4. Calendar and itinerary

### Takeaway
Calendars are first-class entities with `calendar.get_events` and `calendar.create_event` actions and start/end triggers with signed offsets. Google Calendar supports read/write; CalDAV, Local calendar and Apple iCloud (2026.10) also work. Calendar entities poll every 15 minutes, and each entity exposes only the next event as state.

### Cited Findings
- `calendar.get_events` returns events in a date range or duration. `calendar.create_event` works only on writable integrations.
  - Trigger: `event: start|end` with an optional `offset` (for example `-00:15:00`).
  - Calendars are read every 15 minutes.
  — [HA Calendar docs](https://www.home-assistant.io/integrations/calendar/)
- Google Calendar:
  - `google.create_event`. Read/write access is the default; read-only access can be chosen.
  - Triggers carry summary, description and location.
  - The entity tracks only one upcoming event, so it does not handle overlaps. Use automations rather than attributes.
  — [HA Google Calendar docs](https://www.home-assistant.io/integrations/google/)
- 2026.10:
  - Apple iCloud adds calendar entities and Reminders lists as to-do lists, with add/complete/remove syncing.
  - CalDAV, Local and Google events show confirmed or tentative status.
  - Calendar cards gained an add-event button.
  — [2026.10 release blog](https://www.home-assistant.io/blog/2026/10/07/release-202610/)
- 2026.11: calendar groups, a signed offset in calendar/sun triggers, and CalDAV events returned in order. — [2026.11 changelog](https://www.home-assistant.io/changelogs/core-2026.11/)

### Inferences
- Itinerary and travel tracking are not a dedicated HA feature. Typical building blocks: companion-app device tracker, zones, travel-time integrations (such as Waze), and calendar event `location` fed into AI Task. These were not specifically researched.
- Whether the Assist API exposes a calendar-query tool to the LLM by default was not confirmed. Prior knowledge says a calendar get-events tool was added to the Assist API in 2025; unverified. A script wrapping `calendar.get_events` and exposed to Assist is the safe route.

### Gaps
- No verified source on travel or flight tracking integrations.
- The Assist LLM tool for calendars is unverified.

## 5. Habits and tracking

### Takeaway
HA has no first-party habit tracker. The building blocks are To-do lists (Local To-do, CalDAV, iCloud Reminders, Google Tasks), counter and input helpers, template sensors, and recorder history/long-term statistics. To-do lists are reachable by the LLM through built-in list intents.

### Cited Findings
- Built-in Assist intents cover device state, lights, climate, media, timers, **lists**, vacuums, fans and lawn mowers. — [Community guide](https://community.home-assistant.io/t/so-you-want-to-ai-in-home-assistant/1021777)
- Shopping-list style follow-ups work across local intent handling and the LLM ("Add milk..." then "Add rice"). — [HA blog Sep 2025](https://www.home-assistant.io/blog/2025/09/11/ai-in-home-assistant)
- 2026.11: CalDAV to-do items gain a completed time (set on completion), and unchanged CalDAV lists are not re-read. — [2026.11 changelog](https://www.home-assistant.io/changelogs/core-2026.11/)
- Apple iCloud Reminders appear as to-do lists from 2026.10. — [2026.10 release blog](https://www.home-assistant.io/blog/2026/10/07/release-202610/)

### Inferences
- A habit pattern:
  - One `counter` or `input_boolean` per habit, reset by a daily automation.
  - A template sensor computes the streak.
  - Recorder long-term statistics give history.
  - Scripts like "log_habit(name)" are exposed as LLM tools.
  - A nightly AI Task summarizes progress.
- Completed-time support on CalDAV to-dos (2026.11) makes to-do lists usable as a habit log.

### Gaps
- I found no maintained habit-tracker custom integration in this research pass.

## 6. Proactivity: schedules, briefings, notifications, TTS

### Takeaway
Proactivity is automation-driven. Time, calendar or state triggers call `conversation.process` or `ai_task.generate_data`, and the result goes to `notify.mobile_app_*`, TTS, or satellite announcements. The official "Daily summary by Assist" blueprint and allenporter's agenda blueprint are the canonical morning-briefing patterns. Satellites can start conversations or ask questions proactively.

### Cited Findings
- The official daily-summary recipe:
  1. Time trigger at 07:00.
  2. `weather.get_forecasts` with `response_variable`.
  3. `calendar.get_events` with `duration: hours: 18`.
  4. `conversation.process` with `agent_id`.
  5. `notify.send_message` or `notify.<service>` with `agent.response.speech.plain.speech`.
  - Example notify target: `notify.mobile_app_pixel`.
  - Tested only with Local calendar, Met.no and Telegram, and the published YAML has indentation errors.
  — [HA "Daily summary by Assist"](https://home-assistant.io/voice_control/assist_daily_summary)
- Community blueprints:
  - allenporter "Conversation agent Agenda Notification": calendar, tasks, birthdays, location, weather. — [Gist](https://gist.github.com/allenporter/e70d9eb090c7dbdd593cf526e07b4abe)
  - "GPT Multi Calendar Agenda notification" v2: up to 3 calendars and 3 notify services. — [Forum](https://community.home-assistant.io/t/gpt-multi-calendar-agenda-notification/608435)
  - Weather TTS blueprint that requires an AI Task entity. — [Forum](https://community.home-assistant.io/t/blueprint-weather-forecast-alerts-tts-optional-ai-optional-iphone-alarm-integration-your-own-in-home-weatherman/941771)
  - Deterministic no-LLM "Household Briefing". — [Forum](https://community.home-assistant.io/t/household-briefing-a-plain-english-morning-summary-of-your-whole-house-no-cloud-no-llm-no-config/1023968)
- Assist satellite actions:
  - `assist_satellite.announce`.
  - `assist_satellite.start_conversation`.
  - `assist_satellite.ask_question`, which returns the answer to the automation.
  - The Assist Satellite entity dates from 2024.10.
  — [HA Assist Satellite docs](https://www.home-assistant.io/integrations/assist_satellite/)
- HA can start conversations, for example asking whether to close a garage door left open. — [HA blog Sep 2025](https://www.home-assistant.io/blog/2025/09/11/ai-in-home-assistant)
- Music Assistant's announcement action can speak a message through a TTS entity (2026.10). Threema notify was added in 2026.10. — [2026.10 release blog](https://www.home-assistant.io/blog/2026/10/07/release-202610/)

### Inferences
- An Android phone is a notify target (`notify.mobile_app_<device>`), not an Assist satellite in the ESPHome sense. Proactive two-way voice "ask_question" needs satellite hardware such as Voice PE. On the phone, use actionable notifications (prior knowledge; not verified this pass).
- Preferring AI Task over `conversation.process` for briefings avoids polluting chat history and gives structured fields, for example short text for the watch plus long text for the phone.

### Gaps
- Release versions for `start_conversation` and `ask_question` were not confirmed. Prior knowledge says about 2025.4 and 2025.7.
- Android companion actionable-notification and reply details were not fetched.

## 7. Limits: turn-based model, scheduling, long tasks, background loops, context costs

### Takeaway
HA agents are request/response. A turn runs only when a user, `conversation.process` or a satellite action triggers it. Sessions expire after 5 minutes. From 2026.11 a conversation is single-owner and processes one message at a time. There is no background agent loop or long-running task primitive; schedules come from automations. Context cost grows with exposed entities and tool schemas, which counts against Ollama's 8k default.

### Cited Findings
- Assist conversation sessions expire after 5 minutes. — [HA Anthropic docs](https://www.home-assistant.io/integrations/anthropic/)
- 2026.11: "Only let the user who started a conversation continue it" and "Process one message per conversation at a time and keep failed messages." — [2026.11 changelog](https://www.home-assistant.io/changelogs/core-2026.11/)
- AI Tasks are single jobs with no conversation and no tools. — [HA AI Task docs](https://www.home-assistant.io/integrations/ai_task/)
- Ollama context default is 8192, and exposed entities count toward it. — [HA Ollama docs](https://www.home-assistant.io/integrations/ollama/)
- Prompt processing can take several seconds before the first token: "Fast generation does not automatically mean fast interaction." — [Community guide](https://community.home-assistant.io/t/so-you-want-to-ai-in-home-assistant/1021777)
- Home-LLM (acon96):
  - Requires HA ≥ 2026.5.
  - Backends: built-in llama.cpp, Ollama, OpenAI-compatible servers, Anthropic/OpenAI-style APIs.
  - Models: Home-Llama-3.2-3B and Home-FunctionGemma-270m.
  - v0.4 added an agentic tool loop. v0.5.0 routes through the HA chat API and trims to the model context.
  - Supports AI Task.
  — [GitHub home-llm](https://github.com/acon96/home-llm)
- Per the Home LLM Leaderboard, local models using 8GB+ VRAM nearly keep up with cloud models. — [HA blog Sep 2025](https://www.home-assistant.io/blog/2025/09/11/ai-in-home-assistant)
- Other community agents:
  - Extended OpenAI Conversation (jekalmin): still exists and now has "skills" under the config dir; 2026 activity is unclear. — [Algolia docs mirror](https://docsearch.algolia.com/mcp/docs/repo/jekalmin/extended_openai_conversation); [Forum](https://community.home-assistant.io/t/custom-component-extended-openai-conversation-lets-control-entities-via-chatgpt/636500?page=20)
  - Home Generative Agent (LangGraph). — [GitHub](https://github.com/goruck/home-generative-agent)
  - custom-conversation. — [GitHub](https://github.com/michelle-avery/custom-conversation)

### Inferences
- A 6 GB GTX 1060 with a 3B model falls below the leaderboard's "8GB+" tier. Expect weaker tool-calling accuracy. Strategies:
  - Tiny exposure lists.
  - Prefer-local for device commands.
  - Home-Llama-3.2-3B, or the default qwen3:4b-instruct if it fits.
  - Route complex personal-assistant reasoning (email triage, planning) to a cloud agent (Anthropic/Gemini) through AI Task or a second agent.
- For an external personal agent (outside HA) that needs long-running loops or memory, use HA as a tool provider through the MCP Server rather than as the brain. HA's agent model cannot run background loops.

### Gaps
- No published per-turn tool-iteration cap or token cost per entity was found.
- Extended OpenAI Conversation and hass-mcp 2026 maintenance status was not verified.
