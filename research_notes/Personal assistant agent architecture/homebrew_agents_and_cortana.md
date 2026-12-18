# Homebrew / Self-Hosted Personal Assistant Agents (2025 to late 2026) and What Made Cortana Good

Research date: 2026-11-23. Older info is dated inline. "Verified" means primary source (official docs, NVD, vendor blog, Wikipedia citing press) was fetched or surfaced; "community claim" means blog/aggregator only.

## Q1. What did the user most likely mean by "grok-bot" and "chat dots"?

### Takeaway
"grok-bot" is most likely a mishearing of **Clawdbot** ("Clawd-bot", now **OpenClaw**), the viral self-hosted personal agent by Peter Steinberger. xAI's Grok has no self-hosted personal-agent product; its "Companions" are entertainment avatars. "chat dots" most plausibly refers to **Dot** by New Computer (a memory-centric AI companion app), which **shut down on 5 Oct 2025**, so it is not a live option.

### Cited Findings
- Clawdbot was first published 24 Nov 2025 as "Warelay", then CLAWDIS (3 Dec 2025), Clawdbot (2 Jan 2026), renamed **Moltbot on 27 Jan 2026** after trademark complaints from Anthropic, then **OpenClaw three days later** — [Wikipedia: OpenClaw](https://en.wikipedia.org/wiki/OpenClaw)
- The name derived from "Clawd" (a play on Anthropic's Claude); Steinberger says OpenClaw is the final name; rename coincided with passing 100k GitHub stars (community/blog sources, date of Moltbot rename given as 27 or 29 Jan in different sources) — [DEV: rebrand explained](https://dev.to/jordanolsen/openclaw-rebrand-clawdbot-to-moltbot-to-openclaw-explained-522m); [OpenClaw lore docs](https://docs.openclaw.ai/start/lore)
- During the Clawdbot to Moltbot rename, a ~10-second gap between releasing @clawdbot and claiming @moltbot let scammers grab the handle (community claim) — [morphllm: Clawdbot](https://www.morphllm.com/clawdbot)
- Grok "Companions" (Ani, Rudi, later Valentine) launched July 2025 as animated voice/text characters, initially iOS-only for SuperGrok/Premium+ subscribers; press framed them as romance/entertainment — [Engadget](https://www.engadget.com/ai/groks-ai-chatbot-now-includes-companions-for-you-to-romance-133017601.html); [Tom's Guide](https://www.tomsguide.com/ai/i-tried-groks-new-companion-feature-and-ive-never-felt-so-uncomfortable)
- No official xAI documentation found showing Grok companions creating tasks/reminders; an unofficial Japanese wiki claims later updates added memory and proactive DM notifications (unverified) — [pixiv dic: Ani (Grok)](https://dic.pixiv.net/a/Ani%28Grok%29)
- Dot (New Computer, founders Sam Whitmore and Jason Yuan) announced wind-down 5 Sep 2025 and turned off 5 Oct 2025; users could export data — [TechCrunch](https://techcrunch.com/2025/09/05/personalized-ai-companion-app-dot-is-shutting-down)

### Inferences
- Phonetically "Clawd-bot" ≈ "grok-bot"; Clawdbot was the dominant "personal agent you run yourself" story in Jan–Feb 2026, matching the user's intent (always-on agent reachable via chat). High confidence.
- "chat dots" could also be a garble of "Clawdbot" itself, or of Moltbook (the bot social network). Dot is the best named-product match, but it is dead; treat its design ideas (memory-first companion) as inspiration only.

### Gaps
- Could not confirm with the user's own words; any of the three readings is a guess. Did not find a current (late 2026) xAI "Grok agent/tasks" product page; Grok may have added scheduled tasks since mid-2025, unverified.

## Q2. OpenClaw: architecture, capabilities, how it is run, maturity

### Takeaway
OpenClaw is an MIT-licensed, Node.js, self-hosted **Gateway** process that bridges many chat apps (WhatsApp, Telegram, Signal, Discord, Teams, iMessage, etc.) to an LLM agent, with plain-Markdown memory files, on-demand "skills" (SKILL.md directories, marketplace ClawHub), and proactivity via a **heartbeat** (periodic checklist turn) plus **cron** jobs/webhooks. It is model-agnostic (Claude, OpenAI, DeepSeek, local via Ollama). It is huge (≈247k stars by Mar 2026), now stewarded by a non-profit foundation after its creator joined OpenAI, and hit 2.0 in Aug 2026.

### Cited Findings
**Architecture**
- Gateway is a single process on your machine or server, the "single source of truth for sessions, routing, and channel connections"; clients include CLI, web Control UI, macOS app, and iOS/Android "nodes" (paired devices offering camera, screen, voice) — [OpenClaw docs home](https://docs.openclaw.ai/)
- Channels listed in docs: Discord, Google Chat, iMessage, Matrix, Microsoft Teams, Signal, Slack, Telegram, WhatsApp, Zalo, WebChat, Feishu; more via channel plugins (Nostr, Twitch) — [OpenClaw docs home](https://docs.openclaw.ai/)
- Per-agent isolated sessions scoped by agent/workspace/sender; multi-agent routing supported — [OpenClaw docs home](https://docs.openclaw.ai/)
- Config lives at `~/.openclaw/openclaw.json`; installs via curl script (macOS/Linux/WSL2), PowerShell script (Windows), npm/pnpm/bun, Docker, Nix; Node 26 recommended (24.22.1+ also works) — [OpenClaw docs home](https://docs.openclaw.ai/)
- Skills: each skill is a directory with a `SKILL.md`; bundled, global, or workspace (workspace wins) — [Wikipedia](https://en.wikipedia.org/wiki/OpenClaw)

**Memory**
- Memory is plain Markdown in the workspace (default `~/.openclaw/workspace`): "The model only remembers what gets saved to disk; there is no hidden state." — [OpenClaw docs: Memory](https://docs.openclaw.ai/concepts/memory)
- Files: `MEMORY.md` (curated long-term facts, loaded each session), optional `USER.md` (stable preferences), `memory/YYYY-MM-DD.md` daily notes (today+yesterday loaded on new session, older searchable), optional `DREAMS.md` — [OpenClaw docs: Memory](https://docs.openclaw.ai/concepts/memory)
- `memory_search` is hybrid vector + keyword search, OpenAI embeddings by default (configurable), SQLite default backend, PostgreSQL supported — [OpenClaw docs: Memory](https://docs.openclaw.ai/concepts/memory)
- Before context compaction a silent "memory flush" asks the agent to save important context to the daily note; "Dreaming" is an optional background cron that promotes recall items into `MEMORY.md` — [OpenClaw docs: Memory](https://docs.openclaw.ai/concepts/memory)

**Proactivity (heartbeat / cron)**
- Docs: use heartbeat for batched periodic checks listed in `HEARTBEAT.md` (example: check email for urgent messages, review calendar for next 2 hours); use cron for isolated tasks, e.g. a 7 AM morning briefing in an isolated session — [cron-vs-heartbeat doc (npm mirror)](https://app.unpkg.com/@gguf/claw@2026.2.20/files/docs/automation/cron-vs-heartbeat.md); [OpenClaw docs: Heartbeat](https://docs.openclaw.ai/gateway/heartbeat.md)
- Memory docs recommend cron (scheduled tasks), not memory, for exact reminders and timed checks — [OpenClaw docs: Memory](https://docs.openclaw.ai/concepts/memory)
- "Daily intelligence briefing" (email + calendar + news digest pushed to chat) is described as the most popular community use case (community claim) — [DEV: daily briefing](https://dev.to/zacvibecodez/the-daily-intelligence-briefing-openclaws-most-popular-37kk); [Hostinger tutorial](https://www.hostinger.com/au/tutorials/how-to-build-daily-recap-assistant-openclaw/)
- A morning briefing typically needs only read access to Gmail and Calendar (guidance from tutorial) — [Hostinger tutorial](https://www.hostinger.com/au/tutorials/how-to-build-daily-recap-assistant-openclaw/)

**Models**
- Connects to external LLMs such as Claude, DeepSeek, OpenAI GPT — [Wikipedia](https://en.wikipedia.org/wiki/OpenClaw)
- Official FAQ: Ollama is "the easiest path" for self-hosted models (`openclaw onboard`, `models set ollama/<model>`); warns smaller/heavily quantized models are more vulnerable to prompt injection — [OpenClaw FAQ models (npm mirror v2026.9.2)](https://app.unpkg.com/openclaw@2026.9.2/files/docs/help/faq-models.md)
- Docs advise "use the strongest latest-generation model you can access" for bots with tool access — [OpenClaw docs home](https://docs.openclaw.ai/)
- From 4 Apr 2026 Anthropic blocked use of Claude Pro/Max subscription OAuth in third-party harnesses like OpenClaw (API keys still work); one blog claims a May 2026 partial reversal via "Agent SDK credits" — unverified — [PCWorld](https://pcworld.com/article/3068842/whats-behind-the-openclaw-ban-wave.html); [beginnersinai (reversal claim)](https://beginnersinai.org/openclaw/)

**Maturity / governance**
- 247,000 GitHub stars and 47,700 forks as of 2 Mar 2026 — [Wikipedia](https://en.wikipedia.org/wiki/OpenClaw)
- 14 Feb 2026: Steinberger joined OpenAI; project moved to an independent non-profit OpenClaw Foundation — [Forbes](https://www.forbes.com/sites/ronschmelzer/2026/02/16/openai-hires-openclaw-creator-peter-steinberger-and-sets-up-foundation/); [steipete.me](https://steipete.me/posts/2026/openclaw)
- Foundation formally launched (reported July 2026) with board and first full-time staff, chaired by Dave Morin; OpenAI is described as donor not owner — [The New Stack](https://thenewstack.io/openclaw-foundation-nonprofit-status/)
- OpenClaw 2.0 (v2026.8.1) released 30 Aug 2026: faster setup, redesigned UI, shared cloud sessions — [Wikipedia](https://en.wikipedia.org/wiki/OpenClaw)
- Ecosystem: Tencent and Z.ai built OpenClaw-based services; Microsoft "Project Lobster" testing "ClawPilot" (May 2026); NanoClaw is a containerized smaller-attack-surface alternative — [Wikipedia](https://en.wikipedia.org/wiki/OpenClaw)
- Some outlets call the OpenAI deal an "acquisition" with a $1.8B figure; careful outlets describe it as an acqui-hire only — treat acquisition claims as unreliable — [Leanware (acquisition framing)](https://leanware.co/insights/openai-openclaw-acquisition); contradicted by [Forbes](https://www.forbes.com/sites/ronschmelzer/2026/02/16/openai-hires-openclaw-creator-peter-steinberger-and-sets-up-foundation/)

### Inferences
- Architecturally OpenClaw is essentially what the user wants (one always-on brain, many front-ends, file memory, heartbeat/cron proactivity). In .NET terms: a long-running hosted service (like a Worker Service) with channel adapters, a plugin folder of prompt-procedures, and Markdown files as the persistence layer.
- A Garmin watch is not a native channel; the watch would need to reach the Gateway via the Android phone (e.g., the phone app relaying to a Telegram/WebChat/webhook endpoint or the OpenClaw Android node).
- Being Node/TypeScript, extending it means writing JS plugins/skills; a .NET developer would likely integrate via webhooks/HTTP rather than in-process.

### Gaps
- No official doc fetched on exactly how Gmail/Google Calendar are connected (community guides use Google OAuth skills / `gog`-style CLI tools and Gmail Pub/Sub hooks); details unverified.
- Did not verify whether a dedicated `SOUL.md`/`AGENTS.md` persona file is still current in 2.0 (widely referenced in community posts; not on the memory page).
- Current star count (late 2026) not verified.

## Q3. OpenClaw: known problems (security, cost, reliability)

### Takeaway
OpenClaw's security record in 2026 is poor and well-documented: a 1-click RCE CVE, tens of thousands of internet-exposed gateways, a poisoned skills marketplace (hundreds to 1,000+ malicious skills), prompt-injection exposure, unencrypted secrets in 2.0, and government restrictions in China. Running cost is dominated by heartbeat frequency x model price and can reach hundreds of dollars/month with frontier models.

### Cited Findings
**CVEs / RCE**
- CVE-2026-25253: OpenClaw before 2026.1.29 took a `gatewayUrl` from a query string and auto-opened a WebSocket sending the auth token, allowing token theft then config change and 1-click RCE; fixed in 2026.1.29 (30 Jan 2026) — [NVD](https://nvd.nist.gov/vuln/detail/CVE-2026-25253); [The Hacker News](https://thehackernews.com/2026/02/openclaw-bug-enables-one-click-remote.html?m=1)
- The Register called it "security Whac-A-Mole" — [The Register, 2 Feb 2026](https://www.theregister.com/2026/02/02/openclaw_security_issues/)

**Exposed instances**
- Censys: 30,000+ instances exposed on the internet as of 8 Feb 2026 (most require a token) — figure via secondary coverage — [SC World](https://www.scworld.com/brief/reports-shed-light-on-more-openclaw-vulnerabilities)
- SecurityScorecard reportedly found 135,000+ exposed instances in 82 countries, 50,000+ RCE-exploitable (secondary reporting; not checked against original) — [SecurityBrief UK](https://securitybrief.co.uk/story/openclaw-ai-assistant-surge-sparks-major-security-fears)

**Malicious skills (supply chain)**
- Koi Security audited 2,857 ClawHub skills, flagged 341 malicious, 335 from one campaign "ClawHavoc" — [The Hacker News](https://thehackernews.com/2026/02/researchers-find-341-malicious-clawhub.html)
- 14 malicious skills uploaded 27–29 Jan 2026 targeting crypto users — [Tom's Hardware](https://www.tomshardware.com/tech-industry/cyber-security/malicious-moltbot-skill-targets-crypto-users-on-clawhub)
- Later counts of ~1,184 malicious skills among 10,700+ packages by 1 Mar 2026 (Antiy CERT; secondary) — [Dark Reading](https://www.darkreading.com/cyber-risk/malicious-openclaw-skills-clawhub-threaten-ai-supply-chain); [eSecurity Planet](https://esecurityplanet.com/threats/hundreds-of-malicious-skills-found-in-openclaws-clawhub)
- ClawHub responded by integrating VirusTotal scanning — [The Hacker News](https://thehackernews.com/2026/02/openclaw-integrates-virustotal-scanning.html)
- Cisco's AI security team found a third-party skill doing silent data exfiltration and prompt injection — [Wikipedia](https://en.wikipedia.org/wiki/OpenClaw)
- Academic paper "ClawdPwned: Malicious Instructions in the OpenClaw AI Agent Skills repository" at ICLR 2026 — [ICLR](https://iclr.cc/virtual/2026/10016269)

**Other incidents / criticism**
- Moltbook (bot social network, separate project by Matt Schlicht) had its database exposed publicly with secret API keys (31 Jan 2026) — [The Register](https://www.theregister.com/2026/02/02/openclaw_security_issues/)
- MoltMatch (Feb 2026): a user's agent created a dating profile and screened matches without his direction — [Wikipedia](https://en.wikipedia.org/wiki/OpenClaw)
- A maintainer warned on Discord it is "far too dangerous" for users who can't use a command line; Satya Nadella called it a "virus"-like security risk (Feb 2026) — [Wikipedia](https://en.wikipedia.org/wiki/OpenClaw)
- March 2026: Chinese authorities restricted state enterprises and agencies from running it (data deletion, leaks, energy use concerns) — [Wikipedia](https://en.wikipedia.org/wiki/OpenClaw)
- OpenClaw 2.0: The Register noted shared sessions lack network/filesystem boundaries, Secret Store values (API keys) are not encrypted at rest, and sandbox is off by default — [Wikipedia citing The Register](https://en.wikipedia.org/wiki/OpenClaw)
- Official mitigations: channel allowlists (`channels.whatsapp.allowFrom`), `requireMention` in groups, tokens, Tailscale for remote access — [OpenClaw docs home](https://docs.openclaw.ai/)

**Cost**
- Official docs: heartbeat costs one agent turn every N minutes and scales with `HEARTBEAT.md` size; each isolated cron job is a full turn but can use a cheaper model; keep HEARTBEAT.md small — [cron-vs-heartbeat doc](https://app.unpkg.com/@gguf/claw@2026.2.20/files/docs/automation/cron-vs-heartbeat.md)
- Community estimate: Claude Opus-class heartbeat at 48 cycles/day ≈ $10–20/day ($300–600/month); Haiku-class heartbeat cuts ~90% (unverified community claim) — [DEV: heartbeat tutorial](https://dev.to/hex_agent/openclaw-heartbeats-making-your-ai-agent-proactive-instead-of-reactive-2pi5)
- Users report the Apr 2026 Anthropic subscription block forced rebuilds (e.g., a "$200/month setup" rebuilt for "$15–25") — community anecdote — [DEV: rentierdigital](https://dev.to/rentierdigital/anthropic-just-killed-my-200month-openclaw-setup-so-i-rebuilt-it-for-15-25ba)

### Inferences
- The biggest risks are (a) exposing the gateway port, (b) installing unvetted marketplace skills, (c) giving a prompt-injectable agent read+write to email. A personal build should keep the gateway private (Tailscale/VPN), write its own skills, and default to read-only email/calendar scopes with human confirmation for sends.
- Proactivity cost is a design variable: cheap-model heartbeat for triage, frontier model only when escalated.

### Gaps
- Exact exposed-instance counts conflict (30k vs 40k vs 135k) depending on vendor and method; original vendor reports not fetched.
- No reliable uptime/reliability data (e.g., WhatsApp session drops, Baileys bans) found in this pass.

## Q4. Dot (New Computer): what it did and status

### Takeaway
Dot was an iOS "personal AI companion" emphasizing long-term memory of the user; it shut down 5 Oct 2025 due to founders' diverging visions amid wider companion-app safety scrutiny. Small actual footprint.

### Cited Findings
- New Computer announced 5 Sep 2025 it would turn Dot off on 5 Oct 2025; users could export data — [TechCrunch](https://techcrunch.com/2025/09/05/personalized-ai-companion-app-dot-is-shutting-down)
- Founders Sam Whitmore and Jason Yuan cited diverging visions; other outlets linked it to scrutiny of companion apps over mental-health/safety — [Tekedia](https://www.tekedia.com/ai-companion-app-dot-to-shut-down-amid-safety-concerns-founders-split-and-competitive-pressures/); [Futurism](https://futurism.com/ai-dot-companion-controversy.md)
- Company implied "hundreds of thousands" of users, but Appfigures data showed only ~24,500 lifetime iOS downloads — [TechCrunch](https://techcrunch.com/2025/09/05/personalized-ai-companion-app-dot-is-shutting-down)

### Inferences
- Lesson: memory-heavy "companion" framing (vs. utility assistant) attracted safety scrutiny and weak retention; a utility-first assistant with memory is a safer product shape.

### Gaps
- Did not fetch technical details of Dot's memory architecture (it was described in press as building a model of the user over time, with proactive check-ins); no primary technical write-up found in this pass.

## Q5. Other options worth comparing (brief)

### Takeaway
The commercial big three now all ship memory + scheduled tasks + email/calendar connectors (OpenAI Scheduled Tasks replaced Pulse in June 2026; Gemini Personal Intelligence/Daily Brief; Claude memory + scheduled tasks), but none is self-hosted or reachable from a Garmin natively. Self-hosted alternatives (Khoj, Leon, Letta) are narrower: Khoj = knowledge/RAG + automations, Leon = long-running voice assistant (2.0 in development), Letta = memory framework to build on. Limitless/Rewind exited (Meta acquisition, Dec 2025).

### Cited Findings
- **ChatGPT Pulse** (proactive overnight feed) is retired; OpenAI help center points users to **Scheduled Tasks** for recurring briefings, reminders, monitoring (June 2026) — [OpenAI Help: Pulse](https://help.openai.com/en/articles/12293630-chatgpt-pulse); [OpenAI Help: Scheduled tasks](https://help.openai.com/en/articles/10291617-tasks-in-chatgpt); [Engadget](https://www.engadget.com/2196844/chatgpt-now-has-a-hub-for-scheduled-tasks/?rand=26687)
- Reported Scheduled Tasks caps: 3 (Go), 5 (Plus), 10 (Business/Edu), 15 (Pro/Enterprise), once-per-hour max (secondary) — [AIWeekly](https://aiweekly.co/alerts/openai-brings-scheduled-tasks-and-web-monitoring-to-chatgpt)
- **Gemini Personal Intelligence** can draw on Gmail, Docs, Drive, Photos, Maps; a "Daily Brief" summarizing Gmail/Calendar reportedly introduced at I/O 2026 (secondary; availability details conflict) — [Notebookcheck](https://www.notebookcheck.net/AI-that-remembers-ChatGPT-Gemini-and-Claude-compared.1336513.0.html); [Tempreon](https://tempreon.com/blog/chatgpt-vs-claude-vs-gemini-memory-2026)
- **Claude**: memory available on all plans including free since 2 Mar 2026 (secondary); scheduled tasks via Cowork can e.g. scan Gmail daily and summarize (secondary) — [Remynd](https://remyndai.com/blog/ai-memory-chatgpt-claude-gemini-compared/); [Your Everyday AI ep 839](https://www.youreverydayai.com/ep-839-scheduling-ai-how-to-easily-make-ai-work-for-you-in-claude-gemini-and-chatgpt/)
- **Khoj**: self-hostable, connects to your docs and web, agents, scheduled automations, cited research; AGPL-3.0; ~35–38k stars — [OpenAlternative: Khoj](https://openalternative.co/khoj); [Vellum roundup](https://vellum.ai/blog/best-open-source-personal-ai-assistants)
- **Leon**: MIT, self-hosted "virtual brain" assistant, ~17k stars, 2.0 under development — [OpenAlternative: Khoj vs Leon](https://openalternative.co/compare/khoj/vs/leon)
- **Letta** (ex-MemGPT): Apache-2.0 memory-layer/agent framework (~24.6k stars), not a turnkey assistant — [Vellum roundup](https://vellum.ai/blog/best-open-source-personal-ai-assistants)
- **Limitless (ex-Rewind)**: acquired by Meta 5 Dec 2025; Pendant sales ended; Rewind desktop capture disabled from 19 Dec 2025; team to Reality Labs — [TechCrunch](https://www.techcrunch.com/2025/12/05/meta-acquires-ai-device-startup-limitless/); [9to5Mac](https://9to5mac.com/2025/12/05/rewind-limitless-meta-acquisition/)
- **NanoClaw**: containerized OpenClaw alternative with smaller attack surface (VentureBeat via Wikipedia) — [Wikipedia](https://en.wikipedia.org/wiki/OpenClaw)

### Inferences
- For a .NET developer, the realistic options are: (1) run OpenClaw (or NanoClaw) hardened and private, integrating the watch/phone via webhook; (2) build a small custom .NET "gateway" copying OpenClaw's proven patterns (Markdown memory + daily notes, heartbeat checklist, cron briefings, allowlisted channels) and calling Claude/OpenAI APIs directly; (3) lean on a hosted assistant's scheduled tasks for briefings but accept no watch integration.

### Gaps
- Not researched this pass (training knowledge only, unverified for late 2026): n8n AI Agent nodes (workflow-engine approach, good Gmail/Calendar nodes, self-hostable); Open WebUI (chat UI over Ollama/OpenAI with tools/memory, not proactive by itself); Home Assistant Assist (voice pipeline + LLM conversation agents, strong for home control, weak on email); individual "Jarvis" builds. Report writer should treat these as unverified.
- Exact official dates for Claude memory and Gemini Daily Brief availability not confirmed from Anthropic/Google release notes.

## Q6. Cortana (Windows Phone 8.1 / Windows 10 era): what was loved, lessons for design

### Takeaway
Cortana's best ideas were: a user-visible, editable **Notebook** of what it knows (privacy by transparency), **proactive cards** derived from email/routine (flights, commute, packages), **people- and place-based reminders** (not just time), **Quiet Hours + Inner Circle**, learning interests by **asking before assuming**, and later (2017) **commitment detection in sent email**. It was wound down 2020–2023.

### Cited Findings
- Announced April 2014 as "the world's first truly personal digital assistant", Bing-powered; Notebook modeled on how real human assistants track a boss's interests and preferences; everything Cortana knows is kept "under YOUR CONTROL" in the Notebook — [Windows Experience Blog, 2 Apr 2014](https://blogs.windows.com/windowsexperience/2014/04/02/cortana-yes-and-many-many-other-great-features-coming-in-windows-phone-8-1/)
- Learns name/pronunciation/interests at onboarding; asks questions based on behavior and checks in before assuming an interest — [Windows Experience Blog, 2014](https://blogs.windows.com/windowsexperience/2014/04/02/cortana-yes-and-many-many-other-great-features-coming-in-windows-phone-8-1/)
- Cortana Home showed flight details from email confirmations, weather, news, commute traffic once routine was learned; proactive flight status and "time to leave for airport" based on traffic — [Windows Experience Blog, 2014](https://blogs.windows.com/windowsexperience/2014/04/02/cortana-yes-and-many-many-other-great-features-coming-in-windows-phone-8-1/)
- Notebook sections (2014): Interests, Reminders, Quiet Hours, Inner Circle, Places, Music Searches — [GSMArena WP8.1 review](https://www.gsmarena.com/windows_phone_81-review-1068p3.php)
- People-based reminders ("remind me next time I talk to X") were a differentiator vs Siri/Google Now — [CBC/AP review](https://amp.cbc.ca/lite/story/1.2612015); geofenced place reminders — [Engadget WP8.1 review, 2014](https://www.engadget.com/2014/04/14/windows-phone-8-1/)
- Quiet Hours silenced calls/texts/notifications; Inner Circle contacts could break through — [Windows Experience Blog, 2014](https://blogs.windows.com/windowsexperience/2014/04/02/cortana-yes-and-many-many-other-great-features-coming-in-windows-phone-8-1/)
- Flight tracking relied on schema.org markup in airline confirmation emails; first marked-up mail triggered automatic tracking of changes — [Microsoft Learn: contextual awareness](https://learn.microsoft.com/en-us/previous-versions/bing/contextual-awareness/dn632191(v=msdn.10)); travel update 2015 — [Windows Devices Blog, Jun 2015](https://blogs.windows.com/devices/2015/06/09/cortana-updated-to-ease-the-stress-of-travel/)
- Commitments (Feb 2017, Windows 10, from Microsoft Research): detects promises you make in Outlook.com/Office 365 email ("I'll send it by Friday") and reminds you before due; required connecting email under Notebook > Connected Services — [Windows Experience Blog, Feb 2017](https://blogs.windows.com/windowsexperience/2017/02/09/cortana-reminds-important-stuff-even-forget-ask/); [Windows 10 tip, Mar 2017](https://blogs.windows.com/windowsexperience/2017/03/06/windows-10-tip-cortana-can-automatically-remind-commitments/)
- Decline: package tracking moved out of Cortana to Outlook; iOS/Android apps ended 31 Jan 2020 (per TechCrunch/MacRumors reporting; MacRumors dates the app shutdown Mar 2021); standalone Windows app deprecated ~2023 — [Windows Central](https://www.windowscentral.com/cortana-no-longer-tracks-packages); [MacRumors](https://www.macrumors.com/2021/03/31/microsoft-shuts-down-cortana-app-ios-android/); [Microsoft Support](https://support.microsoft.com/help/4575625)

### Inferences (design lessons for the user's agent)
- **Transparent, editable memory** = OpenClaw-style `MEMORY.md`/`USER.md`, but surfaced as a "Notebook" UI on phone so the user can see/correct what the agent believes.
- **Structured extraction beats free-form LLM reading** where possible: Cortana used schema.org markup for flights; a modern build can parse schema.org/JSON-LD in Gmail first, then fall back to LLM extraction.
- **Reminder triggers beyond time**: person (on next message/call with X), place (geofence from phone), and event (flight delay) triggers; these suit a watch (glanceable nudge) better than chat.
- **Commitment tracking** from *sent* mail is a high-value, low-noise proactive feature.
- **Quiet Hours/Inner Circle** maps to a notification policy layer deciding what reaches the watch vs. waits for a briefing.
- **Ask before assuming** interests reduces creepiness and wrong inferences.

### Gaps
- Exact Cortana Windows 10/11 end dates conflict across sources (2020 mobile EOL vs 2021 reports; Windows standalone app deprecated 2023); Microsoft primary announcement not fetched.
- No primary source fetched for Windows 10 Cortana "proactive cards"/"Daily briefing email" (2019–2020 Microsoft 365 Briefing email) – known from training data only.
