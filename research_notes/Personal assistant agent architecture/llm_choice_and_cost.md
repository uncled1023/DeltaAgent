# LLM Choice and Realistic Cost for a Single-User Personal Assistant Agent (as of 2026-11-23)

All prices were fetched on 2026-11-23 from the linked pages unless noted. Model names reflect the late-2026 lineups shown on those pages, several of which postdate common training data (for example Claude Haiku 5.5, Sonnet 5.5, GPT-6 Luna, Gemini 3.8 Flash, DeepSeek V4.1 Flash). "UNVERIFIED" marks anything not confirmed on a primary source.

## 1. Local models on a GTX 1060 6GB via Ollama: which 3-9B models do reliable tool calling, and how fast?

### Takeaway
A GTX 1060 6GB can run 4B-class models at Q4 comfortably, at an estimated 35-45 tok/s, and 8-9B models only at Q3/Q4 with almost no VRAM left for context, at about 20-25 tok/s. The best small tool-callers are the Qwen3.5 family (9B "usable", 4B "marginal"), Phi-4-mini, and Gemma 4 E4B. None of them is reliable enough on multi-step agent work to run without grammar-constrained output and your own evals. Local suits background email classification; it is weak as the main voice-assistant brain.

### Cited Findings
- GTX 1060 6GB: 192 GB/s memory bandwidth, 6 GB GDDR5. Most 7-9B models only just fit, and 14B+ does not fit at 4-bit. Speeds on the page are **estimates** (Q4_K_M, 4K context, one user), not measurements — [llmrun.dev GTX 1060 page](https://llmrun.dev/gpu/gtx-1060-6gb)
- Estimated fit and speed on GTX 1060 6GB — [llmrun.dev](https://llmrun.dev/gpu/gtx-1060-6gb):
  - Qwen3.5 4B Q4_K_M: 3.4 GB, ~38.3 tok/s, 262K listed max context
  - Gemma 3 4B IT Q4_K_M: 5.0 GB, ~43.9 tok/s
  - Gemma 4 E2B IT Q4_K_M: 3.5 GB, ~36.4 tok/s, 131K listed context
  - Gemma 4 E4B IT (8B) Q4_K_M: 5.6 GB, ~23.5 tok/s
  - Qwen2.5 7B Instruct Q4_K_M: 5.8 GB, ~25 tok/s
  - Qwen3.5 9B Q3_K_L: 5.8 GB, ~22.6 tok/s ("tight", ~0.2 GB free, so little room for context)
  - Qwen3 14B Q4: needs 11.9 GB, does not fit
- Pascal has no Tensor Cores and no FP8. Use GGUF via llama.cpp/Ollama with CUDA 12 or Vulkan builds, because current CUDA 13 builds dropped Pascal — [llmrun.dev](https://llmrun.dev/gpu/gtx-1060-6gb)
- Qwen3 8B estimators conflict: one puts Q4_K_M at ~8.9 GB (does not fit), with only Q2_K fitting at ~16.6 tok/s — [willitrunai](https://willitrunai.com/de/can-run/qwen-3-8b-on-gtx-1060-6gb). Another lists Q2_K_S/Q3_K_S at ~30-32 tok/s — [llmrun.dev](https://llmrun.dev/gpu/gtx-1060-6gb?featured=0). These disagree by about 2x. Note that 8.9 GB for an 8B Q4 file looks too high; typical Q4_K_M 8B GGUFs are ~5 GB (UNVERIFIED).
- Only real Ollama measurement found on a GTX 1060 6GB (2025): Mistral 7B q4_0 at 27.73 tok/s, Gemma 2B q4_0 at 22.55 tok/s — [VirtualizationHowto](https://www.virtualizationhowto.com/2025/05/still-worth-it-running-ai-workloads-on-a-gtx-1060-in-2025/)
- Tool-calling capability of small open models (guide dated 2026-07-18; it says to re-check scores after ~Aug 2026) — [D-Central local LLM agent capability](https://d-central.tech/local-llm-agent-capability/):
  - Qwen3.5 9B: BFCL-v4 0.661, native tool format, "usable", described as the practical floor for agents
  - Qwen3.5 4B: BFCL-v4 0.503, "marginal"
  - Qwen3 4B-2507: no BFCL number; tau2-Telecom 27% (third-party); smallest reliable Qwen3 tool-caller; grammar-constrain below 8B
  - Qwen3 8B: rated "fair", no number
  - Gemma 4 E4B: BFCL-v4 "mid-to-high 80s" (third-party, not an official Berkeley row)
  - Gemma 3 1B/4B: no native tool format; poor; needs grammar-constrained output
  - Phi-4-mini (3.8B): BFCL-v4 "low-to-mid 80s" (third-party, May 2026); MIT license; the page's "safest single small pick"
  - Granite 4.1 8B: BFCL-v3 68.27%; Apache-2.0; Granite 4.x Micro (3B) is the edge option
  - Recommendation: Qwen 4B/8B agents in non-thinking mode with xgrammar-constrained decoding, plus per-task evals
  - Warning: "BFCL v3 and v4 are different suites and NOT cross-comparable"
- BFCL v4 numbers for 4B models vary widely between sources: Qwen3-4B-Instruct at 86.27% on one listing, and Qwen3.5-4B "base 87.3%" on a fine-tune model card — [BenchLM BFCL v4](https://benchlm.ai/benchmarks/bfcl-v4); [HF tooltuned-qwen-3.5-4b](https://huggingface.co/sukhrobnurali/tooltuned-qwen-3.5-4b); versus 0.503 at [D-Central](https://d-central.tech/local-llm-agent-capability/). The official leaderboard is at [gorilla.cs.berkeley.edu](https://gorilla.cs.berkeley.edu/leaderboard.html) (not fetched).
- BenchLM BFCL v4 top as of 2026-11-13: BTL-3 88.5%, Atria Dawn Preview 77.0%, Qwen3.7 Max 75.0% (self-reported by the labs) — [BenchLM](https://benchlm.ai/benchmarks/bfcl-v4)

### Inferences
- Practical local picks for 6 GB: **Qwen3.5 4B (Q4_K_M, ~3.4 GB)** or **Phi-4-mini** as the tool-calling model, which leaves ~2+ GB for KV cache. Qwen3.5 9B or Gemma 4 E4B are better quality but leave almost no context headroom.
- My KV-cache arithmetic for a Llama-3-8B-style GQA model (32 layers x 8 KV heads x 128 dim x 2 for K and V x 2 bytes) gives ~128 KB per token at fp16, so 8K context is about 1 GB. On a 4B model with ~2.4 GB free, 8-16K context is realistic. On an 8-9B model, plan for 2-4K unless the KV cache is quantized. This is an inference; Qwen3.5's architecture may use less.
- Prompt processing (prefill) on Pascal will dominate latency for agent prompts of 3-5K tokens. No GTX 1060 prefill numbers were found; at a guessed few hundred tok/s, a 4K-token agent prompt could take 5-15 s before the first output token. That hurts a voice assistant on a watch.
- Email summarization and classification into a fixed JSON schema is the best local fit: it runs in the background, tolerates latency, and constrained output handles format errors.
- Multi-step agent chains (search, then read, then act) on 4B models should be treated as unreliable without validation and retry logic.

### Gaps
- No measured Ollama tok/s or prefill speed for Qwen3/3.5, Phi-4-mini, Llama 3.2 3B, Ministral 3B/8B or Granite on a GTX 1060 was found. All speed figures above except Mistral 7B and Gemma 2B are estimates.
- No official BFCL v4 rows were retrieved for Ministral 3/8B, Llama 3.2 3B / 3.1 8B, or xLAM-2. The D-Central guide does not cover them, and the official leaderboard page was not fetched.
- Ollama's current default `num_ctx` was not verified. Set it explicitly, because older defaults (2-4K) silently truncate agent prompts (UNVERIFIED).

## 2. Cloud model pricing per million tokens, with caching and batch discounts

### Takeaway
Late-2026 "small" cloud models cost about $0.05-0.30 per million input tokens and $0.40-2.50 per million output tokens. Claude Haiku 5.5 ($0.10/$0.50), GPT-6 Luna ($0.10/$0.50), GPT-5 nano ($0.05/$0.40), Gemini 2.5/3.1 Flash-Lite ($0.10-0.25 / $0.40-1.50) and DeepSeek Flash ($0.15-0.30 / $0.60-1.20) are all in the range where a personal assistant costs a few dollars a month. Cache hits are 90-98% off input, and batch is 50% off everywhere.

### Cited Findings
**Anthropic (fetched 2026-11-23)** — [Claude API pricing](https://platform.claude.com/docs/en/about-claude/pricing)
- Claude Haiku 5.5 (prompts up to 100K tokens): $0.10 input / $0.50 output; 5-minute cache write $0.125; 1-hour cache write $0.20; cache hit $0.01. Prompts over 100K tokens: $0.50 / $2.50 (cache hit $0.05).
- Claude Haiku 4.5: $1 / $5; cache hit $0.10
- Claude Sonnet 5.5: $2 / $10; cache hit $0.10 (0.05x multiplier)
- Claude Sonnet 5: $2 / $10. The introductory price became the standard price, and the planned 2026-09-01 increase to $3/$15 "will not occur".
- Claude Sonnet 4.6 / 4.5: $3 / $15
- Claude Opus 5.5: $4 / $20
- Cache multipliers: 5-minute write 1.25x, 1-hour write 2x, read 0.1x on most models (0.05x on Opus/Sonnet 5.5). The 5-minute cache pays off after one read; the 1-hour cache after two.
- Batch API: 50% off input and output (Haiku 5.5 batch $0.05 / $0.25). Batch and caching stack.
- Claude 4.7 and later models use a new tokenizer that produces "approximately 30% more tokens for the same text".
- Tool use adds a hidden system prompt of 286 tokens on Haiku 5.5 (tool_choice auto).
- US-only inference (`inference_geo: "us"`) costs 1.1x. Web search costs $10 per 1,000 searches.
- New API users get free credits, amount not stated.

**Google Gemini API (fetched 2026-11-23; the page shows no last-updated date)** — [Gemini API pricing](https://aistudio.google.com/docs/pricing) (ai.google.dev/pricing now 301-redirects here)
- Gemini 3.8 Flash: $0.75 / $3.75 (output includes thinking tokens). **Rises to $1.50 / $7.50 on 2027-01-01.** Cache $0.075 (later $0.15) plus $0.50 per 1M tokens per hour storage. Batch $0.375 / $1.875. Free tier: yes.
- Gemini 3.6 Flash: same prices as 3.8 Flash
- Gemini 3.5 Flash-Lite (latest Flash-Lite): $0.30 / $2.50; cache $0.03 plus $1.00/hr storage; batch $0.15 / $1.25; free tier: yes
- Gemini 3.1 Flash-Lite: $0.25 / $1.50 (audio input $0.50); cache $0.025; batch $0.125 / $0.75; free tier: yes
- Gemini 2.5 Flash-Lite: $0.10 / $0.40 (audio input $0.30); cache $0.01; batch $0.05 / $0.20; free tier: yes
- Gemini 2.5 Flash is deprecated and routes to 3.5 Flash-Lite on 2026-12-01. Gemini 2.5 Pro routes to 3.8 Flash on the same date.
- Gemini 4 Hydrogen: $1.50 / $7.50; free tier: yes
- Batch API: "50% cost reduction"
- Grounding with Google Search (paid): 5,000 free requests per month, then $14 per 1,000
- Data use: the free tier says "Content used to improve our products"; the paid tier says "Content **not** used to improve our products"

**OpenAI (fetched 2026-11-23)** — [OpenAI API pricing](https://developers.openai.com/api/docs/pricing) (openai.com/api/pricing shows plan pages only)
- gpt-6-luna: $0.10 input / $0.01 cached / $0.50 output; batch $0.05 / $0.25
- gpt-5.6-luna: $0.20 / $0.02 / $1.20
- gpt-5-nano: $0.05 / $0.005 / $0.40; batch $0.025 / $0.20 (cheapest listed)
- gpt-5-mini: $0.25 / $0.025 / $2.00
- gpt-5.4-nano: $0.20 / $0.02 / $1.25
- gpt-5.4-mini: $0.75 / $0.075 / $4.50
- gpt-4o-mini: $0.15 / $0.075 / $0.60
- gpt-6.1-terra: $1.00 / $0.05 / $5.00
- gpt-6.1-sol / gpt-6.2-sol: $2.00 / $0.10 / $10.00
- Batch is about half of Standard. Flex is being wound down and will not be added to new models.
- Background requests on GPT-6 Luna and some newer models get 30% off with a 2-hour completion window, or 40% off with an 8-hour window.

**DeepSeek (fetched 2026-11-23)** — [DeepSeek pricing](https://api-docs.deepseek.com/quick_start/pricing)
- `deepseek-flash` (DeepSeek-V4.1-Flash-1017, 1M context, thinking mode on by default):
  - Peak: cache hit $0.006, cache miss $0.30, output $1.20
  - Off-peak: half of peak ($0.003 / $0.15 / $0.60)
- `deepseek-v4-pro`: peak $0.044 hit / $1.32 miss / $3.96 output
- Peak hours: 01:00-04:00 and 06:00-10:00 UTC, Monday to Friday

**Groq / Cerebras / Mistral / OpenRouter**
- Groq Llama 3.1 8B Instant ~$0.05 input / $0.08 output, and Llama 3.3 70B $0.59 / $0.79 (aggregator, dated 2026-06-30; **UNVERIFIED** against groq.com) — [aipricing.guru](https://www.aipricing.guru/groq-pricing/)
- Cerebras and Mistral: aggregators give only broad ranges (~$0.10-6 per 1M tokens) — [costbench](https://www.costbench.com/compare/cerebras-inference-vs-mistral-ai/). No official per-model prices were retrieved.

### Inferences
- In late 2026 the cheapest capable options are priced almost the same: Claude Haiku 5.5 and GPT-6 Luna both cost $0.10 / $0.50. That is about 10x cheaper than Haiku 4.5 ($1/$5) was.
- Gemini Flash (non-Lite) is mid-priced, and its price **doubles on 2027-01-01**, so it is a poor default for a long-lived project.
- DeepSeek is cheap, but thinking mode is on by default (more output tokens) and it is a China-hosted service. That matters for personal email content.
- Haiku 5.5's 100K-token price threshold is irrelevant for this workload, since each request stays well under 100K.

### Gaps
- Official Groq, Cerebras, Mistral (Ministral 3B/8B, Mistral Small) and OpenRouter price pages were not fetched. Those prices are unverified.
- Whether Gemini has implicit (automatic) caching discounts for 3.x Flash-Lite, as 2.5 did, was not confirmed. Only explicit caching with storage fees appears in the fetched pricing.
- Minimum cacheable prompt length for Haiku 5.5 was not checked. Older Haiku models needed 2,048+ tokens, so a short triage prompt may not cache (UNVERIFIED).

## 3. Claude subscription rules: can Pro/Max power a self-built agent, and could Claude itself be the assistant?

### Takeaway
Do not wire subscription OAuth tokens into a self-built agent, the Agent SDK, or a third-party harness. Anthropic says this violates the Consumer Terms, and it actively blocked it in 2026 (OpenClaw was cut off on 2026-04-04). A self-built agent must use an API key.

There are two legitimate routes:
- Sign in to the **unmodified Claude Code binary** with your own subscription. This is expressly allowed, but using it as a headless backend for your app is a gray zone.
- Use the API credits that claude.com/pricing says come with Max ($100/month) and Ultra ($200/month). That alone would cover this entire workload many times over (verify).

The Claude app itself (Gmail/Calendar connectors that can search, send and manage, memory, scheduled tasks, mobile app) is a credible no-code assistant. It cannot drive a Garmin watch or custom habit logic.

### Cited Findings
- Claude Code legal page: "**OAuth authentication** is intended exclusively for purchasers of Claude Free, Pro, Max, Ultra, Team, and Enterprise subscription plans and is designed to support ordinary use of Claude Code and other native Anthropic applications." — [Claude Code legal and compliance](https://code.claude.com/docs/en/legal-and-compliance)
- Same page: "Developers building products or services that interact with Claude's capabilities, including those using the Agent SDK, should use API key authentication through Claude Console." It also says Anthropic does not permit third-party developers "to route requests through Free, Pro, Max, or Ultra plan credentials on behalf of their users", and that developers "may not collect, store, or intermediate Claude.ai credentials or session tokens". — [Claude Code legal and compliance](https://code.claude.com/docs/en/legal-and-compliance)
- Same page: the rule does not "prevent an end user from signing in to the unmodified Claude Code binary with their own Claude subscription". Also: "Advertised usage limits for Pro, Max, and Ultra plans assume ordinary, individual usage of Claude Code and the Agent SDK." Anthropic "may [enforce] without prior notice". — [Claude Code legal and compliance](https://code.claude.com/docs/en/legal-and-compliance)
- Consumer Terms apply to Free/Pro/Max/Ultra; Commercial Terms apply to API users — [Claude Code legal and compliance](https://code.claude.com/docs/en/legal-and-compliance)
- The Register (2026-02-20):
  - Anthropic revised its terms that week to make the ban explicit. The compliance page then read: "Using OAuth tokens obtained through Claude Free, Pro, or Max accounts in any other product, tool, or service ... is not permitted and constitutes a violation of the Consumer Terms of Service". The Agent SDK was named as covered.
  - Consumer Terms section 3.7 (unchanged since Feb 2024) bars automated access "Except when you are accessing our Services via an Anthropic API Key or where we otherwise explicitly permit it".
  - In January 2026 Anthropic engineer Thariq Shihipar said steps were taken to stop tools "spoofing the Claude Code harness", and "Third-party harnesses using Claude subscriptions ... are prohibited by our Terms of Service".
  - OpenCode removed Claude Pro/Max support, citing "anthropic legal requests".
  - Source: [The Register](https://www.theregister.com/2026/02/20/anthropic_clarifies_ban_third_party_claude_access)
- OpenClaw subscription access was cut off around 2026-04-04, and Anthropic offered credits / "Extra Usage" bundles to ease the transition — [VentureBeat](https://venturebeat.com/technology/anthropic-cuts-off-the-ability-to-use-claude-subscriptions-with-openclaw-and); [The Next Web](https://thenextweb.com/news/anthropic-openclaw-claude-subscription-ban-cost/); [Computerworld](https://www.computerworld.com/article/4154440/anthropic-cuts-openclaw-access-from-claude-subscriptions-offers-credits-to-ease-transition-2.html)
- Consumer plans (fetched 2026-11-23) — [claude.com/pricing](https://claude.com/pricing):
  - Free: $0
  - Pro: $20/month, or $17/month billed annually ($200 per year)
  - Max 5x: $100/month
  - Ultra (20x): $200/month
  - Connectors, memory and the mobile app are listed on all plans. Scheduled tasks and Claude Code are listed on Pro and above.
  - Max reportedly "Includes $100/month in Claude Platform API credits" and Ultra $200/month. This came from a tool summary of the page; **verify on the page**. API credits are not listed for Pro.
- Claude Gmail/Calendar connectors can "search and send emails, manage your calendar" — [Anthropic support](https://support.claude.com/en/articles/10166901). Since about late August 2026, the Gmail connector can send, reply and forward on paid plans, with user-controlled approval — [Tom's Guide](https://www.tomsguide.com/uk/ai/claude-can-now-send-gmail-emails-heres-why-you-might-want-to-test-it-first)
- Anthropic says it does not train on Gmail/Drive/Calendar connector data — [Anthropic support](https://support.claude.com/en/articles/10166901) (via search snippet)
- Scheduled Tasks in Cowork launched about 2026-02-25. One third-party source says Pro allows 5 active connectors and 10 recurring tasks (UNVERIFIED) — [aimaker substack](https://aimaker.substack.com/p/anthropic-claude-updates-q1-2026-guide); [digitalapplied](https://www.digitalapplied.com/blog/claude-cowork-enterprise-plugins-connectors-tasks-guide)
- A bug report says Gmail/Calendar MCP connectors are not available inside **cloud** scheduled tasks; the workaround is desktop scheduled tasks (status unknown) — [GitHub issue #42033](https://github.com/anthropics/claude-code/issues/42033)
- Memory became available to free users on 2026-03-02 (third-party roundup) — [aimaker substack](https://aimaker.substack.com/p/anthropic-claude-updates-q1-2026-guide)

### Inferences
- For a self-built MAUI/Garmin agent: **API key only.** Running Agent SDK or raw Messages API calls on subscription OAuth tokens is explicitly called a Terms violation and is technically blocked. Calling an unmodified `claude -p` from your own backend is not explicitly banned, but sits outside "ordinary use" and risks enforcement without notice. Avoid making it the core architecture.
- If you already pay for Max, its included API credits (if confirmed) make the Claude API effectively free for this workload, which is estimated at $1-25 per month.
- "Claude itself as the assistant" covers briefings (a scheduled task reads Gmail and Calendar each morning), ad-hoc questions from the phone app, and memory. It does not cover Garmin watch voice input, custom habit tracking tied to the watch, or reliable unattended triage of 50-100 emails a day; the cloud-task connector bug and plan caps on recurring tasks get in the way.

### Gaps
- No official Anthropic announcement post for the April 2026 OpenClaw cut-off was retrieved; only press coverage.
- The exact current scheduled-task caps per plan, and whether connectors work on the mobile app and in cloud routines, were not confirmed on official pages.
- The Max/Ultra API-credit inclusion needs confirmation directly on claude.com/pricing and in the plan's help article.

## 4. Google: Gemini app with Gmail/Calendar personal context, and Gemini API free-tier data terms

### Takeaway
On an Android phone, the Gemini app (Personal Intelligence, scheduled actions, the Gemini Live "Daily Brief") is the strongest off-the-shelf alternative to building briefings yourself. The Gemini API free tier is usable for prototyping, but its content "is used to improve our products". Use the paid tier, or another provider, before sending real email content.

### Cited Findings
- Gemini scheduled actions launched in June 2025 for paid subscribers (Google AI Pro/Ultra, qualifying Workspace plans). One-off or recurring, up to 10 active, and Google's examples include a daily digest of calendar, to-dos and emails — [Google blog](https://blog.google/products/gemini/scheduled-actions-gemini-app/); [Google support](https://support.google.com/gemini/answer/16316416?hl=en-GB)
- Personal Intelligence (beta, January 2026) connects Gemini to Gmail, Photos, YouTube and Search, and the user chooses which apps. Google says mistakes are minimized but "haven't been eliminated". It reached India in April 2026 for AI Plus/Pro/Ultra, with free users to follow, and was initially unavailable to Workspace business/education accounts — [Google blog](https://blog.google/innovation-and-ai/products/gemini-app/personal-intelligence/); [Google India blog](https://blog.google/intl/en-in/products/personal-intelligence-launches-in-the-gemini-app-in-india/)
- The August 2026 Gemini Live update describes a "Daily Brief" combining important updates from Gmail and Calendar — [Google blog](https://blog.google/innovation-and-ai/products/gemini-app/productivity-features-gemini-live/)
- Gemini API: free tier "Content used to improve our products"; paid tier "Content not used to improve our products". Free tier is available for 3.8 Flash, 3.6 Flash, 3.5 Flash-Lite, 3.1 Flash-Lite, 2.5 Flash-Lite and Gemini 4 Hydrogen — [Gemini API pricing](https://aistudio.google.com/docs/pricing)
- The rate-limits page lists no free-tier RPM/TPM/RPD for Flash/Flash-Lite. It says limits are per project, RPD resets at midnight Pacific, and preview models are more restricted. Account-specific limits appear at aistudio.google.com/rate-limit — [Gemini rate limits](https://aistudio.google.com/docs/rate-limits)

### Inferences
- The Gemini app plus a Garmin integration would still need a custom bridge. Gemini does not expose a programmable endpoint for "my personal context" to a third-party watch app, so Personal Intelligence cannot be reused as your agent's backend.
- Do not put real email bodies through the free Gemini API tier. Google's long-standing free-tier terms also allow human review of content (UNVERIFIED for the current terms text).

### Gaps
- Current free-tier rate limits for Gemini Flash/Flash-Lite models were not shown on the fetched docs page.
- It is unconfirmed whether Gemini scheduled actions can use Personal Intelligence Gmail queries, and whether the Daily Brief is schedulable.
- The Gemini API Additional Terms (the exact human-review wording) were not fetched.

## 5. Realistic token workload and monthly cost for 3-4 model choices

### Takeaway
A realistic personal workload is about **11M input and 0.45M output tokens per month**. The monthly bill would be:
- **$1-2** on Claude Haiku 5.5, GPT-6 Luna, GPT-5 nano or Gemini 2.5 Flash-Lite
- **$2.50-4.50** on Gemini 3.1/3.5 Flash-Lite or DeepSeek Flash
- **$7-10** on Gemini 3.8 Flash, rising to **$14-20 from 2027-01-01**
- **$24-34** on Claude Sonnet 5.5 for everything

A hybrid (local Qwen3.5 4B or Phi-4-mini for email triage, Haiku 5.5 for voice and briefings) costs about **$1 per month in API**, plus electricity. Keeping the PC on 24/7 for local inference likely costs more in power ($5-10) than the cheap cloud models do.

### Cited Findings
- Price inputs are taken from section 2: [Claude pricing](https://platform.claude.com/docs/en/about-claude/pricing), [Gemini pricing](https://aistudio.google.com/docs/pricing), [OpenAI pricing](https://developers.openai.com/api/docs/pricing), [DeepSeek pricing](https://api-docs.deepseek.com/quick_start/pricing)
- Claude 4.7+ tokenizer produces ~30% more tokens for the same text, so Claude token counts are scaled by 1.3 below — [Claude pricing](https://platform.claude.com/docs/en/about-claude/pricing)
- Gemini 3.8 Flash output price includes thinking tokens — [Gemini pricing](https://aistudio.google.com/docs/pricing). DeepSeek Flash has thinking on by default — [DeepSeek pricing](https://api-docs.deepseek.com/quick_start/pricing)

### Inferences
**Workload assumptions** (my estimates, not sourced). The agent prefix (system prompt, about 10 tool schemas, memory snippet) is about 3,000 tokens.

| Task | Volume/day | Input tokens per unit | Output tokens per unit | Input/day | Output/day |
|---|---|---|---|---|---|
| Voice questions (~2 LLM turns each: tool call, then answer) | 20 | ~9,500 (4,000 + 5,500) | ~350 | 190K | 7K |
| Briefings (3 tool turns: calendar, email digest, habits/weather) | 2 | ~25,000 | ~800 | 50K | 1.6K |
| Email triage (summary plus JSON class; body truncated to ~1K tokens) | 75 (range 50-100) | ~1,500 | ~80 | 112K | 6K |
| Habit check-ins | 4 | ~3,500 | ~150 | 14K | 0.6K |
| **Total** | | | | **~366K** | **~15K** |

Monthly (30 days): **~11M input, ~0.45M output.** With caching, I assume ~40% of input tokens are cache hits: the second turn of each voice question re-reads the prefix and turn 1 within seconds, briefing turns chain, and triage reuses a shared prefix if it is long enough to cache. Cache-write premiums are ignored; they are small.

**Monthly API cost (USD, prices fetched 2026-11-23)**

| Model | $/M in / out (cache hit) | No caching | With ~40% cache hits | Notes |
|---|---|---|---|---|
| Claude Haiku 5.5 (x1.3 tokens: 14.3M in / 0.585M out) | 0.10 / 0.50 (0.01) | **$1.72** | **$1.21** | Batch triage would cut that share by 50% |
| GPT-6 Luna | 0.10 / 0.50 (0.01) | $1.33 | $0.93 | |
| GPT-5 nano | 0.05 / 0.40 (0.005) | $0.73 | $0.53 | Older and weaker |
| Gemini 2.5 Flash-Lite | 0.10 / 0.40 (0.01) | $1.28 | $0.88 | Explicit cache storage fees extra; deprecation risk |
| Gemini 3.1 Flash-Lite | 0.25 / 1.50 (0.025) | $3.43 | $2.44 | |
| Gemini 3.5 Flash-Lite | 0.30 / 2.50 (0.03) | $4.43 | $3.24 | |
| DeepSeek Flash (peak prices) | 0.30 / 1.20 (0.006) | $3.84 | $2.55 | Off-peak about half; thinking tokens extra; China-hosted |
| Gemini 3.8 Flash (now) | 0.75 / 3.75 (0.075) | $9.94 | $6.97 | Thinking tokens could double or triple output |
| Gemini 3.8 Flash (from 2027-01-01) | 1.50 / 7.50 (0.15) | $19.88 | $13.94 | |
| Claude Sonnet 5.5 (x1.3 tokens) | 2.00 / 10.00 (0.10) | $34.45 | $23.58 | Premium quality for all tasks |
| Claude Haiku 4.5 (old tokenizer) | 1.00 / 5.00 (0.10) | $13.25 | $9.29 | Superseded by Haiku 5.5 |

**Hybrid scenarios**
- **Local triage plus cheap cloud brain.** Email triage runs on Qwen3.5 4B or Phi-4-mini at home. Voice, briefings and check-ins go to Haiku 5.5 (~7.6M in and 0.28M out per month before the 1.3x factor), costing about **$0.90-1.30 per month**.
- **Router.** Haiku 5.5 handles routine traffic, and Sonnet 5.5 is called for about 10% of hard voice questions, adding about $2-3. Total about **$3-4 per month**.
- **All-local.** API cost is $0.
  - GPU time: ~15K output tokens per day at ~25-40 tok/s is about 6-10 min. Prefill of ~366K input tokens at an assumed 300-600 tok/s is about 10-20 min. Roughly 30 min per day at ~120 W GPU.
  - The real cost is keeping a PC on 24/7: ~50-80 W idle is about 36-58 kWh per month, or **~$5-10 per month** at an assumed $0.15-0.17/kWh.
  - Quality on multi-step voice tasks would be noticeably worse (section 1).

**Bottom line for a single user in late 2026**
- Cloud small models cost about $1-3 per month for the whole workload. The cost argument for local inference on a GTX 1060 is weak. Privacy and offline operation are the only strong reasons for local.
- The model choice is decided by quality, privacy terms (paid tiers, no training) and the stability of price commitments (Gemini Flash doubles on 2027-01-01), not by price.
- A Claude Max subscriber may already have API credits that cover this (verify).

### Gaps
- The token estimates are modeled, not measured. Real voice turns may need 3-4 LLM calls, and thinking-mode models can multiply output tokens 2-5x. Measure with token counting and usage logs in the first week.
- Electricity price and PC idle power are assumptions.
- No source was found for GTX 1060 prefill throughput.
- Speech-to-text and text-to-speech costs are excluded (for example Gemini TTS $0.50 text input / $9.00 audio output per 1M tokens on 3.8 Flash TTS — [Gemini pricing](https://aistudio.google.com/docs/pricing)), as are web search costs (Claude $10 per 1K searches; Gemini 5K grounded searches per month free, then $14 per 1K).
