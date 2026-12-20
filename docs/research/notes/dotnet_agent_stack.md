# .NET (C#) building blocks for an always-on personal assistant agent (state as of Nov 2026)

Scope: agent service on a home server that talks to Gmail, Google Calendar, Home Assistant and a phone/watch app, runs scheduled/proactive jobs, keeps long-term memory, and uses Ollama or cloud LLMs. Target .NET 10. Research date: 2026-11-23.

## 1. Agent frameworks: Microsoft Agent Framework (MAF), Semantic Kernel, Microsoft.Extensions.AI (MEAI), and LLM providers

### Takeaway
The stack has settled. Microsoft.Extensions.AI (`IChatClient` and its middleware pipeline, v11.0.1) is the low-level abstraction. Microsoft Agent Framework (`Microsoft.Agents.AI`, GA since April 2026, now v1.28.0) sits on top of it and replaces Semantic Kernel, which is in maintenance mode. Every relevant provider ships an `IChatClient`: OllamaSharp, OpenAI, the official `Anthropic` SDK, and `Google.GenAI` for Gemini. For a single developer, the simplest robust path is plain MEAI with `UseFunctionInvocation()` plus your own loop and persistence. Add MAF's `ChatClientAgent`/`AgentSession` when you want sessions, context providers (memory), middleware and workflows without writing them yourself. Skip Semantic Kernel for new code.

### Cited Findings
**Microsoft Agent Framework: status and versions**
- MAF 1.0 reached GA on 2026-04-03 for .NET and Python together. The release candidate came on 2026-02-19. — [Visual Studio Magazine](https://visualstudiomagazine.com/articles/2026/04/06/microsoft-ships-production-ready-agent-framework-1-0-for-net-and-python.aspx); [SK devblog RC/migration post](https://devblogs.microsoft.com/semantic-kernel/migrate-your-semantic-kernel-and-autogen-projects-to-microsoft-agent-framework-release-candidate/)
- The stable 1.0 surface covers the single-agent abstraction, service connectors, middleware hooks, agent memory and context providers, graph-based workflows, and multi-agent orchestration (sequential, concurrent, handoff, group chat, Magentic-One). — [Visual Studio Magazine](https://visualstudiomagazine.com/articles/2026/04/06/microsoft-ships-production-ready-agent-framework-1-0-for-net-and-python.aspx)
- `Microsoft.Agents.AI` latest stable is **1.28.0** (2026-11-06). Releases ship roughly weekly: 1.19.0 on 2026-08-22, 1.20 on 08-31, then 1.21 through 1.27 through October. Targets: net8.0, net9.0, net10.0, netstandard2.0, net472. Depends on `Microsoft.Extensions.AI` >= 10.11.0 and `Microsoft.Agents.AI.Abstractions` >= 1.28.0. — [NuGet: Microsoft.Agents.AI](https://www.nuget.org/packages/Microsoft.Agents.AI)
- A secondary source says some 1.x .NET releases (for example 1.19.0) were marked breaking on the releases page, so pin versions. I could not verify this against the primary releases page. — [WebSearch summary of secondary sources incl. atlan.com](https://atlan.com/know/ai-agent/microsoft/agent-framework/)
- MAF has four areas: Agents (LLM plus tools plus MCP, with providers incl. Foundry, Anthropic, Azure OpenAI, OpenAI and Ollama), **Harness Agent** (an opinionated agent for long multi-step tasks: planning/todos, context compaction, file access and memory, "don't-ask-again" tool approval, observability), Workflows (functional and graph-based), and Integrations. The building blocks are model clients, `AgentSession` for state, context providers for memory, middleware, and MCP clients. — [Learn: Agent Framework overview (updated 2026-10-28)](https://learn.microsoft.com/en-us/agent-framework/overview/)
- Microsoft's own guidance: "If you can write a function to handle the task, do that instead of using an AI agent." Use an agent for open-ended or conversational work and a workflow for well-defined steps. — [Learn: overview](https://learn.microsoft.com/en-us/agent-framework/overview/)
- Any `IChatClient` implementation can back a `ChatClientAgent`. Per the provider matrix, Ollama supports function tools and structured output but not hosted MCP, code interpreter or background responses. Anthropic supports function tools, structured output, code interpreter and MCP tools. Gemini supports function tools, structured output and MCP. — [Learn: Model providers](https://learn.microsoft.com/en-us/agent-framework/integrations/by-component/model-providers/)
- With Anthropic and OpenAI Chat Completions there is no service-managed history, so you use an in-memory or custom `ChatHistoryProvider`. OpenAI Responses supports both. — [Learn: Model providers](https://learn.microsoft.com/en-us/agent-framework/integrations/by-component/model-providers/)

**Sessions and state (C#)**
- `AgentSession` is an abstract state container with a `StateBag`. Usage: `var session = await agent.CreateSessionAsync(); await agent.RunAsync("My name is Alice.", session);`. You persist it with `agent.SerializeSession(session)` and `agent.DeserializeSessionAsync(serialized)`. — [Learn: Session](https://learn.microsoft.com/en-us/agent-framework/concepts/agents/conversations/session)
- `HarnessAgent` (`chatClient.AsHarnessAgent()`) defaults to `InMemoryChatHistoryProvider`, which you can replace via `HarnessAgentOptions.ChatHistoryProvider`. It persists history after each model call inside a tool loop. — [Learn: Session](https://learn.microsoft.com/en-us/agent-framework/concepts/agents/conversations/session)
- Sessions are agent- and provider-specific: "Reusing a session with a different agent configuration or provider can lead to invalid context." This matters if you switch between Ollama and cloud models mid-conversation. — [Learn: Session](https://learn.microsoft.com/en-us/agent-framework/concepts/agents/conversations/session)

**Hosting (MAF)**
- `Microsoft.Agents.AI.Hosting` (**.NET hosting packages are still prerelease**) adds `builder.AddAIAgent("name", ...)`, `AddWorkflow`, and `AgentSessionStore`. Protocol packages include `Microsoft.Agents.AI.Hosting.OpenAI` (`app.MapOpenAIResponses(hostedAgent)` gives an OpenAI-compatible Responses endpoint), `Microsoft.Agents.AI.Hosting.A2A.AspNetCore` and AG-UI. — [Learn: Self-hosting](https://learn.microsoft.com/en-us/agent-framework/hosting/self-hosting/)
- "MAF doesn't include a general-purpose durable session store." You implement `AgentSessionStore` (Save/Get/DeleteSessionAsync) yourself. `InMemoryAgentSessionStore` loses everything on restart. For claims-based isolation use `Microsoft.Agents.AI.Hosting.AspNetCore` with `UseClaimsBasedAgentIsolation()`. — [Learn: Self-hosting](https://learn.microsoft.com/en-us/agent-framework/hosting/self-hosting/)
- A separate "Durable Extension" exists for durable or long-running orchestration. I did not read its page. — [Learn: Self-hosting](https://learn.microsoft.com/en-us/agent-framework/hosting/self-hosting/)

**Semantic Kernel status**
- MAF is the "direct successor" of Semantic Kernel and AutoGen, built by the same teams. Migration guides exist (Kernel-dependent agents become `AIAgent`, `Invoke*` becomes `Run*`). — [Learn: overview](https://learn.microsoft.com/en-us/agent-framework/overview/); [Learn: migration from SK](https://learn.microsoft.com/agent-framework/migration-guide/from-semantic-kernel)
- SK and AutoGen are in maintenance mode: bug fixes, security patches and stability updates, but no new feature investment. Microsoft says it is fine to use SK for existing projects. — [VentureBeat](https://venturebeat.com/orchestration/microsoft-retires-autogen-and-debuts-agent-framework-to-unify-and-govern); [SK devblog](https://devblogs.microsoft.com/semantic-kernel/semantic-kernel-and-microsoft-agent-framework/)
- One third-party page says SK security patches continue "through at least April 2027". I could not confirm this in Microsoft text. — [atlan.com](https://atlan.com/know/ai-agent/microsoft/semantic-kernel/)

**Microsoft.Extensions.AI**
- `Microsoft.Extensions.AI` latest stable is **11.0.1** (2026-11-21). 11.0.0 shipped 2026-11-10 and the 10.x line continues (10.11.1 on 2026-11-20). It adds "automatic function tool invocation, telemetry, and caching" through DI and middleware, plus `UseOpenTelemetry`. Targets net8, netstandard2.0, net462, compatible with net9, net10 and net11. — [NuGet: Microsoft.Extensions.AI](https://www.nuget.org/packages/Microsoft.Extensions.AI)

**Provider packages**
- **Ollama**: the docs install `OllamaSharp` plus `Microsoft.Agents.AI`. The env config is `OLLAMA_ENDPOINT=http://localhost:11434`. The tool-capable models suggested are `llama3.2` and `qwen3:4b`; "Not all models support function calling". Tool approval works through the framework's function-invoking client, and local MCP tools work with any chat client. — [Learn: Ollama provider](https://learn.microsoft.com/en-us/agent-framework/integrations/by-component/model-providers/ollama)
- **Anthropic (official)**: since v10+, the NuGet package `Anthropic` is the official Anthropic C# SDK (netstandard2.0+). It implements MEAI `IChatClient` (`client.AsIChatClient(model)` and `.AsBuilder().UseFunctionInvocation()`). The docs say MCP C# SDK tools can be passed directly. `Anthropic.SDK` (tghamm) and `tryAGI.Anthropic` are unofficial community packages. — [Claude Platform Docs: C# SDK](https://platform.claude.com/docs/en/api/sdks/csharp); [NuGet: Anthropic 12.26.0](https://www.nuget.org/packages/Anthropic/)
- MAF bridge packages: `Microsoft.Agents.AI.Anthropic` (with `Anthropic` or `Anthropic.Foundry`) and `Microsoft.Agents.AI.OpenAI` (with `OpenAI`). — [Learn: Model providers](https://learn.microsoft.com/en-us/agent-framework/integrations/by-component/model-providers/)
- **Gemini**: the official `Google.GenAI` client or the community `Mscc.GenerativeAI.Microsoft` `IChatClient`. In C#, function tools, tool approval and local MCP tools work. Hosted code interpreter, file search, web search and hosted MCP are not available from C#. — [Learn: Google Gemini provider](https://learn.microsoft.com/en-us/agent-framework/integrations/by-component/model-providers/google-gemini)

### Inferences
- **Recommendation for a single developer.** Build on `IChatClient` (MEAI) as the seam and keep a "model router" that picks Ollama for cheap or private tasks (triage, summarising email) and Claude or GPT for complex planning. Wrap the chosen client with `ChatClientAgent` from `Microsoft.Agents.AI` (stable) to get sessions and context providers. Avoid the prerelease hosting packages unless you want the OpenAI-compatible endpoint, which is handy for testing from Open WebUI and similar tools. A minimal pipeline sketch, not copied from docs, so verify the API names:
  ```csharp
  IChatClient cloud = new AnthropicClient().AsIChatClient("claude-...");
  IChatClient local = new OllamaApiClient(new Uri("http://ollama:11434"), "qwen3:8b");
  IChatClient pipeline = cloud.AsBuilder().UseFunctionInvocation().UseOpenTelemetry().Build();
  AIAgent agent = pipeline.AsAIAgent(instructions: "...", tools: [AIFunctionFactory.Create(GetCalendar), ..mcpTools]);
  ```
- MAF releases roughly weekly and MEAI just moved to a new major (11.x), so expect version-churn maintenance. Pin package versions and upgrade deliberately, perhaps monthly.
- Small local models are the weak link for tool calling. Plan to run safety-critical actions (sending email, unlocking doors) through approval middleware or a confirm-on-phone step, whichever model is used.

### Gaps
- I did not open the GitHub releases page for microsoft/agent-framework (the URL returned 404), so I could not verify breaking-change notes per 1.x version.
- I did not check whether `Microsoft.Agents.AI.Anthropic` is stable or preview, or whether OllamaSharp's current version is aligned with MEAI 11.
- I did not read the Durable Extension or the context-provider (memory) pages in detail.

## 2. MCP in .NET: the official ModelContextProtocol C# SDK, consuming HA and Google MCP servers, exposing your own tools

### Takeaway
The official C# SDK is mature. It reached 1.0 on 2026-03-05 and **v2.0.0** on 2026-07-28, which aligns with MCP spec 2026-07-28. The latest is v2.4.0 (2026-11-07). Its client tools plug straight into `IChatClient`, MAF and the Anthropic SDK. Home Assistant has an official `mcp_server` integration at `/api/mcp` with OAuth 2.0 + PKCE. Google now offers official remote Workspace MCP servers, and there is also a popular community `workspace-mcp`. Hosting your own tools as an MCP server through `ModelContextProtocol.AspNetCore` lets Claude Desktop and Claude Code reuse them.

### Cited Findings
- MCP C# SDK 1.0 shipped 2026-03-05 with full support for spec 2025-11-25. — [.NET Blog: release v1.0 of the official MCP C# SDK](https://devblogs.microsoft.com/dotnet/release-v10-of-the-official-mcp-csharp-sdk/); [InfoWorld](https://www.infoworld.com/article/4141959/mcp-c-sharp-sdk-1-0-arrives-with-improved-authorization-server-discovery.html)
- Release timeline from GitHub releases:
  - **v2.0.0 (2026-07-28)**: "stable alignment with the MCP 2026-07-28 specification". Breaking changes: stateless HTTP by default; Roots, Sampling and Logging deprecated; Tasks moved to `ModelContextProtocol.Extensions.Tasks`; stricter OAuth issuer and PKCE S256 validation; `inputSchema` required on `Tool`.
  - **v2.1.0** (08-05): opt-in `subscriptions/listen`.
  - **v2.2.0** (08-13): `HttpServerSessionMode`, hybrid stateful/stateless, down-level support for 2025-11-25 clients.
  - **v2.3.0** (10-20): breaking, `McpClient.ServerInfo` nullable; `TimeProvider` exposed.
  - **v2.3.1** (11-03): security fix for authenticated stateful sessions.
  - **v2.4.0** (11-07): experimental `ModelContextProtocol.Extensions.Skills`, OAuth hardening.
  - [GitHub releases: modelcontextprotocol/csharp-sdk](https://github.com/modelcontextprotocol/csharp-sdk/releases)
- Packages:
  - `ModelContextProtocol.Core`: client or low-level server, minimal dependencies.
  - `ModelContextProtocol`: main package with hosting and DI.
  - `ModelContextProtocol.AspNetCore`: HTTP servers.
  - `ModelContextProtocol.Extensions.Apps`, `.Skills`, `.Tasks`.
  - [GitHub: csharp-sdk README](https://github.com/modelcontextprotocol/csharp-sdk)
- Support policy: patch releases go only to the latest MAJOR.MINOR. — [SDK versioning docs](https://csharp.sdk.modelcontextprotocol.io/versioning.html)
- Anthropic's C# docs say MCP C# SDK tools can be used directly with `AnthropicClient` through `IChatClient`. — [Claude Platform Docs: C# SDK](https://platform.claude.com/docs/en/api/sdks/csharp)
- MAF supports "local MCP tools", which run in your process and work with any chat client, including Ollama and Gemini from C#. — [Learn: Ollama provider](https://learn.microsoft.com/en-us/agent-framework/integrations/by-component/model-providers/ollama); [Learn: Gemini provider](https://learn.microsoft.com/en-us/agent-framework/integrations/by-component/model-providers/google-gemini)
- **Home Assistant `mcp_server` integration (official):**
  - Endpoint is `/api/mcp`. Per-set URLs exist, for example `/api/mcp/assist`, which is Device control only.
  - Authentication is OAuth 2.0 with PKCE and OAuth Client ID Metadata Documents, with no client secret.
  - Supports tools, prompts (one default prompt) and resources (only `homeassistant://assist/context-snapshot` with Device control). No sampling or notifications.
  - The "Device control" set only accesses entities exposed to Assist. The "Home Assistant" set can access everything and requires an admin account.
  - The page does not name the transport (Streamable HTTP or SSE).
  - [home-assistant.io: Model Context Protocol Server](https://www.home-assistant.io/integrations/mcp_server)
- HA also has the reverse, an `mcp` client integration that lets HA consume external MCP servers (tools only). — [home-assistant.io: MCP Client](https://home-assistant.io/integrations/mcp)
- `homeassistant-ai/ha-mcp` is a popular **unofficial** HA MCP server, installed via HACS or as an add-on. — [GitHub: ha-mcp](https://github.com/homeassistant-ai/ha-mcp)
- Google offers official remote MCP servers for Google Workspace, one per product. You enable the APIs in a Cloud project. Connecting from Claude.ai or Desktop requires a Pro, Max, Team or Enterprise plan. — [Google Developers: Configure the Google Workspace MCP servers](https://developers.google.com/workspace/guides/configure-mcp-servers)
- The community `workspace-mcp` (taylorwilsdon, Python) covers 12 services including Gmail, Calendar, Drive, Tasks and Contacts, with OAuth 2.1 remote mode. — [GitHub: google_workspace_mcp](https://github.com/taylorwilsdon/google_workspace_mcp); [PyPI: workspace-mcp](https://pypi.org/project/workspace-mcp/)
- A third-party claim says the official Google remote servers allow drafts only, not sending. This is unconfirmed. — (from search snippet; not verified against Google docs)

### Inferences
- **Pattern sketch** (from prior SDK knowledge, not re-verified against v2 docs this session; check v2 API names):
  ```csharp
  // Client: consume HA's MCP server
  await using var ha = await McpClient.CreateAsync(new HttpClientTransport(new() { Endpoint = new("https://ha.local/api/mcp"), /* OAuth options */ }));
  IList<McpClientTool> haTools = await ha.ListToolsAsync();   // McpClientTool derives from AIFunction -> pass into ChatOptions.Tools / agent tools

  // Server: expose the agent's own tools to Claude Desktop/Code
  builder.Services.AddMcpServer().WithHttpTransport().WithToolsFromAssembly();
  app.MapMcp("/mcp");
  [McpServerToolType] public static class AssistantTools { [McpServerTool, Description("Add a reminder")] public static string AddReminder(string text, DateTimeOffset when) => ...; }
  ```
- **HA access.** Consuming HA's MCP is the fastest way to get device control into the agent, because the tools come pre-scoped to Assist-exposed entities, which is a natural safety boundary. HA's OAuth+PKCE flow is designed for interactive clients, so a headless service may find the HA REST/WebSocket API with a long-lived access token simpler. That last point is an inference: the HA MCP page does not mention long-lived tokens.
- **Gmail and Calendar.** Calling Google APIs directly from C# (see section 3) gives more control and avoids adding a Python sidecar. Use Google's or the community MCP servers mainly when you want the same tools inside Claude Desktop.
- **Expose your own tools.** Making the agent's tools (memory, reminders, watch notifications) an MCP server in the same ASP.NET Core process is cheap, at roughly tens of lines. It lets Claude Code or Desktop act on the same memory and devices. Secure it behind Tailscale or OAuth, since 2.x tightened OAuth validation.
- The v2.0 breaking changes and v2.3.1's security fix both landed within about four months of 1.0, so budget for SDK upgrades.

### Gaps
- I could not retrieve verbatim v2 getting-started code. The docs site returned redirect pages. Verify `McpClient.CreateAsync` and `HttpClientTransport` names in v2.
- The HA transport type and whether HA's MCP accepts long-lived tokens are unconfirmed.
- I did not confirm the current list of Google's official Workspace MCP servers (Gmail and Calendar included?) or whether send is supported.

## 3. Gmail and Google Calendar from .NET: OAuth, push vs polling, scopes, verification rules

### Takeaway
Use `Google.Apis.Gmail.v1` and `Google.Apis.Calendar.v3` with an installed-app or desktop OAuth client and a persisted refresh token. The big change is a **"Personal" app audience mode**. It skips verification, the 100-user cap and the 7-day test-token expiry, but only the creating Google account can authorize, and the choice is one-way. Without it, a "Testing" app with Gmail scopes loses its refresh token every 7 days. Gmail push uses a Pub/Sub topic plus `users.watch` (renewed at least every 7 days, daily recommended) plus `history.list`. A home server can use a *pull* subscription, which needs no public endpoint.

### Cited Findings
- **Testing status:**
  - Up to 100 test users.
  - "Authorizations by a test user will expire seven days from the time of consent", and offline-access refresh tokens expire too.
  - The exception is basic identity scopes only (email, profile, openid).
  - [Google Cloud Help: Manage App Audience](https://support.google.com/cloud/answer/15549945)
- **In production (unverified):** anyone can authorize. Users see the "unverified app" screen when the app requests sensitive or restricted scopes without verification. There is a 100-user lifetime cap that cannot be reset. — [Google Cloud Help: Manage App Audience](https://support.google.com/cloud/answer/15549945)
- **Personal mode:**
  - It "doesn't require OAuth app verification", isn't subject to the user cap or the 7-day test-token expiry, and doesn't show the unverified-app screen.
  - Only the Google account that created the app can authorize it. Others get `client_user_mismatch`.
  - The choice is one-time: you can't switch between Personal and External or Internal either way.
  - Workspace org admins may still need to allow restricted services.
  - [Google Cloud Help: Manage App Audience](https://support.google.com/cloud/answer/15549945)
- Forum reports say refresh tokens issued while the app was in Testing keep the short lifespan after switching to Production, so you need to regenerate them. Tokens can also die from revocation or a password change. — [Google Ads API forum](https://groups.google.com/g/adwords-api/c/WDgwEZT6Cd0); [Google Developers: OAuth production readiness](https://developers.google.com/identity/protocols/oauth2/production-readiness/overview)
- **Gmail scopes:**
  - `gmail.labels`: non-sensitive.
  - `gmail.send`: sensitive.
  - `gmail.readonly`, `gmail.modify`, `gmail.compose`, `gmail.metadata`: **restricted**.
  - Restricted scopes need restricted-scope verification, and "If you store restricted scope data on servers (or transmit), then you must go through a security assessment."
  - [Google Developers: Gmail API scopes](https://developers.google.com/workspace/gmail/api/auth/scopes)
- **Gmail push:**
  1. Create a Pub/Sub topic and grant publish rights to `gmail-api-push@system.gserviceaccount.com`.
  2. Call `users.watch` with `topicName` and optional `labelIds`/`labelFilterBehavior`. It returns a `historyId` and an `expiration`.
  3. Call `watch` again at least every 7 days; daily is recommended.
  4. Each notification is base64url JSON `{emailAddress, historyId}`.
  5. Use a push (webhook) or pull subscription.
  6. Fetch the actual changes with `history.list(startHistoryId)` and store the newest historyId.
  - Limits: max 1 notification/sec per user, and excess notifications are dropped.
  - Notifications can be delayed or dropped, so poll `history.list` periodically as a fallback.
  - For installed or device apps, the poll-based sync guide is still recommended.
  - [Google Developers: Gmail push notifications](https://developers.google.com/workspace/gmail/api/guides/push)

### Inferences
- **Recommended setup.** Create a dedicated Google Cloud project and set the audience to **Personal** (if your account type offers it). Create a "Desktop app" OAuth client. Run the `GoogleWebAuthorizationBroker.AuthorizeAsync(...)` consent once on a machine with a browser. Persist the token via `FileDataStore`, or a custom `IDataStore` in your DB, and copy it to the server. This avoids both the 7-day expiry and the verification and security-assessment burden of restricted Gmail scopes.
- If Personal mode is unavailable, for example on a Workspace account, the fallback is External plus "In production" while unverified. You click through the unverified warning once, and the refresh tokens are long-lived because the 7-day rule applies only to Testing. Re-consent after switching. This is legal for personal use, under 100 users.
- **Scope choice.** `gmail.modify` covers read, label, archive and send-via-drafts, and it is restricted, which is fine under Personal mode. Calendar would use `calendar.events` or `calendar`. I did not verify the Calendar scope classifications this session.
- **Push vs poll at home.** A Pub/Sub *pull* subscription, using the `Google.Cloud.PubSub.V1` `SubscriberClient` streaming pull, gives near-real-time mail without exposing a webhook. It needs a GCP service account credential, and Pub/Sub at this volume is effectively free. The simplest alternative is polling `history.list` every 1–2 min, which costs very little against Gmail quota. Either way, schedule a daily `watch()` renewal and a periodic history-sync fallback.
- Calendar has its own push channel (`events.watch`), but it needs a public HTTPS webhook. For a home server, polling with `syncToken` incremental sync every few minutes is simpler. This is from background knowledge and was not verified this session.

### Gaps
- I did not verify current NuGet versions of `Google.Apis.Gmail.v1`, `Google.Apis.Calendar.v3` or `Google.Cloud.PubSub.V1`.
- I did not confirm whether "Personal" audience mode is available to consumer @gmail.com accounts in all regions or when it launched.
- I did not verify the Calendar scope sensitivity classes or Calendar push requirements from Google docs.

## 4. Scheduling and proactivity: Quartz.NET, Hangfire, BackgroundService + Cronos, durable timers

### Takeaway
For one always-on service, `BackgroundService`/`PeriodicTimer` plus Cronos (cron parsing) covers fixed schedules such as the morning brief, mail checks and the watch renewal. Quartz.NET 4.x (net10/net11) is the mature option when you want persistent, agent-creatable one-off jobs ("remind me Thursday 9am") that survive restarts. Hangfire adds a dashboard but needs a storage backend.

### Cited Findings
- Quartz.NET latest is **4.8.1** (2026-11-21). The 4.x line is very active (4.6.0 on 2026-10-19 through 4.8.1). The package targets **net10.0** and **net11.0** ("compiled with runtime async") and depends on Microsoft.Extensions >= 10.0.0. — [NuGet: Quartz](https://www.nuget.org/packages/Quartz)
- Quartz persistent ADO.NET stores load the driver by name, so you reference it yourself (for example Microsoft.Data.SqlClient for `UseSqlServer`, Npgsql for `UsePostgres`). `Quartz.Weasel.*` packages manage the store tables per database. The NuGet page does not mention SQLite. — [NuGet: Quartz](https://www.nuget.org/packages/Quartz)
- MAF offers a "Durable Extension" for durable or long-running orchestration. — [Learn: Self-hosting](https://learn.microsoft.com/en-us/agent-framework/hosting/self-hosting/)

### Inferences
- **Suggested design.** Keep a `reminders`/`jobs` table in your own SQLite DB and give the agent a `schedule_task(when, prompt)` tool that writes a row. A single `BackgroundService` ticks every 30–60 s, picks due rows, and runs the agent with the stored prompt ("proactive turn"). That is about 100 lines with no extra dependency, it is restart-safe, and the agent can list and cancel its own jobs. Add Cronos for recurring cron expressions.
- Choose Quartz if you need misfire handling, clustering or calendars. It is well maintained, but the quick 4.x release cadence (4.6 to 4.8 in a month) also means churn.
- Hangfire's strength is the dashboard and retries for fire-and-forget work. For a single-user assistant it is likely overkill. Its status and version are not verified here.
- Durable timers (MAF Durable Extension or Azure Durable Functions) target cloud and Azure setups. They are unnecessary on a home box.

### Gaps
- I did not verify Hangfire or Cronos versions, maintenance status, or .NET 10 support.
- Quartz SQLite job-store support was not confirmed from the NuGet page. Historically Quartz has supported SQLite via Microsoft.Data.Sqlite, which I did not verify this session.
- I did not read the MAF Durable Extension details: its backend requirements (Durable Task Scheduler or Azure?) and whether it runs on-prem.

## 5. Long-term memory options from .NET

### Takeaway
Start with a **structured facts table** in SQLite: key/value facts, preferences, people, plus timestamps and source. Inject it via a MAF context provider or the system prompt. Add vector search only when the volume of notes and emails demands it. On .NET the vector path is the `Microsoft.Extensions.VectorData` abstraction. Its connectors include SQLite+sqlite-vec (preview), Qdrant and Postgres pgvector, so you can swap stores later. MAF has built-in "chat-history memory" (semantic) and context-provider hooks.

### Cited Findings
- MAF provides "context providers for agent memory", and the Harness Agent includes "file access and memory". The overview mentions semantic chat-history memory, RAG and vector-store integrations (listed explicitly for Go, with the concept pages shared across languages). — [Learn: overview](https://learn.microsoft.com/en-us/agent-framework/overview/)
- `AgentSessionStore` persists the complete session, including "memory or context-provider state", queued messages and pending approvals. History providers store messages separately. — [Learn: Self-hosting](https://learn.microsoft.com/en-us/agent-framework/hosting/self-hosting/)
- `Microsoft.SemanticKernel.Connectors.SqliteVec` implements `Microsoft.Extensions.VectorData.Abstractions` (>= 10.1.0), targets net10/net8, and depends on `sqlite-vec` and `Microsoft.Data.Sqlite`. Microsoft docs say the SQLite vector store is **preview** and may get breaking changes. — [NuGet: Microsoft.SemanticKernel.Connectors.SqliteVec](https://www.nuget.org/packages/Microsoft.SemanticKernel.Connectors.SqliteVec); [Learn: SQLite connector](https://learn.microsoft.com/en-us/semantic-kernel/concepts/vector-store-connectors/out-of-the-box-connectors/sqlite-connector)
- The `sqlite-vec` NuGet package is prerelease at 0.1.7-alpha.2.1. — [NuGet: sqlite-vec](https://www.nuget.org/packages/sqlite-vec/)
- An alternative is `CommunityToolkit.VectorData.SqliteVec` 1.0.4-preview from the .NET Community Toolkit. — [NuGet: CommunityToolkit.VectorData.SqliteVec](https://www.nuget.org/packages/CommunityToolkit.VectorData.SqliteVec)
- The Vector Data extensions (`Microsoft.Extensions.VectorData`) went GA in May 2025. — [SK devblog: Vector Data Extensions GA](https://devblogs.microsoft.com/semantic-kernel/vector-data-extensions-are-now-generally-available-ga)
- Gemini on MAF offers an embedding client (Python: `gemini-embedding-2`). — [Learn: Gemini provider](https://learn.microsoft.com/en-us/agent-framework/integrations/by-component/model-providers/google-gemini)

### Inferences
- **Tiered memory plan:**
  1. A `facts` table (subject, predicate, value, confidence, source, updated_at), written by a `remember(fact)` tool and loaded into context every turn. This holds hundreds of facts at low token cost.
  2. An episodic log of conversations and daily summaries in SQLite.
  3. Optional semantic recall. Embed notes and email summaries with a local Ollama embedding model and store them via VectorData (sqlite-vec for single-file simplicity, or Qdrant in Docker if you need filters and performance).
  
  Implement this as a custom MAF `AIContextProvider` so retrieval runs before each turn.
- Postgres+pgvector makes sense only if you already run Postgres, for example for Quartz or HA recorder data. Qdrant is the easiest "real" vector DB in Docker.
- Kernel Memory, Mem0, Letta and Zep add a service and an opinionated extraction pipeline. For one user, a hand-rolled facts table plus LLM-driven "extract facts from this conversation" at end-of-day is simpler and fully inspectable.
- sqlite-vec is still alpha and the SK connector is preview, so keep the vector layer behind the VectorData interface.

### Gaps
- I did not verify the status of Kernel Memory, which is likely deprecated or folded into MAF, or the .NET clients for Mem0, Letta or Zep.
- I did not read the MAF context-provider or Mem0-provider docs for C# API shapes.
- I did not check Qdrant or pgvector connector versions.

## 6. Hosting on a home server and reaching the phone/watch (Tailscale, Cloudflare Tunnel, push via HA/ntfy/FCM)

### Takeaway
Run the agent as an ASP.NET Core service (Windows Service or Docker) next to Ollama and HA. Reach it privately from the phone over Tailscale rather than a public tunnel. Use HA's companion-app notify, which the user already runs, or ntfy for push. The watch app talks through the phone companion app, which already exists in this project via the Garmin Connect IQ bridge, so the agent only needs an authenticated HTTP API.

### Cited Findings
- MAF self-hosting: your ASP.NET Core app owns routing, identity, authorization and storage. Protocol endpoints (OpenAI Responses, A2A, AG-UI) are opt-in packages. Session continuation IDs must be scoped by authenticated user (`UseClaimsBasedAgentIsolation`). — [Learn: Self-hosting](https://learn.microsoft.com/en-us/agent-framework/hosting/self-hosting/)
- HA's MCP server uses OAuth 2.0 + PKCE without a client secret. HA's own MCP client integration can consume external MCP servers, so HA could call the agent's MCP tools too. — [home-assistant.io: MCP Server](https://www.home-assistant.io/integrations/mcp_server); [home-assistant.io: MCP Client](https://home-assistant.io/integrations/mcp)

### Inferences (background knowledge; primary sources not fetched this session)
- **Tailscale** (with MagicDNS and optionally `tailscale serve` for HTTPS certs) keeps the agent off the public internet, and the Android app runs as a VPN. It is the lowest-risk option for personal use.
- **Cloudflare Tunnel** is needed only for a public webhook, for example Gmail Pub/Sub *push* or Calendar `events.watch`. Restrict it to those paths with Cloudflare Access or a shared secret.
- **Push to Android:**
  - (a) Call the HA REST service `notify.mobile_app_<phone>` with a long-lived token. It is zero new infrastructure and supports actionable notifications.
  - (b) Self-host **ntfy** in Docker, a simple HTTP POST to a topic, with the ntfy Android app.
  - (c) Direct **FCM** from your own MAUI app. It needs a Firebase project, the `FirebaseAdmin` NuGet package and token management, and is the most work.
  
  For the watch, the phone app forwards to Connect IQ.
- Running Docker on Windows Server is awkward because Linux containers need WSL2 or Hyper-V. A native Windows Service (`UseWindowsService()`) for the .NET agent, with Ollama installed natively, may be simpler on this host. Docker Compose makes sense if HA, Qdrant and ntfy already run in Linux containers elsewhere.

### Gaps
- No primary sources were fetched for Tailscale, Cloudflare Tunnel, ntfy, the HA mobile_app notify service or FCM in this session. Treat the hosting/push details above as unverified background knowledge.

## 7. Effort estimate: minimal viable agent in code, and maintenance concerns

### Takeaway
A useful MVP is one ASP.NET Core project (.NET 10) with about 8 components and roughly 1,500–2,500 lines of C#. Most of the effort goes into integrations and OAuth plumbing, not the agent loop. The ongoing cost is mainly dependency churn (MAF weekly releases, MEAI major 11, MCP SDK 2.x breaking changes), Google token and watch upkeep, and local-model tool-calling reliability.

### Cited Findings
- MAF releases about weekly (1.19 to 1.28 between Aug 22 and Nov 6, 2026). — [NuGet: Microsoft.Agents.AI](https://www.nuget.org/packages/Microsoft.Agents.AI)
- MEAI moved to 11.0 on 2026-11-10 while 10.x patches continue. — [NuGet: Microsoft.Extensions.AI](https://www.nuget.org/packages/Microsoft.Extensions.AI)
- MCP C# SDK went 1.0 (Mar) to 2.0 (Jul) with breaking changes, then a breaking change in 2.3.0 and a security patch in 2.3.1. — [GitHub releases: csharp-sdk](https://github.com/modelcontextprotocol/csharp-sdk/releases)
- MAF .NET hosting packages are still prerelease. — [Learn: Self-hosting](https://learn.microsoft.com/en-us/agent-framework/hosting/self-hosting/)
- Gmail `watch` must be renewed at least every 7 days, and notifications can be dropped, so a history-sync fallback is needed. — [Google Developers: Gmail push](https://developers.google.com/workspace/gmail/api/guides/push)
- Testing-mode Google tokens die every 7 days. Personal mode avoids this. — [Google Cloud Help: Manage App Audience](https://support.google.com/cloud/answer/15549945)
- Ollama: "Not all models support function calling". — [Learn: Ollama provider](https://learn.microsoft.com/en-us/agent-framework/integrations/by-component/model-providers/ollama)

### Inferences (estimates, not sourced)
| Component | Approx. LOC | Notes |
|---|---|---|
| Host/DI/config, model router (Ollama and cloud `IChatClient`s) | 150–250 | `Microsoft.Extensions.AI`, `OllamaSharp`, `Anthropic`/`OpenAI` |
| Agent wrapper (MAF `ChatClientAgent`, session persistence to SQLite, approval middleware) | 200–300 | Custom `AgentSessionStore` or own table |
| Gmail tools + sync (OAuth token store, history sync, list/read/label/draft) | 300–500 | `Google.Apis.Gmail.v1` |
| Calendar tools (list/create, incremental sync) | 150–250 | `Google.Apis.Calendar.v3` |
| HA integration (MCP client to `/api/mcp`, or REST + notify) | 50–150 | `ModelContextProtocol` |
| Memory (facts table, remember/recall tools, context provider) | 150–300 | EF Core/Dapper + SQLite; vector later |
| Scheduler (jobs table + BackgroundService + Cronos; proactive turns such as morning brief) | 150–250 | |
| Phone API + push (authenticated minimal API endpoints, HA notify or ntfy), optional MCP server of own tools | 150–300 | `ModelContextProtocol.AspNetCore` |

- Total is about 1.5–2.5k LOC. It is a few weekends of work for an experienced .NET dev to reach "morning brief + email triage + HA control + reminders to phone/watch".
- **Maintenance risks:**
  1. Package churn. Pin versions and use Dependabot or monthly upgrades.
  2. Google OAuth breakage (revocation, scope changes). Alert to the phone when token refresh fails.
  3. Prompt-injection via email content. Never let email text trigger side-effecting tools without approval; this is the main security concern for an email-reading agent with home-control tools.
  4. Local-model quality for tool calls. Route tool-heavy turns to a cloud model.
  5. Observability. Use `UseOpenTelemetry` with the .NET Aspire dashboard or a local OTEL collector to debug agent runs.

### Gaps
- There are no published reference implementations or LOC benchmarks for a comparable .NET personal assistant. The estimates above are my own judgement.
