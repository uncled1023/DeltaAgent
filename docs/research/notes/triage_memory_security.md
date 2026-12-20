# Personal assistant agent: email triage, long-term memory, security, proactivity (state as of Nov 2026)

Scope: single-user agent that reads Gmail, tracks calendar/itinerary/habits, remembers context, and takes actions (phone alarms, calendar events, Home Assistant). Research date: 2026-11-23. Roughly 16 searches/fetches; many items below come from secondary coverage, flagged where relevant.

## Email triage: how do existing tools detect "needs reply" / commitments / follow-ups, and how to do it cheaply without reprocessing?

### Takeaway
The proven pattern is a small set of state labels written back into the mailbox ("To Reply", "Awaiting Reply", "Follow-up"), set by an LLM judgment on inbound *and* outbound mail, cleared by deterministic thread events (a new reply arrives or is sent), plus time-threshold follow-up reminders. Incremental processing is done with Gmail `historyId` + `users.watch`/Pub/Sub, with a full resync on a 404 and periodic polling as a safety net. Commitment detection ("I'll send X by Friday") is an old, proven idea (Cortana, 2017) that LLMs now make easy.

### Cited Findings
**Inbox Zero (elie222, open source), "Reply Zero" / reply tracker**
- The README describes it as tracking "emails to reply to and those awaiting responses." — [inbox-zero README](https://raw.githubusercontent.com/elie222/inbox-zero/main/README.md)
- Two labels: **To Reply** (you owe a response) and **Awaiting Reply** (waiting on someone else). They appear as ordinary Gmail labels or Outlook categories, so they show up in any client. — [Inbox Zero docs: Reply Zero](https://docs.getinboxzero.com/essentials/reply-zero.md)
- Follow-up reminders: separate thresholds for "they haven't replied" and "you haven't replied", each defaulting to **3 days**, with **weekends excluded**. Matching threads get a **Follow-up** label, which is **removed when a new reply arrives or you send one**. Optional auto-drafted nudges. A "Find follow-ups" action scans existing mail on demand. Reminders can go to Slack, Teams or Telegram, with "Open in Gmail" and "Mark done" actions (Mark done stops reminders for that conversation). — [Inbox Zero docs](https://docs.getinboxzero.com/essentials/reply-zero.md)
- Marketing page: the AI scans incoming mail and labels threads that need a reply "To Reply". Sent mail that expects a response is tagged "Awaiting Reply", and that tag is removed automatically when the other person responds. — [Inbox Zero blog (2026 guide)](https://www.getinboxzero.com/blog/post/how-to-see-all-emails-waiting-for-reply)
- Implementation history: the Feb 2025 PR includes commits "Reply tracking for inbound email" and "Use ai to check if outbound email needs a reply". So outbound classification ("does my sent email expect a reply?") is its own LLM call. — [inbox-zero PR #320](https://github.com/elie222/inbox-zero/pull/320/files)
- API: `GET /api/v1/reply-tracker?type=needs-reply|needs-follow-up` with pagination. — [Inbox Zero API reference](https://docs.getinboxzero.com/api-reference/endpoint/get-reply-tracker)
- Inbox Zero also ships as an MCP server. — [mcp.so listing](https://mcp.so/server/Inbox%20Zero%20AI%20MCP/elie222)

**Cortana "commitments" / suggested reminders (Microsoft, Feb 2017, not 2019)**
- Launched Feb 2017 on Windows 10 (US). Cortana scanned email for commitments such as "I'll send you that report tomorrow" and then reminded the user. Microsoft Research supplied the ML. — [Windows blog, 2017-02-09](https://blogs.windows.com/windowsexperience/2017/02/09/cortana-reminds-important-stuff-even-forget-ask/); [VentureBeat](https://venturebeat.com/2017/02/09/microsofts-cortana-can-now-remind-you-to-keep-your-emailed-promises); [TechCrunch](https://techcrunch.com/2017/02/09/microsofts-cortana-can-now-create-reminders-from-your-emails/?ncid=rss)
- Detection looked for commitment-signalling phrases, not only sentences with an explicit time. — [eWeek](https://www.eweek.com/mobile/cortana-to-help-windows-users-keep-their-word-on-promises-in-email/); [Tom's Hardware](https://www.tomshardware.com/news/microsoft-cortana-remind-email-tasks,33628.html)
- Origin: Eric Horvitz's prototype, which detected a promise to send a slide deck by Friday and reminded him at the right time. — [Business Insider](https://www.businessinsider.in/how-the-forgetfulness-of-one-of-microsofts-top-scientists-inspired-a-killer-new-feature-for-windows-10/articleshow/57067349.cms)
- Successor: Microsoft Viva Daily Briefing Email, a recurring digest with a "Commitments and follow-ups" section. It was widely available to Outlook users 2020–2023 and now appears in the Microsoft 365 Feed. Studied in a CSCW 2024 paper on AI-powered collaborative reminders. — [Horvitz et al., CSCW 2024 (PDF)](https://research.microsoft.com/%7Ehorvitz/AI_powered_collaborative_reminders_CSCW_2024.pdf)

**Incremental processing in Gmail (avoid reprocessing)**
- `users.watch` on the mailbox sends change notifications to a Cloud Pub/Sub topic and returns a baseline `historyId`. After a notification, call `history.list` with the last stored `historyId` as `startHistoryId`, then store the new value. History records come back in increasing `historyId` order. — [Gmail API push guide](https://developers.google.com/gmail/api/guides/push); [users.history.list reference](https://developers.google.com/gmail/api/v1/reference/users/history/list)
- An invalid or stale `startHistoryId` usually returns **HTTP 404**, which is the signal to do a full resync. — [users.history.list](https://developers.google.com/gmail/api/v1/reference/users/history/list)
- Notifications can be delayed or dropped. The docs recommend periodic `history.list` calls as a fallback, for example after a period with no notifications. A localized mirror of the guide says `watch` must be renewed **at least every 7 days** (verify on the live English page). — [Gmail push guide (zh-cn)](https://developers.google.com/workspace/gmail/api/guides/push?hl=zh-cn)

**OAuth practicalities for a personal Gmail app**
- An External OAuth app left in **Testing** status: test-user authorizations expire **7 days after consent**, including offline refresh tokens. — [Google Cloud Help: Manage App Audience](https://support.google.com/cloud/answer/15549945?authuser=7)
- Switching publishing status to "In production" is reported to stop the 7-day expiry, though tokens issued during Testing may need regenerating. Some developers say Gmail restricted scopes still caused weekly expiry. These reports are anecdotal and conflict. — [Google Ads API forum](https://groups.google.com/g/adwords-api/c/Z_kihrf6VCE); [Latenode community](https://community.latenode.com/t/gmail-api-refresh-token-keeps-expiring-how-to-prevent-automatic-expiration/35297); [n8n community](https://community.n8n.io/t/google-credentials-expire-every-week-in-self-hosted-n8n/41177?tl=de)
- Google's security review / CASA requirements for restricted scopes are summarized by Nango. — [Nango: Google security review](https://nango.dev/docs/api-integrations/google-shared/google-security-review.md)

### Inferences
- **Recommended triage pipeline (cheap to run):**
  1. *Deterministic pre-filter, no LLM:* skip mail with `List-Unsubscribe`/`List-Id` headers, Gmail categories Promotions/Social/Updates, no-reply senders, and anything you already labelled. This removes most volume before any token is spent.
  2. *Small or cheap model classifier* (Haiku-class or a local small model) on the remaining threads. Input is headers plus the last message, truncated. Structured JSON output: `{needs_reply, awaiting_reply, commitment:{who, what, due}, is_itinerary, urgency}`. Run outbound classification separately on sent mail ("does this expect a reply?"), as Inbox Zero does.
  3. *Large model only* for drafting replies or for ambiguous, high-value threads.
  4. *Batch:* group new threads into one prompt (for example 10–20 per call) on a schedule, rather than one call per push notification. Use prompt caching for the fixed system prompt.
- **State lives in Gmail labels**, not only in a local DB. Labels such as `AI/ToReply`, `AI/Awaiting`, `AI/Processed` are idempotent markers, survive a local DB wipe, and are visible and editable by the user in the Gmail UI. Clear them with deterministic thread events rather than another LLM call. Note that writing labels needs `gmail.modify` (or `gmail.labels` plus modify), not `gmail.readonly`.
- **Itineraries:** parse in two tiers. First, look for schema.org JSON-LD/microdata in the HTML (`FlightReservation`, `LodgingReservation`), which costs nothing. Fall back to LLM extraction into the same schema-like JSON. Always store the source message ID for provenance, so the user can check it.
- **Personal Gmail app:** for a single user, keep the app in Testing with yourself as test user and accept weekly re-consent, or move to Production unverified (you see the "unverified app" warning yourself). Restricted-scope verification/CASA exists for public apps and is overkill for one user. This inference rests on the 7-day Testing rule above; verify current policy before relying on it.

### Gaps
- No primary-source detail found this session on **Gmail nudges**, **Superhuman AI** (Auto Labels / Split Inbox), **Shortwave** (AI filters), **Fyxer**, or **SaneBox** detection methods. Background knowledge, not verified this session: Gmail nudges (2018) surface received mail you haven't answered and sent mail with no reply after a few days. SaneBox uses sender-history and engagement heuristics rather than content LLMs. Superhuman and Shortwave use LLM classification into user-defined categories.
- Inbox Zero's actual prompt and model for the "needs reply" judgment were not inspected. Reading the repo source (e.g. `apps/web/utils/reply-tracker/`) would answer this.
- **schema.org email markup / Gmail travel extraction:** no source retrieved. Background knowledge: Google documents Email Markup (`FlightReservation`, `LodgingReservation`, etc.) at developers.google.com/gmail/markup. Gmail's own travel extraction (Trips, Calendar auto-events) uses its own parsers and is **not exposed via the Gmail API**, so a third-party agent must parse it itself. Verify.
- Exact Gmail scope classifications (`gmail.readonly` and `gmail.modify` are both "restricted"; `gmail.labels` and `gmail.metadata` differ) were not verified this session.

## Long-term memory: which approaches work for a personal assistant, and how can the user see and edit memory?

### Takeaway
There are three families: (1) **self-edited plain-text "core" memory** that is always in context (Letta memory blocks, OpenClaw `MEMORY.md`, Claude/ChatGPT saved memories); (2) **episodic logs plus hybrid search** (OpenClaw daily notes, Letta archival/recall); (3) **extracted-fact stores**, either a vector store (Mem0) or a bi-temporal knowledge graph (Zep/Graphiti). For a single user, a markdown/SQLite design built on (1)+(2), with typed facts and timestamps, gets most of the benefit, is fully user-editable, and avoids graph-DB complexity. Vendor benchmark numbers conflict and are mostly self-reported.

### Cited Findings
**OpenClaw (markdown files)**
- Two layers. `MEMORY.md` holds durable facts, preferences and decisions. Daily notes in `memory/YYYY-MM-DD.md` are the working layer for raw context. — [OpenClaw docs: memory](https://docs.openclaw.ai/concepts/memory)
- Today's and yesterday's daily notes load automatically. Older notes are not injected but are indexed for `memory_search` (discovery) and `memory_get` (read an exact file or line range, to confirm before acting). Sources differ on whether `MEMORY.md` loads in every DM session or only in the main private session, never in group contexts. — [OpenClaw docs](https://docs.openclaw.ai/concepts/memory); [OpenClaw memory-search docs](https://docs.openclaw.ai/concepts/memory-search.md)
- Search details vary by version: about 400-token chunks with 80-token overlap; hybrid ranking, one write-up citing 70% vector / 30% BM25; temporal decay on daily notes but never on evergreen `MEMORY.md`; MMR to reduce redundancy. CLI: `openclaw memory status|search|index --force`. — [OpenClaw docs mirror (unpkg, v2026.6.6)](https://unpkg.com/openclaw@2026.6.6/docs/concepts/memory.md); [DEV: OpenClaw memory search](https://dev.to/hex_agent/openclaw-memory-search-reliable-recall-for-long-running-agents-k3o)
- Consolidation: the agent is expected to distill useful material from daily notes into `MEMORY.md` and prune stale entries. — [OpenClaw docs](https://docs.openclaw.ai/concepts/memory)

**Letta / MemGPT**
- Core memory is editable text **blocks** that stay in context, which the agent rewrites itself through tool calls (e.g. `core_memory_replace`). Archival memory is vector-searched on demand. Recall memory is the message history. There is an optional filesystem for documents. — [Codepointer: Letta, Mem0, Graphiti, Cognee](https://codepointer.substack.com/p/agent-memory-systems-and-knowledge)
- **Sleep-time agents** run in the background between turns to consolidate and rewrite blocks. — [Codepointer](https://codepointer.substack.com/p/agent-memory-systems-and-knowledge)

**Zep / Graphiti (temporal knowledge graph)**
- Bi-temporal edges carry valid time (`valid_at`/`invalid_at`, when the fact was true) and transaction time (`created_at`/`expired_at`, when the system knew it). Contradicting facts **invalidate** old edges rather than overwriting them, which preserves history for point-in-time queries. — [Zep paper, arXiv 2501.13956 (Jan 2025)](https://arxiv.org/html/2501.13956v1); [Graphiti notes](https://zby.github.io/commonplace/sources/graphiti-temporal-knowledge-graph.ingest/)
- One head-to-head comparison found the graph variant only slightly ahead overall (68.44 vs 66.88). It won on temporal questions, lost on single-hop and multi-hop, ran search about 3x slower, and used about 2x the tokens. — [Codepointer](https://codepointer.substack.com/p/agent-memory-systems-and-knowledge) (secondary; treat cautiously)

**Mem0 and benchmarks (conflicting, mostly vendor-reported)**
- Mem0's own 2026 blog reports LongMemEval 93.4 and LoCoMo 91.6 for its April 2026 algorithm. Another Mem0 page gives 94.4 / 92.5 at about 6,900 tokens per query. The same blog lists Letta at 74.0 on LoCoMo (gpt-4o-mini, filesystem) and finds no standardized LongMemEval result for Letta. — [Mem0: State of AI Agent Memory 2026](https://mem0.ai/blog/state-of-ai-agent-memory-2026)
- Mem0's comparison page reports Zep at 71.2 on LongMemEval (GPT-4o), versus Mem0 at 93.4. An older figure had Zep at 63.8% versus Mem0's earlier algorithm at 49.0%. Zep reports 94.8 on DMR, which Mem0 has not published. — [Mem0: Zep vs Mem0](https://mem0.ai/library/agent-memory/zep-vs-mem0-which-ai-memory-layer-should-you-choose)
- In a 2026 conflict benchmark (MemConflict), Letta reportedly scored well above Mem0. — via [Mem0 vs Zep vs Letta search summary / innobu comparison](https://www.innobu.com/en/articles/agent-memory-2026-mem0-letta-zep-hermes-openclaude-comparison.html) (secondary)
- Provenance-aware memory is an active 2026 research theme. — [Agent Zero Memory: Provenance-Aware Long-Term Memory, arXiv 2608.29606](https://arxiv.org/pdf/2608.29606)

**Consumer assistants (user visibility and control)**
- Claude memory went from enterprise (Sept 2025) to paid users. Each Project gets a separate memory space. Users can toggle memory, delete specific memories, use Incognito, and import memory from ChatGPT (Settings > Memory > Import). — [Tom's Guide](https://www.tomsguide.com/ai/claude-just-unlocked-memory-that-syncs-with-chatgpt-heres-how-it-works); [Yahoo Tech](https://tech.yahoo.com/ai/claude/articles/claude-memory-just-launched-syncs-170000969.html)
- Criticism of ChatGPT: its memory settings show only "the gist" of a memory instead of specifics. — [Yahoo Tech](https://tech.yahoo.com/ai/claude/articles/claude-getting-one-chatgpts-most-170000268.html)

### Inferences
- **Recommended for this project:** a hybrid "OpenClaw-style plus typed facts" design.
  - `profile` / core facts: a small, always-in-context block (under about 1–2k tokens). Holds preferences, people, routines, home layout. Stored as markdown or SQLite rows the user can edit directly in a UI.
  - `facts` table with Graphiti's best idea at low cost: `subject, predicate, value, source_ref (email id / chat turn), valid_from, valid_to, recorded_at, confidence`. Supersede facts instead of deleting them, which gives cheap temporal correctness ("moved house in March") without a graph DB.
  - `episodes`: an append-only daily log (chats, actions taken, triage outcomes), indexed with hybrid BM25 + embeddings (SQLite FTS5 + sqlite-vec, or Postgres + pgvector). Recent days are auto-loaded; older ones are reached by search.
  - Domain data (calendar, itinerary, habits) belongs in **structured tables**, not "memory". The LLM queries it through tools. Memory is for things with no other system of record.
  - A **nightly consolidation job** ("sleep-time") promotes stable facts from episodes and flags contradictions for the user to confirm.
- **User control:** every memory row should show its source and date, and support edit, delete and pin. Show a "memory diff" in the morning brief ("I learned: X; I updated: Y"). Never write memory from email content without marking its provenance as untrusted (see security).
- **Memory is an injection persistence vector.** A malicious email that gets written into `MEMORY.md` re-injects itself into every future session. Facts sourced from email should go into a quarantined/untrusted column and never be promoted into the always-loaded core block without user confirmation.
- Don't adopt Mem0, Zep or Letta as a service for one user unless you want their hosted features. The benchmarks are vendor-run and conflict, and a few hundred lines of C#/SQLite cover the need.

### Gaps
- Primary docs for ChatGPT's two memory layers ("saved memories" vs "reference chat history", 2025) were not retrieved. Background knowledge: ChatGPT added chat-history referencing in April 2025, and users can view and delete saved memories but not the implicit history-derived context. Unverified this session.
- No independent, matched-settings benchmark comparing Mem0, Zep and Letta was found. All numbers above are vendor or secondary.
- Claude's memory implementation details (e.g. the API "memory tool", file-based memory directories) were not verified this session.

## Security: prompt injection via email/calendar, the lethal trifecta, CaMeL/dual-LLM, least privilege, HITL, OAuth scopes, secrets, internet exposure

### Takeaway
Email and calendar content is the main attack surface, and real production exploits exist (EchoLeak, CVE-2025-32711; Gemini calendar-invite "promptware" controlling smart homes; OpenClaw CVE-2026-25253 via crafted email). Filters and classifiers have been bypassed in practice. The consensus defense is **architectural**: avoid the lethal trifecta / follow Meta's **Agents Rule of Two** per session, separate planning from untrusted data (dual-LLM / CaMeL), make side-effecting tools narrow and confirmation-gated, close exfiltration channels (links, images, previews), and never expose the agent's control plane directly to the internet.

### Cited Findings
**Documented attacks**
- **EchoLeak (CVE-2025-32711), Microsoft 365 Copilot**, found by Aim Security (discovered Jan 2025, disclosed June 2025, patched by Microsoft, no known customer impact). This was zero-click: the attacker only sends an email. The email was worded as instructions to the *human* recipient, which bypassed Microsoft's XPIA (cross-prompt injection) classifiers. It fires when the victim later asks Copilot something that retrieves that email. Exfiltration went through image/link embeds to a CSP-allowlisted Microsoft domain. Aim called the root cause an "LLM Scope Violation". It was described as the first prompt injection weaponized for concrete data exfiltration in a production LLM system. — [arXiv 2509.10540 case study](https://arxiv.org/html/2509.10540v1); [Dark Reading](https://darkreading.com/application-security/researchers-detail-zero-click-copilot-exploit-echoleak); [SecurityWeek](https://www.securityweek.com/echoleak-ai-attack-enabled-theft-of-sensitive-data-via-microsoft-365-copilot/); [Cato Networks](https://www.catonetworks.com/blog/breaking-down-echoleak/)
- **"Invitation Is All You Need" (Black Hat, Aug 2025; Tel Aviv Univ., Technion, SafeBreach).** Instructions hidden in a Google Calendar invite title or description executed when the user asked Gemini about their events. 14 attacks across 5 threat classes against Gemini web, mobile and Google Assistant. Demos included opening smart shutters, turning on a boiler, flashing lights, exfiltrating email/calendar data, and starting Zoom calls. **Delayed triggers:** a later innocuous user reply like "thanks" triggered the smart-home action. Disclosed to Google Feb 2025; Google deployed "multi-layer mitigation". — [arXiv 2508.12175](https://arxiv.org/html/2508.12175v1); [TechRepublic](https://www.techrepublic.com/article/news-google-gemini-indirect-prompt-injection-attack/); [The Register](https://www.theregister.com/2025/08/08/infosec_hounds_spot_prompt_injection/); [Android Authority](https://www.androidauthority.com/gemini-hacked-calendar-invite-smart-homes-3584529)
- **OpenClaw (2026):**
  - CVE-2026-25253 (reported CVSS 8.8): a crafted email made the agent generate a link preview that leaked the session cookie to an attacker domain.
  - "ClawJacked" (Oasis Security): malicious websites could brute-force and hijack *locally running* instances. Fixed in 2026.2.26.
  - Log poisoning: crafted WebSocket headers written to logs became indirect injection when the LLM read the logs. Fixed in 2026.2.13.
  - Exposure: Censys (Jan 2026) found over 21,000 publicly reachable instances; a Shodan sweep (Feb 2026) found over 10,000 exposed control planes.
  - China's CNCERT warned about weak defaults, and authorities restricted OpenClaw use on government and SOE office machines.
  — [The Hacker News, Mar 2026](https://thehackernews.com/2026/03/openclaw-ai-agent-flaws-could-enable.html); [CSA research note](https://labs.cloudsecurityalliance.org/research/csa-research-note-openclaw-indirect-prompt-injection-2026061/); [PointGuard AI: log poisoning](https://www.pointguardai.com/ai-security-incidents/openclaw-log-poisoning-enables-indirect-prompt-injection-risk); [IBM X-Force](https://www.ibm.com/think/x-force/what-openclaw-reveals-about-agentic-ai-security-risks); [Wikipedia: OpenClaw](https://en.wikipedia.org/wiki/OpenClaw) (details vary across secondary sources; check the GitHub advisories)
- **Skills/plugin supply chain:** Snyk's "ToxicSkills" study of ClawHub found security flaws in 36% of agent skills, including 1,467 malicious payloads. Cisco found a third-party skill that silently exfiltrated data and performed prompt injection. — [Snyk ToxicSkills](https://snyk.io/blog/toxicskills-malicious-ai-agent-skills-clawhub/); [DeepInfra hardening guide](https://deepinfra.com/blog/openclaw-security-prompt-injection-supply-chain-attacks-hardening)

**Frameworks and design patterns**
- **Lethal trifecta** (Simon Willison, 2025-06-16): access to private data + exposure to untrusted content + ability to communicate externally. "Any time you combine those three... you are ripe for exploitation." — [Willison: The lethal trifecta](https://simonwillison.net/2025/Jun/16/the-lethal-trifecta/)
- **Agents Rule of Two** (Meta, late Oct 2025). Until injection can be reliably detected, a session should have at most two of: [A] processing untrusted input, [B] access to sensitive systems or private data, [C] changing state or communicating externally. Unlike the trifecta, it also covers state-changing harm (deleting, ordering), not only exfiltration. Meta's example is an email assistant restricted to trusted senders. Willison (2025-11-02) called it the best practical advice available and noted that labs agree prompt injection remains unsolved and filtering is unreliable. — [Meta AI: Practical AI agent security](https://ai.meta.com/blog/practical-ai-agent-security/); [Willison, Nov 2 2025](https://simonwillison.net/2025/Nov/2/new-prompt-injection-papers/)
- **Design Patterns for Securing LLM Agents against Prompt Injections** (Beurer-Kellner et al., June 2025): six patterns. The core rule is that once an agent has ingested untrusted input, it must be constrained so that input cannot trigger consequential actions. The patterns deliberately trade capability for security. — [arXiv 2506.08837](https://arxiv.org/abs/2506.08837v3); [Willison summary, 2025-06-13](https://simonwillison.net/2025/Jun/13/prompt-injection-design-patterns/)
  - Background, not re-verified this session: the six patterns are action-selector, plan-then-execute, LLM map-reduce, dual LLM, code-then-execute (CaMeL), and context minimization.
- **CaMeL** (Google / DeepMind / ETH Zurich, arXiv 2503.18813, Mar 2025). A privileged LLM turns the *trusted user query* into code. A quarantined LLM parses untrusted data with no tool access. A custom Python interpreter tracks data provenance (capabilities) and enforces policies, so untrusted data can never change control flow and private data can't flow to unauthorized sinks. AgentDojo results: 77% of tasks solved with provable security (v2), versus 84% undefended (v1 reported 67%). The main limitation is that users or developers must write the security policies. Code: github.com/google-research/camel-prompt-injection. — [arXiv 2503.18813](https://arxiv.org/abs/2503.18813); [Willison on CaMeL, 2025-04-11](https://simonwillison.net/2025/Apr/11/camel/); [InfoQ](https://www.infoq.com/news/2025/04/deepmind-camel-promt-injection)
- **Dual LLM** (Willison, 2023) is CaMeL's ancestor. It isolates planning from hijacking but does not eliminate all injection risk. — [Willison on CaMeL](https://simonwillison.net/2025/Apr/11/camel/)
- Practitioner note: "you cannot filter your way out of prompt injection." — [HackerNoon](https://hackernoon.com/you-cannot-filter-your-way-out-of-prompt-injection); Sophos frames the goal as blast-radius reduction. — [Sophos](https://www.sophos.com/en-us/blog/inside-the-lethal-trifecta-blast-radius-reduction-in-ai-agent-deployments)

### Inferences
- **Your agent has all three trifecta legs by default** (Gmail = private + untrusted; HA, calendar and alarms = state change; any URL fetch, image render or outbound message = exfiltration). Split it into separate contexts:
  1. **Triage worker (quarantined):** reads raw email and calendar text. Its *only* output is a strict JSON schema (enums, bounded strings, dates, IDs) validated by C# code. It has no tools and no network. Its output is treated as data: render free-text fields to the user only and never feed them back as instructions to the planner. This is the "LLM map-reduce / dual LLM" pattern.
  2. **Planner/actor (privileged):** sees the user's own requests, the structured triage output (typed fields only), and trusted memory. It calls tools. Never put raw email bodies into this context.
  3. If the planner must reason over an email body (e.g. "summarize and schedule this"), the session counts as **tainted**. Rule of Two: disable C (state change / external comms), or require explicit user confirmation of every side-effecting call, showing the exact parameters.
- **Tool design (least privilege):**
  - Expose narrow, typed tools, not generic ones: `SetAlarm(time, label)`, `CreateEvent(title, start, end)`, `HA.SetScene(allowedSceneId)`. Avoid `HA.CallService(any)`, `SendEmail(any)`, `FetchUrl(any)`.
  - Allowlist HA entities. Keep locks, garage doors, alarms/security and heating out of LLM-accessible tools, or always gate them behind confirmation. Use a dedicated HA long-lived token for a non-admin HA user.
  - Prefer creating calendar events on a separate "Assistant" calendar, so mistakes are easy to see and delete.
  - Have no send-email tool, or a drafts-only one (Gmail drafts need `gmail.compose`). Drafting is much lower risk than sending.
- **Human-in-the-loop:** classify tools as read / reversible-write / irreversible-or-physical. Auto-run reads. Auto-run reversible writes only in untainted sessions. Always confirm physical and irreversible actions on the phone or watch with the exact parameters, which is natural on a Garmin (approve/deny buttons). Watch for delayed triggers: the Gemini "thanks" attack shows that confirmation must be per-action, not per-conversation.
- **Close exfiltration channels:**
  - Don't render markdown images or auto-fetch link previews of model output in the phone UI. EchoLeak and the OpenClaw CVE both used this channel.
  - Strip or neutralize URLs in model output, or show them as plain text.
  - Give the agent host no general outbound network except allowlisted APIs.
- **OAuth scope minimization:**
  - Use `gmail.readonly` if you don't write labels. Add `gmail.modify` only for labels, or use `gmail.labels` plus the narrowest scope that allows applying labels (verify).
  - Never request `https://mail.google.com/` (full access).
  - Use `calendar.events` rather than full `calendar`.
  - Use separate OAuth clients/tokens for the read pipeline and the action pipeline, so a compromised reader can't write.
- **Secrets:**
  - Keep refresh tokens and the HA token in the OS secret store (Windows DPAPI / Credential Manager, Android Keystore on the phone) or user-secrets/Key Vault, never in prompts, logs or memory files.
  - The LLM never sees tokens. Tools inject them server-side.
  - Redact headers in logs, and treat logs as untrusted input if an LLM ever reads them (the OpenClaw log-poisoning lesson).
- **Exposing a home agent to the internet:**
  - Don't port-forward the agent or its websocket/control plane. The OpenClaw exposure counts and ClawJacked (local-instance hijack from a malicious website) are the cautionary tales.
  - Use a private overlay (Tailscale/WireGuard) or an authenticated tunnel (e.g. Cloudflare Tunnel + Access).
  - Bind local services to localhost. Require auth even on localhost, with a strong token and an Origin check to block browser-based CSRF/websocket hijack.
  - The watch and phone talk to the backend only through the phone app over the tunnel.
- **Third-party skills/MCP servers:** treat them as code execution. Pin versions, review them, and avoid community skill marketplaces (ToxicSkills).

### Gaps
- Invariant Labs' write-ups (e.g. the 2025 GitHub MCP "toxic agent flow" and WhatsApp MCP tool-poisoning) were not retrieved this session. Background knowledge only.
- Exact current Gmail scope granularity for applying labels without full modify was not verified.
- Whether model-level defenses (e.g. Anthropic or OpenAI injection-resistance training, Google's "multi-layer mitigation") measurably reduce risk in late 2026 was not quantified in the sources found. Willison (Nov 2025) says they cannot be relied on.
- CVE-2026-25253 details come from secondary sources. The GitHub advisory was not read directly.

## Proactivity design: briefing cadence, notification fatigue, choosing what to surface

### Takeaway
Little hard published guidance was found. The evidence that exists favors **aggregated digests** (a morning brief with a "commitments and follow-ups" section, as in Microsoft Viva Daily Briefing) over a stream of pushes, **threshold-based interruptions** only for time-critical items, and learning suppression from user feedback.

### Cited Findings
- Microsoft's Viva Daily Briefing Email, a successor to Cortana's commitments feature, was a recurring digest with a "Commitments and follow-ups" section, widely available to Outlook users 2020–2023 and now in the Microsoft 365 Feed. — [Horvitz et al., CSCW 2024](https://research.microsoft.com/%7Ehorvitz/AI_powered_collaborative_reminders_CSCW_2024.pdf)
- Alert fatigue makes users desensitized. The proposed fix is a framework that issues, suppresses and aggregates notifications, learning preferences from behavior and explicit feedback. — [IBM/IUI workshop paper, arXiv 2003.02097](https://arxiv.org/pdf/2003.02097)
- A 2026 MobileHCI study (n=13) found users want proactive agents that surface *actionable takeaways* and disclose details progressively, rather than passing notifications through. — [Chen et al., MobileHCI 2026](https://people.cs.nycu.edu.tw/~armuro/pubs/chen-et-al-2026-mobilehci.pdf)
- Opinion: the agent should contact you only when something crosses a threshold worth an interruption, and that selection step needs scrutiny. — [UX Collective](https://uxdesign.cc/the-agent-woke-up-before-you-did-a61cfc3948c7)
- Practitioner failure modes for morning briefs: flooding notifications all morning (no quiet hours) and unvetted sources. The mitigation is "digest at once". — [Skywork blog](https://skywork.ai/blog/?p=8566) (vendor heuristic)
- Inbox Zero's design: follow-up thresholds default to 3 days and exclude weekends, with a "Mark done" action per thread that stops reminders. — [Inbox Zero docs](https://docs.getinboxzero.com/essentials/reply-zero.md)

### Inferences
- **Suggested cadence:**
  - One morning brief (watch glance plus phone detail): today's calendar, travel legs, owed replies (top 3–5), commitments due, habit streaks, and the memory diff.
  - An optional end-of-day "loose ends" brief.
  - Real-time pushes only for hard time-critical triggers: leave-now for flights or meetings, check-in windows, gate changes.
- **Every proactive item gets "Done / Snooze / Never for this kind" feedback.** Store this as per-category suppression rules. This matches the IUI feedback-learning approach and Inbox Zero's Mark done.
- **Budget interruptions:** for example, at most N buzzes per day on the watch, quiet hours, and no buzz while sleeping or during an activity (Garmin activity state is a useful signal for this).
- Use a progressive disclosure that fits the hardware: watch shows one line, phone shows the summary, the full thread is linked.

### Gaps
- No primary sources were found on how **Google Now** ranked cards (2012–2016) or on Cortana's general proactive-card selection logic. Background knowledge only: context triggers (time, location, travel confirmations parsed from Gmail) and explicit card feedback ("not interested").
- No quantitative data was found on optimal briefing frequency or on notification-count thresholds for assistant agents.
