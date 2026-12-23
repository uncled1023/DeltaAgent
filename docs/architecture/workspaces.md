# Workspaces: siloed, end-to-end encrypted agents Delta can ask

Not built yet. Agreed on 2026-12-14 (revised through the day).

The user wants work, and HGC, to inform Delta's todos and schedule.
**The personal Claude account never reads workspace content unless it has
been strictly cleaned first.** Customer information can turn up anywhere (a
Linear issue, a Slack thread, any email), so the design can't depend on
recognizing it. Workspace content **may be shown** to the user in the apps and
on the website. What matters is what the model reads, not what the user sees.

## The idea

A **workspace** is its own agent: its own model account, its own data
sources, tools, memory and settings, running in its own process. Personal
Delta is the hub: the main server that the user's devices and every
workspace connect to (see "Hub and spoke").
Workspaces at the start:

| Workspace | Runs on | Model | Sources |
|---|---|---|---|
| **work** | The work laptop (on most of the time) | The company's Claude, through Microsoft Foundry | Slack, work Gmail and Calendar, Linear, Zendesk, Zoom |
| **hgc** | The home server, as its own process and service | The personal Anthropic key (the user's choice). Its separation is about data, settings and display, not the account | HGC Gmail and Calendar, HGC meeting transcripts |

Everything a workspace produces has two parts:

| Part | Who reads it | What it may contain | How it travels |
|---|---|---|---|
| **For you** (sealed) | Only you, on your devices | Anything: summaries, todo text, who said what, links | **End-to-end encrypted** from the workspace to your devices. Delta stores and relays ciphertext it can't read. |
| **For Delta** (cleaned) | Delta's model | Only what passed strict cleaning: times, sizes, deadlines, priorities, coworker names, generic phrases | Signed plain text: tool results, the digest, the planner |

```
home server                                        work laptop
┌───────────────────────────┐  question (cleaned)  ┌──────────────────────────────────────┐
│ Delta (home)              │ ───────────────────▶ │ work agent (work Anthropic key)      │
│  model ◀── for Delta ─────┼──────────────────────│  own tools, memory, desks, settings  │
│  relays ── for you ───────┼─▶ phone, website,    │  for Delta → cleaner → gate          │
│        (ciphertext only)  │   watch decrypt      │  for you   → encrypted to devices    │
├───────────────────────────┤                      └──────────────────────────────────────┘
│ hgc agent (own service,  │
│  own data dir and key)    │
└───────────────────────────┘
```

## Two flows

1. **Ask (pull).** Delta's chat and its desks get an `askWorkspace(name,
   question)` tool.
   - The workspace answers with its own tools and returns both parts.
   - The model sees only the for-Delta part. The for-you part becomes an
     encrypted reply card through the existing card path (`DeltaTools.AddCard`
     → `messages.cards` → `chat.js`, `ReplyCards.cs`), and the client
     decrypts it.
   - For example, "what came out of the design review?": the model gets
     "summary attached; 3 action items for you, the first due Friday" and
     writes around it. The card below shows the full summary.
   - If the workspace is offline, the tool says so and gives the time of the
     last digest.
   - **Calls** ride the same channel but are answered by the workspace's
     engine, not its model (`WorkspaceCalls`):
     - `searchWorkspaces` (gather) searches every connected workspace's own
       text at once (what was saved there, and its mail). An Open one sends
       the passages, each with its global id; a Sealed one sends only their
       kinds, times and scores, and the passages go to your devices as a
       sealed card. Delta refuses anything but structure from a Sealed one.
     - `workspaceTools` and `workspaceTool` run an Open workspace's tools
       (only those that read, unless its "actions" setting is "act");
       `workspaceItem` (fetch) gives one item of an Open workspace in full,
       a note's text or an email's body. A Sealed workspace runs none of these
       for Delta.
     - Each call is in the workspace's audit log.
2. **Digest (push).** Each workspace runs its own scheduled desk.
   - **For Delta:** busy blocks, and each todo as a cleaned label with size,
     deadline and priority. The planner, the briefs and the conflict checks
     work from these.
   - **For you:** the full text of each meeting and todo, and the
     workspace's section of the brief.
   - Each item has a ref (`work:T12`). Wherever a ref shows up (Today, the
     brief, loops, notifications, a chat reply), the client shows its
     decrypted text. The model plans with refs whose real text it can't read.

## End-to-end encryption (from the start)

The details are in [sealing.md](sealing.md). In short:

- **Keys:** each of the user's devices (the phone, and each browser signed
  in to the website) has its own P-256 key pairs, for ECDH and ECDSA. The
  private keys never leave the device: the Android Keystore on the phone,
  and non-extractable WebCrypto keys in IndexedDB on the website.
- **Sealing:** a workspace encrypts each sealed item with a fresh key, wraps
  that key to every approved device, and signs the item. Delta stores the
  ciphertext and the wrapped keys, and gives each device only its own wrap.
- **Approving a device:** this is the step that keeps the server out. Delta
  keeps the list of keys, but **a key counts only when the owner key or an
  already-approved device has signed it**. On the phone that's Settings →
  Encryption, after comparing the new device's fingerprint. Delta can't
  sign, so it can't add a device that could read anything. Setup makes the
  owner key, signs the first device with it, and shows it once as the
  **recovery key**, in case every device is lost. Workspaces are approved
  the same way, and clients open only items signed by an approved workspace.
- **The watch** gets text from the phone, which decrypts it, over the paired
  link the watch already uses.
- **Notifications:** Delta pushes a ref and ciphertext. The phone decrypts it
  before showing anything.
- **What this protects against:** any server code putting sealed text in a
  prompt, which is impossible because Delta never has it, and work content
  being read from the home server's disk.
- **Known limit:** the website's JavaScript is served by Delta. A compromised
  server could serve script that reads what the browser decrypts. The phone
  app doesn't have this problem. A workspace's settings can limit sealed
  content to the phone.

### The one place plaintext meets a personal model: the phone

The phone decrypts sealed text, and it can also call Claude directly when Delta
is unreachable (`ClaudeDirect`, personal key). So the phone's
prompt-building keeps sealed text out by type, and a **tripwire** in
`ClaudeDirect` refuses any request that contains sealed text (checked against
fingerprints of every decrypted item). A canary test plants a marker in
sealed content and fails if any phone prompt contains it.

## Strict cleaning (the for-Delta part, in the workspace)

Three independent steps. Each one assumes the step before it missed
something.

1. **The agent writes for an outside reader:** the minimum the question needs;
   coworkers may be named; people outside the organization by role only; no
   outside company names, ids, links, quotes or figures. Anything more
   detailed goes in the for-you part.
2. **A separate cleaner rewrites it.** Another call on the workspace's own
   key, with no tools and none of the agent's context (Quarantine). Because
   it can't see the source data, it can't add any back.
3. **An allowlist gate (code).** It only lets through what is known to be
   safe:
   - No email addresses, phone numbers, URLs, or long numbers and ids.
   - Every proper noun must be on the allowlist: coworkers (from the
     directory and Slack), internal project and product names, tools, places
     and dates. An unknown name holds the answer.
   - Names the workspace's own data knows are held in any case, not just when
     they're capitalized: contacts (names, nicknames, organizations), the
     people and domains it has mail from (not bulk mail, not the big mail
     providers), and the people its loops and notes are about
     (`WorkspaceNames`, rebuilt every five minutes). So the cleaner writing
     "acme corp" in lower case doesn't get it through. Everyday words that
     are also names (will, mark, may, bill, rose…), company suffixes and
     particles are left out of that list. Attendees of calendar events aren't
     in it: they aren't stored anywhere the workspace can read back.
   - Free text is capped in length.
   - A held answer goes back to the cleaner once. If it fails again, the
     for-Delta part shrinks to the structured fields and "see the attached
     card". You still get the full for-you part.

Every for-Delta part that leaves is written to an audit log in the workspace,
with the question that asked for it (for a job, with what Delta sent), and so is
what comes in (Delta's context, notes from your devices). Each day's log is
sealed for your devices: on the phone, Settings → Devices and encryption → the workspace →
What crossed; on the website, Settings → Workspaces → What crossed. Delta keeps
it and can't read it.

**Ingress:** questions are cleaned too. Delta asks for what it needs ("free
Thursday 2–4?"), not the personal reason ("dentist").

## Settings per workspace

Each workspace has its own settings, with defaults from a template, shown on
the website under **Settings → Workspaces**.

Built so far (`WorkspaceSettings`):
- What Delta's model sees.
- The names that may cross.
- What it may do. It's stored but not used yet: no source can act.
- Speaking aloud: the phone and watch say the title instead of "a work
  item".
- How long Delta keeps its items.
- What comes in from the other workspaces (`in`), and what comes in for its
  local model only (`localIn`, used only when it has one). The second never
  reaches its cloud model, its engine, or the account its cloud model runs
  on: the workspace keeps it apart (`ReceivedContext`, the local view) and
  its cloud model's clearance doesn't include it. A job that carries such a
  part is drafted and cleaned on the local model (`WorkspaceAgent.RunsLocally`);
  the cleaner reads the draft under the labels of everything that went into
  it. Without a local model, those parts aren't kept and the job runs on the
  cloud model without them. Letting more in for the local model is a
  loosening: it needs a device's signature.

Where it shows, attention, hours and the digest come with step 5. The browser
or phone signs the exact JSON it saves (`delta-ws-settings-v1`).

**Versions.** The signed JSON carries a `version`, one more than the last (or
the time in seconds, whichever is larger), so it only goes up. A workspace
takes signed settings only when they're newer than the last it took: signed
settings from before, sent again by Delta, count as unsigned, so they can only
tighten. Settings signed before versions existed count as version 0. Delta
also refuses, when a device saves them, settings older than the ones in force
("changed on another device since?").

**Checked at every read.** `workspace.json` keeps the signed settings with
their signature and the approval chain of the device that signed, and the
version taken. Whenever the file changes, the workspace checks them again
against the owner key it pinned and the version: settings edited on disk, or
looser than what was signed, aren't used. It falls back to the defaults (if
nothing was ever signed) or the tightest settings (busy times only, read only,
nothing in), says why in `status` and the log, and stays there until a device
signs new ones.

**Known limits.** Delta passes the settings on, so it can hold back newer ones
(the workspace keeps the last it took) or show devices a version higher than
the one in force, so that what they sign is refused as older. Both only stop
changes; neither lets more cross. Delta Host pins the owner key from the first
request it sees (on a new server, during setup).

| Group | Setting | New workspace default | work | hgc |
|---|---|---|---|---|
| **Model** | Provider, key, models | Its own key | Work key | Personal key |
| **Sources** | Which are on, and each one's options | None | Slack, Gmail, Calendar, Linear, Zendesk, Zoom | Gmail, Calendar, transcripts |
| **What Delta's model sees** | Busy times only; cleaned labels; cleaned answers | Cleaned labels | Cleaned answers | Cleaned answers |
| | Names that may cross | Coworkers | Coworkers | Board and members |
| **Where it shows** | App, website, watch, notifications, lock screen | App and website | All but the lock screen | All |
| **Speaking** | Speak workspace content aloud (watch, phone) | Off | Off | On |
| **Attention** | Channels it may use (interrupt, glance, evening review), and its share of the 3 interrupts a day | Glance and evening review only | Glance, evening review | All three |
| | Hours it may surface things | Any time | Weekdays 8–6 | Any time |
| **What it may do** | Read only; draft (you send); act after asking | Read only | Draft | Draft |
| **Keeping** | How long Delta keeps sealed items (no limit, or a number of days); how long the workspace keeps its data | no limit; the source's own history | no limit | no limit |
| **Digest** | When it runs | Before the morning brief | 06:40, 12:00 | 06:40 |

**Who enforces what:**
- **The workspace enforces** what crosses to Delta, names, and what it may
  do. Delta enforces where things show, speaking, attention and keeping.
- **Loosening must come from you.** A change that lets more reach Delta's
  model (busy-only → labels → answers, more names, more actions) is signed
  by one of your enrolled devices. The workspace rejects changes that only
  the server signed. Tightening is accepted from either side.

## Hub and spoke

There is one main server, **Delta (the hub)**. Everything else connects to it,
and only to it:

```
                     ┌──────────── Delta (hub, home server) ────────────┐
                     │ the main agent and model, the planner, briefs,   │
                     │ attention; stores and relays sealed ciphertext   │
                     └──────────────────────────────────────────────────┘
          ▲ interfaces                          ▲ workspaces (spokes)
   ┌──────┴───────┬──────────┐        ┌─────────┴──────┬────────────────┐
 phone app     website    (watch,    hgc            work            (more)
 display, chat, display,   via the   (home server)   (work laptop)
 phone tools    chat       phone)
 (alarms, ...)
```

- **Interfaces** (the phone app, the website, the watch through the phone)
  are ways to see and interact with the hub. They show information, take
  input, and decrypt sealed content for display. The phone also gives the hub
  tools of its own (alarms, timers, phone settings), as it already does.
- **Workspaces are spokes.** Each one talks only to the hub. Workspaces
  don't know about each other, and nothing crosses between them directly.
  Reasoning across workspaces ("does the HGC board meeting clash with the
  work offsite?") happens only at the hub, on for-Delta parts.
- **A workspace never uses the hub's tools directly.** When it wants a
  personal action (a calendar hold, a reminder, a phone alarm before an early
  meeting), it asks the hub. The hub applies its own rules and the
  workspace's "what it may do" setting.
- **Connections only go toward the hub.** A spoke keeps one WebSocket open
  to the hub (`/api/spoke/socket`, protocol v2): a version handshake, then
  every message answered on it, several at once; the wait for its questions
  still takes up to 25 seconds. The hub never connects in, so the work laptop
  needs no open port. Where the hub (or a proxy in front of it) won't take a
  WebSocket, the same messages go over HTTP (`/api/spoke/*`) and the socket
  is tried again ten minutes later. The pairing is checked on every message,
  so a removed workspace is cut off at once.
- **Records are numbered.** Delta confirms the last batch it has, and the
  workspace says the last one Delta took each time it waits for news. When
  Delta has less (it lost some), it asks for everything again; that send's
  first batch says so and replaces what Delta had from the workspace.
- **The protocol** between hub and spokes:
  - A spoke pairs with a code made for it by name (Settings → Workspaces →
    Add a workspace), as kind `workspace`. That code pairs only that
    workspace, and the pairing can register only under that name. Its token reaches only `/api/spoke/*`, and only a
    workspace's token reaches those (`DeviceAuth`).
  - Each spoke has its own P-256 (ECDSA) identity and signs what it sends
    (`delta-spoke-v1`: registering, answers). The pairing token only opens
    the connection.
  - Built so far:
    - `register`: the name and key; a new key waits for approval.
    - `next`: the questions.
    - `answer`: the cleaned part and the sealed part, signed.
    - `directory`: the device keys, to seal for.
    - `settings`: as the user signed them.
  - Answers go through an outbox in the workspace (`workspace.db`), sent
    again until the hub takes them.
  - Still to come with digests: `Digest`, `Update` and `Delete`, replayed
    from a cursor after time offline. Deletes will be tombstones, so an item
    removed in a workspace disappears from the hub too.
  - Every object carries its audience: `model` (for Delta) or `owner`
    (sealed, encrypted to the devices).
  - Each side enforces its own policy: the spoke its cleaning, the hub
    its storage and display. Removing a workspace cuts it off, and the hub
    deletes everything it sent.

## Running workspaces (several per machine)

A workspace is the Delta codebase started in workspace mode with a name:
`Delta.Agent.exe workspace --name hgc`. Any number can run on one machine,
alongside the hub or not, and each instance is separate:

| Per instance | Where |
|---|---|
| **Data** (SQLite, captures, audit log, its own copy of sources' state) | Server: `<data>\workspaces\<name>`. Laptop: `%LOCALAPPDATA%\DeltaWorkspace\<name>` |
| **Definition and settings** | `workspace.json` in that folder; loosening is signed by a device (above) |
| **Secrets** (model key, app passwords, Slack and Linear tokens, the iCal address, the identity key) | DPAPI-protected files in that folder, with the instance name as extra entropy, so one instance can't open another's by accident |
| **Process** | Server: a Windows service per workspace, `DeltaWorkspace-<name>`. Laptop: started at sign-in (the person's Run key), and kept running by a small keeper process |
| **Commands** (on its own machine, no web page) | `Delta.Agent.exe workspace --name <name>` with one of `pair --hub <url>`, `set-key`, `set-model <model> [cleaner]`, `status` (its fingerprint, the encryption ID it trusts, approved or not, its settings), `audit [n]` (what crossed to Delta and the questions that asked). The log is `workspace.log` in its folder |
| **Identity and pairing** | Its own key pair and its own pairing with the hub |

**Isolation on one machine:**
- **On the server,** each workspace service runs as its own virtual
  account (`NT SERVICE\DeltaWorkspace-<name>`). Its data folder is
  restricted to that account, SYSTEM and administrators, and owned by
  administrators, so other workspaces and Delta can't read it. Each service
  gets only the secrets in its own folder (DPAPI for the machine, with the
  workspace's name as entropy). DPAPI's machine scope means any account on
  the machine could open them, given the files: the folder's access list is
  what keeps them in (the `workspace` commands that set secrets run as an
  administrator, and the service has to read what they wrote).
- **Delta runs as its own account too** (`NT SERVICE\Delta`), with only the
  access it needs, so that a Delta something took over can't reach the
  workspaces on the same server. `install-service.ps1` sets it on every run
  (an older install, which ran as LocalSystem, is moved over):
  - `<apps>` (Delta's app, the workspaces' app, the bridge): Administrators
    and SYSTEM change it, everyone else reads it. Windows' default there lets
    any account add files, and Host and the bridge run from it as LocalSystem.
  - `<data>`: Delta's, apart from `workspaces\` (each
    workspace's folder is its own), `host-private\` (what Host trusts: the
    owner key it pinned, the requests it did), `backups\` (Delta's database
    copied before a move into a workspace, so that workspace's data) and
    `bridge\` (the message bridge's sessions; Delta reads `bridge-key.txt`
    only). In `host\`, the queue Delta shares with Host, Delta writes
    requests but can't replace the folders, and Host refuses them if they're
    links, so it can't be made to write or delete as LocalSystem anywhere
    else. `machine\` (the GPU's turn) is Delta's and every workspace's.
  - The wake-word training's folder (`WakeWordWork`): Delta writes it, but the
    Python in it (`.venv` and the folders its packages load from) is read
    only to everyone but administrators, because the workspaces run that
    Python to transcribe. Each workspace keeps Whisper's models in its own
    folder (`TranscribeCache`), not in the cache Delta writes.
  - The event log source (`Delta.Agent`) is made by the script, since Delta's
    account may not.
  - The script warns when its own folder (the repository it publishes from)
    can be changed by every account, as it can on a drive with Windows'
    default access: Delta could change what it publishes next.
- **On the laptop,** workspaces run as the user, so workspaces are
  separated by folder and DPAPI entropy, not by account. That's enough for
  the risk there: what matters is that nothing leaves except through each
  workspace's own cleaning.
- **Install:** `install-workspace.ps1 -Name hgc` (as Administrator, on the
  server) publishes to `<apps>\workspace-app`, shared by every workspace
  and separate from Delta's `<apps>\app` so redeploying one doesn't stop
  the other. It makes the folder and its access list, and runs the service as
  its own account. On a laptop, use DeltaWorkspace.exe ("On a laptop", below).
- **Then, once:**
  1. On the website: Settings → Workspaces → **Add a workspace**, with its
     name. On the machine: `workspace --name <name> pair --hub https://delta.example.com`
     (on Delta's own machine, `--hub http://localhost:5180`) and type the
     code, letters and all (`123456-ABCDE-FGHJK`). It prints the workspace's
     fingerprint. The letters are the **owner check**: made on your device
     from the owner key it trusts and the workspace's name (PBKDF2, 600,000
     rounds, 50 bits). The workspace trusts the owner key Delta shows it only
     if it matches, so Delta can't give a new workspace an owner key of its
     own. A code without them is refused; a workspace paired before has it
     set with `workspace --name <name> owner-check <letters>` (the letters
     from a new code made for it). Delta Host adds the check itself, from the
     owner key it pinned. `status` shows the owner key's fingerprint and
     whether it matches.
  2. On the phone (Settings → Devices and encryption) or the website (Settings →
     Workspaces): approve the workspace after checking the fingerprint
     matches.
  3. Then its **Connectors** (same places): its model key, its mailboxes,
     Home Assistant, Monarch, Google Maps and the message bridges. Each is
     encrypted on the device for the workspace and tried there before it's
     kept (see "Connectors are the workspace's own").

## On a laptop: DeltaWorkspace.exe

`src/Interfaces/Desktop/build.ps1 -Workspace` makes `src/Interfaces/Desktop/dist/DeltaWorkspace.exe`: one file
(about 68 MB, with .NET in it) that needs neither the repository nor, in a
folder of your own, an administrator.

- **Delta Setup installs it** ([install.md](../operations/install.md)) where
  you choose (`%LOCALAPPDATA%\DeltaWorkspace\app` to start with), and records
  it in Settings → Apps. Opened before that, it offers Setup. Each workspace's
  data is in `%LOCALAPPDATA%\DeltaWorkspace\<name>`, wherever the program is.
- **Opened,** it asks for the workspace's name, Delta's address and the code
  from Settings → Add a workspace. It pairs, and starts the workspace.
- **Opened again,** it shows each workspace there: running or not, approved
  or not, what's next, and its fingerprint to compare when you approve it. It
  also offers **Remove from this computer** (its data and keys too; the
  program stays until Setup removes it).
- **It runs with no window:** the person's Run key starts
  `DeltaWorkspace.exe keep --name <name>` at sign-in. That keeper starts the
  workspace and starts it again when it ends: at once after a setup change,
  else after 10 seconds, waiting longer each time it fails soon after
  starting, up to 5 minutes. A sign-in task could need an administrator.
- **Its settings are its own** (`src/Core/Delta.Workspace/app/appsettings.json`):
  nothing of the household's, and not even who you are: your name, the names
  and addresses that are yours and your time zone come from Delta with each
  context (`WorkspaceUser`, kept in its config). It writes them, and the desks
  (`specialists`), next to the program.
- `DELTA_WORKSPACE_HOME` installs into another folder, and nothing starts at
  sign-in: for trying it out beside an installed one.

Its engine starts once it has a Claude account, with nothing connected yet: it
keeps notes, remembers what it's told, and answers from that and the web. With
nothing to read, it makes no model calls of its own (checked: a run of several
minutes made none). Each connector adds what it reads.

It isn't signed, so Windows may warn the first time (More info, then Run
anyway), and a company's security software may stop it.

## A company's Claude (Microsoft Foundry)

A workspace's Claude account is an Anthropic key, or a company's Microsoft
Foundry (`FoundryAccess`, `ClaudeAccess`). It's chosen on its page, Model and
desks → Claude account, on the website or the phone:

- **Where:** the Foundry resource's name, or its address. The key only ever
  goes to `https://<resource>.services.ai.azure.com`.
- **Sign in:** with the resource's API key, or with the Azure account signed in
  on the workspace's computer (`az login`, or Visual Studio). That account needs
  the Cognitive Services User or Foundry User role on the resource. A workspace
  that runs as a service has no such account, so it needs a key.
- **What each model is deployed as.** The engine names models as Anthropic does;
  the names are changed on the way out. One that isn't deployed is replaced by
  the next one up, or the next one down.

Each deployment is asked for a word before any of it is kept. Choosing one kind
of account forgets the other's key. A gateway in front of Foundry (another
address) isn't supported.

**Or as Claude Code on its computer is set up** (`ClaudeCodeFoundry`): nothing
is typed or copied. The workspace reads Claude Code's Foundry settings each time
it makes a client, the way Claude Code does:

- **Where it reads:** Windows' environment as it is now (the person's, then the
  machine's); then the `env` block of Claude Code's `settings.json`
  (`CLAUDE_CONFIG_DIR`, else `%USERPROFILE%\.claude`); then the company's managed
  settings (the `Policies\ClaudeCode` registry value, then
  `C:\Program Files\ClaudeCode\managed-settings.json` and its
  `managed-settings.d`). Each overrides the one before, and an empty value
  unsets one.
- **What it reads:** `ANTHROPIC_FOUNDRY_RESOURCE`, or `ANTHROPIC_FOUNDRY_BASE_URL`
  when that's Foundry's own address. Sign-in is `ANTHROPIC_FOUNDRY_AUTH_TOKEN`
  (read again for each request), else `ANTHROPIC_FOUNDRY_API_KEY`, else the
  Azure account. Deployments come from `ANTHROPIC_DEFAULT_HAIKU_MODEL`,
  `_SONNET_MODEL` and `_OPUS_MODEL`.
- **A model those don't name** is tried under its own name (`claude-sonnet-5-5`,
  …) when it's set up, and kept only if it's deployed so.
- **Refused:** a gateway, or `CLAUDE_CODE_SKIP_FOUNDRY_AUTH`, and a workspace
  that runs as a service (it has no Claude Code settings of its own).

If Claude Code's settings can't be used later, the workspace's page says why,
and its engine waits.

## The work sources

Google's own sign-in is used for the work account only, through Google's
Workspace MCP servers (below). Elsewhere Delta still avoids Google OAuth (see
[delta.md](delta.md#contacts-and-email-no-google-sign-in)).

### Google, through its MCP servers

Decided 2026-12-17. The work account doesn't offer a calendar's secret iCal
address, and Google's Workspace AI Tools Addendum (from February 1, 2027)
requires AI tools to reach Workspace data through Google's own MCP servers.
- **The client:** the user's own, from Google's "personal mode onboarding"
  (a Desktop OAuth client, marked as for an AI agent): no app review, works
  only for that account. Its id and secret are typed on the website or the
  phone, sealed for the workspace, and kept as its secret `google-client`.
- **Signing in**, two ways, by the kind of client (kept with it):
  - **Web application** (from any device): `google-start` with Delta's
    `https://…/api/google/callback` (the client's Authorized redirect URI).
    The device opens Google's page; Google sends the browser back to Delta,
    which keeps the code for the device that started it (`/workspaces/{name}/
    signin/expect`, `…/signin/code`, the same relay as Monarch's). The device
    seals it on to the workspace (`google-complete`). Delta can't use the
    code: only the workspace has the verifier (PKCE) and the client's secret.
  - **Desktop app** (on the workspace's computer): `google-start`, then the
    workspace listens on 127.0.0.1 (a plain socket: no admin rights) and opens
    Google's sign-in in its computer's browser; `google-status` says how it
    went. Read-only scopes: `gmail.readonly`, `calendar.events.readonly`,
  `calendar.calendarlist.readonly`, `drive.readonly`, `documents.readonly`
  (and `openid email`, for whose it is). The lasting sign-in is its secret
  `google-refresh`. Once signed in, each server is tried, so what the
  organization allows shows at once. Signing out revokes it at Google.
- **Reading** (`GoogleSource`): the workspace's agent gets the tools of the
  Gmail, Calendar, Drive and Docs servers that Google marks read only
  (`readOnlyHint`), as `gmail_*`, `calendar_*`, `drive_*`, `docs_*`, listed
  again every 30 minutes. It reads live when it answers; what comes back is
  only in that answer (sealed for your devices). Nothing is fetched in the
  background or kept, which keeps it inside the addendum (derived data no
  longer than 30 days, nothing after disconnecting, no training).
- **When the sign-in stops working** (Google turns the refresh token down:
  expired, revoked, the client deleted): the workspace tells Delta
  (`needs`, `signin:google`), checked every 3 hours and whenever it's used.
  Delta alerts the user's devices once and shows it in the settings check
  until the workspace says it's fine again. "Sign in again" on the Google
  connector (website or phone) reuses the kept client: with a Web client
  that's from any device, end to end encrypted as every setup is.
- **Transport:** MCP Streamable HTTP (`McpHttpClient`): JSON-RPC posts with
  the access token, answered as JSON or server-sent events.

### The other sources

| Source | How | Needs |
|---|---|---|
| **Gmail, Calendar, Drive, Docs** | Google's MCP servers (above) | The organization allowing the user's own client |
| **A calendar with an iCal address** | Its secret iCal address, read only (`IcalCalendar`). Not the work calendar: the work account doesn't offer one | The address |
| **Slack** | A Slack app you create, with a user token (`im:history`, `channels:history`, `groups:history`, `mpim:history`, `search:read`, `users:read`) | Nothing: you can create apps |
| **Linear** | Personal API key | Nothing |
| **Zendesk** | The notification emails Zendesk sends you (assigned, updated, SLA), read through IMAP, like carrier emails. An API token later, if an admin will make one | Nothing extra |
| **Zoom** | Transcripts (`.vtt`) dropped in a watched folder, and the meeting-summary emails Zoom sends, if those are on | Nothing |

Azure is left out: it's the company's infrastructure, not a source of the
user's work.

## Converting HGC into a workspace

**Delta's engine in a workspace.** A workspace runs Delta's own code on its
own `delta.db` (`WorkspaceEngine`):
- **Options:** Delta's defaults from its app's `appsettings.json` (the
  models), who you are as Delta sent it (your name, aliases, addresses and
  time zone, from Delta's `setup.json`), and every connection replaced by the
  workspace's own. It gets none of Delta's calendars, mailboxes, lists or shared
  calendars.
- **Secrets:** read from its DPAPI store (`DeltaOptions.UseSecrets`), never
  from files.
- **Background work:** only mail triage (what needs a reply, commitments,
  meeting notes), notes processing and loop merging, and its texts when it
  has the message bridges. Nothing that notifies or touches the house runs
  there yet (Personal brings those, step H1; they follow its Home Assistant
  choices below).
- **The agent's tools:** Delta's own chat tools, limited to an allowlist of
  those that read:
  - the calendar
  - the three mail tools
  - open loops
  - trips
  - the note tools

  Any other tool is refused.

**Connectors are the workspace's own**, set up on the website or the phone
(Settings → Workspaces → Connectors, or Settings → Devices and encryption → Connectors).
Each request is sealed on the device for the workspace and signed, so the
passwords, tokens and cookies in it pass through Delta unread
(`WorkspaceSetup`). The workspace tries it, keeps it, answers sealed for your
devices, and restarts to use it. (`connect-mail` and `connect-ha` still work
on its machine.)
- **Model key:** its own Anthropic key, tried once.
- **Calendar (iCal address):** a calendar's secret address in iCal format
  (`ical-save`, `ical-remove`), read first (it has to give a calendar), then
  kept as its secret `ical-<name>`; never said back, logged or put in an error.
  Whose it is: yours, someone else's (shared, for planning with them), or
  birthdays. Its engine reads it as `ical:<name>` among its calendars
  (`IcalCalendar`, `IcalFeeds`): read at most every 5 minutes, the last copy
  used for a day if it can't be reached. Repeating events are expanded on
  their own zone's clock (RRULE with BYDAY, BYMONTHDAY, BYMONTH, BYSETPOS,
  COUNT, UNTIL), with EXDATE, RDATE, moved and cancelled occurrences, and
  without meetings the calendar's owner declined. Read only: events are
  never added to one.
- **Mail:** IMAP with an app password, checked by signing in. Then which
  folders it reads (Gmail labels are folders; not Sent, Drafts, Trash, Spam
  or All Mail). Each extra folder is its own mailbox entry, `name-folder`,
  with the same password; the first one chosen also reads Sent, and a
  message in two of them is read once.
- **Home Assistant:** its own token, ideally for a separate non-admin user
  (the workspace never uses Delta's). Tried first: it answers with what the
  token can see, and you choose:
  - each calendar: yours, someone else's (whose), birthdays, or not read;
  - to-do lists, each by the name its model uses;
  - the people whose coming and going it follows (`PresencePeople`: only
    they count for "nobody home");
  - whether it runs the house (`HomeControl`: Home Assistant's Assist tools,
    so what HA exposes to Assist, and the house checks: batteries, doors,
    lights left on). Off for a workspace whose HA is only for its calendars.
- **Monarch:** the workspace registers with Monarch and keeps the PKCE
  verifier. The device opens Monarch's sign-in; Monarch sends the browser
  back to Delta's own `/api/monarch/callback` (the address Monarch approved),
  and Delta keeps the code for the device that said it was waiting for that
  sign-in (`MonarchRelay`, 15 minutes, once). The device seals the code on to
  the workspace. Delta can't use the code: only the verifier can. Then which
  accounts it reads (`MonarchAccounts`): with only some, it keeps only their
  transactions and doesn't read the household's budget.
- **Google Maps:** an API key, tried on one short route. It needs the Routes
  API, Places API (New) to find places by name, and Maps Static API for the maps.
- **Local model:** Ollama's address and a model there (`local-probe`,
  `local-save`). A Sealed workspace's must run on its own machine
  (127.0.0.1 or localhost), checked when it's set and again when it's used.
  Its own "in" is a setting (see below).
- **Message bridges** (Google Messages, Messenger): the bridge on the
  workspace's machine (one per machine). The workspace claims it; from then
  on the bridge keeps their messages in `outbox.json`, numbered, and the
  workspace fetches them (`BridgePuller`) and says when it has them. They
  never reach Delta, and the workspace still only connects outward.
  Re-pairing Google Messages shows the emoji on the device; Messenger's login
  is on the phone, and its cookies go sealed to the workspace. Removed, what
  still waits goes to Delta.

**HGC in Delta's config:**
- Its mailbox and `calendar.jordan_hillsidegardens_org` leave Delta's
  `setup.json`.
- `jordan@hillsidegardens.org` is one of your email addresses (`You.Emails`), so mail from it is still the
  user's own and mail to it isn't waiting on someone else.
- The council's calendar stays personal. It is no longer checked against
  HGC's (that check returns with digests, step 5).

**Moving the existing data** (`import-delta`): moved each row by its own
mailbox, message, note or calendar event, and kept with Delta what joins
across workspaces (insights, merges across the line). It ran once, in
December 2026, and was removed with Delta's own engine (see
[data.md](data.md)): no install keeps a workspace's data in Delta any more.

**New notes for HGC** (built): on the website and the phone, a note, photo,
file or recording can be saved to the HGC workspace instead of to Delta. The
**Save to** choice appears only when there is a workspace that this device can
send to. The device seals the note for the workspace's receiving key and signs
it. Delta relays only ciphertext, and the workspace adds the note to its own
notes, where it is transcribed, read and turned into loops with its own key
(see [sealing.md](sealing.md), "Sealed for a workspace"). Delta's own notes
list doesn't show it.

What has to keep working through for-Delta data instead of raw data comes
with digests (step 5). Until then, Delta asks the workspace (`askWorkspace`):
- **Conflicts and the schedule:** HGC busy blocks reach the planner,
  double-booking, travel time and the brief as for-Delta items.
- **The council's calendar against HGC's:** run in the workspace, which is
  then given the council's calendar, so the titles stay out of the model.
- **Threads across accounts:** a HGC email answered from personal Gmail
  (matched by `In-Reply-To`) belongs to HGC. The personal reader passes
  such replies to the HGC workspace instead of reading them.
- **People who are in both** (a board member who is also a friend): the
  personal contact stays personal, and HGC knows them by their role there.
  Neither side copies the other's notes about them.

## Build order

1. **The trust layer in Delta** (built): device keys and enrollment (with
   device-signed approval and a recovery key), the sealed store (ciphertext
   only), refs that the clients decrypt (website, phone, watch through the
   phone), workspace identities and signatures, the phone's tripwire and the
   canary test.
2. **The workspace runtime** (built): workspace mode in the Delta codebase (several
   named instances per machine, `install-workspace.ps1`), the
   inbox and outbox, pairing, `askWorkspace`, the cleaner and allowlist
   gate, the audit log, settings with device-signed loosening.
3. **HGC as the first workspace,** since everything it needs already exists
   (IMAP, the calendar, notes), including moving its existing data.
4. **Work on the laptop** (built: the company's Claude through Foundry,
   `DeltaWorkspace.exe`, its engine on only a Claude account, the calendar by
   its iCal address). Work questions take one route: you ask Delta, which asks
   the work workspace (`askWorkspace`); the full answer comes to your devices
   as a sealed card, so the company's Claude is used only for the work part.
   Still to build: Gmail (IMAP), Slack, Linear, Zendesk through its emails,
   and Zoom through the folder and emails.
5. **Digests in the planner, briefs and notifications,** per each
   workspace's attention settings.

## Open questions

- **Work calendar:** settled. The work account doesn't offer the secret iCal
  address, so the work calendar comes from the invitations in work Gmail (IMAP).
