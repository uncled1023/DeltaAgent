# Building the orchestrator: the plan, and where it stands

How [orchestrator.md](orchestrator.md) gets built. All of it gets built; the
order exists only so nothing the user relies on breaks along the way.

Each stage ends with every test passing, and with tests for what the stage
added. Tick an item when it's committed. Deploys happen at the milestones
marked **deploy**, and only after asking.

## A. Labels and the gate

Every value that can reach a model carries a label, and every model call goes
through one gate.

- [x] **A1. The types** (`Compartments/`):
  - `Label`: a set of compartment parts, such as `personal`, `hgc`,
    `work:structure`, `work:cleaned` or `delta`.
  - `Labelled<T>`.
  - `Clearance`.
  - `Prompt`: labelled parts; its label is the union of its parts.
  - `Owners`: which compartment owns a mail account, a calendar, a source
    (texts, notes, Monarch, Home Assistant). Today: personal and HGC, from
    the options.
- [x] **A2. The gate** (`ModelGate`). Every model call goes through it:
  - `Quarantine.JsonAsync`;
  - the chat agent;
  - the brief writer;
  - `TopicManager`;
  - the workspace model.

  The system and user text become a `Prompt`. A part whose label isn't
  cleared for that model throws `NotClearedException` and is logged; nothing
  is trimmed.
- [x] **A3. Label every call site** (28 quarantine jobs, chat, briefs,
  topics). Each label comes from the data's owner. A job that mixes sources
  carries the union. *Done 2026-12-14 (380d214). Jobs that mix sources, or
  whose rows don't yet say their owner, are labelled `Owners.All`
  (everything this process reads): that over-claims, never under-claims. B1
  makes them exact.*
- [x] **A4. Tests:**
  - the gate refuses an uncleared part;
  - every mixed job (reflection, desks, self-tuning) carries the labels of
    what it read;
  - a workspace's model refuses Delta's data unless it may come in.

## B. Global ids and records

- [x] **B1. Owners on items.** An `owner` column on loops, emails, bookings,
  captures, packages, mail notices and insights, filled in from `Owners`.
  `ItemId` is `{owner}:{kind}:{id}`. *Done differently: owners are worked
  out by `Owners` in the projectors (from the account, calendar or this
  process), so no columns were needed. Notes are this process's own until
  they move with their workspace.*
- [x] **B2. Record types and the picture store** (`picture.db`):
  - each record: id, kind, owner, version, sequence, its structure, its
    content (with its label), a sealed card, updated, deleted;
  - per workspace: the last sequence received, and when it was last heard
    from.
- [x] **B3. Projectors in the engine.** One per kind. Each reads the engine's
  tables and publishes changed records (by hash) to an `IPictureSink`,
  in-process for now. The kinds: event, booking, loop, person, message,
  notice, package, note, activity, insight. *Done 2026-12-14. Still to add
  (stage D2): sent mail as message records (only received mail is stored
  today), and people seen in mail and texts as well as contacts (C4).*
- [x] **B4. The match key and tokens.**
  - The match key is made on a device, then sealed for each workspace and
    device.
  - Tokens are made for addresses, numbers and message ids.
  - The orchestrator side never reads the key.
  - *Tokens done 2026-12-14 (`MatchTokens`). Left: the key is still made on
    Delta's own engine, which is fine while Personal runs there; it moves to
    being made on the phone and sealed to each workspace with F3's setup
    channel, before H.*
  - *Done 2026-12-14: the first approved device (website or phone) makes it
    and keeps it on Delta sealed for every approved device
    (`MatchKeyShare`, `/api/match-key`); Delta never opens it. Any approved
    device seals it again when the devices change, and makes a new one if its
    sealer is revoked. Each workspace says which key it has when it connects
    (its id, an HMAC that says nothing of the key); a device sends the key
    to any with another (`match-key` over the setup channel, once an hour at
    most), and it restarts so every token is made with it. Delta's own
    engine gets it with a device's signature (`/api/match-key/engine`) while
    it's Personal; with H that becomes the Personal workspace's setup
    channel.*
- [x] **B5. The link's faults, fixed (audit of 2026-12-15).**
  - *The publisher never waits on itself: Delta asking for everything only
    sets a flag (`Publisher.Reset`), taken on the publisher's next round, so a
    link reopening mid-send can't hang it.*
  - *A batch is kept (`PendingBatches`, `PendingRecords`) until Delta's answer comes, and sent
    again exactly as it was; Delta tells a batch with its number but other
    records (`BatchHash`) and asks for everything.*
  - *One record Delta can't take (a kind it doesn't know, text from a Sealed
    workspace, a label it may not hold) is skipped, not the batch: the rest is
    taken, `skipped` keeps why (never what), the settings check shows it with
    "update them", and everything is asked for again once Delta could take it
    (a kind it knows now, or the workspace made Open).*
  - *A projector that's gone (a newer version without it) has its records
    taken away.*
  - *A Sealed workspace's ids and structure say nothing: an id made from
    content (an event's title, a `named_` person, a raw Message-ID) is sent as
    `o-` and an HMAC under a key only the workspace holds (`id-key`,
    `OpaqueIds` in publish.db); a `key` field is a token; any other string in
    structure is a word, number, date, token or its own item's id, or it isn't
    sent. Delta skips what doesn't fit. A command on an opaque id is applied
    to the item it stands for. Switching between Open and Sealed sends
    everything again under the new ids.*

## C. The orchestrator reads the picture

- [x] **C1. Pages from the picture, with global ids:**
  - Today, the schedule, loops, the review, trips, packages and the offline
    snapshot;
  - the API takes global ids (old numeric ids still work during the change);
  - the website and the phone are updated;
  - sync ops use global ids.
  - *Done 2026-12-14.* `LoopsView`, `PackagesView` and `InsightsView` merge
    Delta's own engine's items with the other workspaces' from the picture;
    every row has `gid` and `workspace` (another workspace's has no `id`) and
    `pending` while a command is on its way. Bookings have a `Key` (number or
    gid); trip notes name bookings by key. The schedule and Today add the
    others' events and bookings; the evening review and Delta's closures take
    any workspace's items, and their buttons send commands (new verbs: `later`
    for loops and insights, `edit` and `remove` for bookings). Sync ops and the
    offline snapshot carry gids; the phone's changes, overlay, pages and deep
    links use them. Another workspace's item has no quote, history, talk or
    correction here: those stay in its workspace.
- [x] **C2. Checks across workspaces on the picture:**
  - conflicts, away, travel time, the council's calendar;
  - deliveries while away, birthdays, needs before a meeting, lodging;
  - trips put together from every workspace's bookings.
  - *Mostly done 2026-12-14 (`Others`): conflicts, away, travel time, the
    shared calendars, lodging, check-ins, needs ahead and the review digest
    run on Delta's own calendar and bookings plus the other workspaces'; every
    trip (`Itineraries.Trips`) and every notice list (`MailNotices.Recent`,
    Open workspaces only) includes them. A Sealed workspace's read "Busy
    (Work)" and "Work flight". `Owners.All` claims what the picture holds, and
    content Delta may no longer see is dropped from it.*
  - *Birthdays and needs done 2026-12-14: Delta's engine takes the
    directory like a workspace (`OwnDirectory`), so lookups, lists and chat
    know every workspace's people; a check that raises a birthday uses only
    its own cards (the workspace that has the person raises it), and one
    insight key shows once. Person records carry each workspace's needs;
    Delta raises another workspace's before a meeting on a calendar not its
    own. Calendar history comes with every workspace's activity (C5).*
- [x] **C3. Attention.** Engine services publish candidates and never write
  the outbox.
  - Delta's attention service owns the outbox, the caps, quiet hours,
    "later" and the review.
  - Insights are keyed by global id and resolved by whoever reported them.
  - *Workspace half done 2026-12-14: a workspace's outbox goes as `notify`
    candidates (`OutboxProjector`); `Attention` on Delta shows each once,
    nudges through Delta's caps (waits when they say not now, gives up after
    12 hours), and a Sealed workspace's says only that it has something.
    Left: Delta's own engine services still write the outbox (they move with
    H), and resolving insights by global id (D).*
  - *Done 2026-12-14: insights resolve by global id through the commands (D).
    Once Personal's move runs, Delta has no engine, so every engine service's
    outbox is a workspace's and reaches the user only as candidates. What
    still writes Delta's outbox is Delta's own: Attention itself, the
    phone's commands, the wake word trainer and Proactive. The move leaves
    Delta's outbox with Delta, so nothing is sent twice. The user also sets
    how much each workspace may interrupt (Settings → Workspaces →
    Attention): at most a nudge through the caps, or only quietly.
    `Attention.Cap` applies it.*
- [x] **C4. The people index:** person ids from tokens, matches confirmed on
  the Notebook, the directory sent down, profiles composed.
  - *Done 2026-12-14.* `PeopleIndex` (picture.db) joins person records on a
    shared token, a plain address or number (from content Delta sees), the
    user's own card, or the user's say; a name alone is only offered ("The
    same person?" on the Notebook's People tab and the phone's People page).
    A group keeps the oldest person id its records had. Person records carry
    each workspace's kept facts and what's going on (content) and their
    counts (structure); people known only from notes get a record too.
  - Workspace settings have "in"; `GET /api/spoke/context` sends the
    directory (one card per person, put together from the other
    workspaces) to those that may receive it; the workspace's contacts look
    it up after their own and never publish it back.
  - Profiles (`IPeopleElsewhere`): each other workspace's facts in plain
    when its content reaches Delta, and from every workspace how much it
    knows and how many emails came from them (by token, within it). Chat's
    person notes include them.
  - Left for other stages: tokens join across workspaces only once they
    share the match key (B4); a Sealed workspace's notes are composed on
    the devices (E1).
- [x] **C5. Patterns** from activity records.
  - *Done 2026-12-14.* Delta's `Patterns.Recompute` reads its own activity and
    the other workspaces' (`IOtherActivity` on `Others`): an Open one's with
    what it was about, a Sealed one's as structure with the workspace as its
    subject ("Work"), so a pattern says when, never what. Each workspace's
    calendar history comes in as its activity, which closes C2's last item.

## D. Commands and the rules that cross workspaces

- [x] **D1. `IWorkspaceLink`**, implemented in-process:
  - commands, context, jobs, ask, tool, gather and fetch;
  - every command is safe to apply twice.
  - *Commands done 2026-12-14, in-process and over the wire at once:
    `CommandApplier` in every engine (loops: status, snooze, due, deadline,
    edit, delete, separate, later; packages: picked up, hide; insights:
    react, later; bookings: edit, remove), each
    command applied once by id; `WorkspaceCommands` on Delta applies its own
    engine's items at once and queues a workspace's (picture.db) for its
    poll until it says they're done (7 days at most); `POST
    /api/items/{gid}/{verb}`.*
  - *Context done 2026-12-14: `GET /api/spoke/context` (versioned) carries
    each part the workspace's "in" setting lets in: the directory, How I
    work, About you, and busy times from Delta's calendar and the other
    workspaces' (titles only with "titles"). The workspace keeps what its
    own settings allow (`ReceivedContext`): its agent's instructions
    include How I work and About you under their labels, its checks take
    the busy times, its model's clearance follows its settings, and what's
    gathered claims the labels of what came in. Jobs done with E3.*
  - *Tool, gather and fetch done 2026-12-14, over the wire (`WorkspaceCall`
    on the ask channel, answered by the workspace's engine with a signed
    result, `WorkspaceCalls`): chat's `searchWorkspaces` fans out to every
    connected workspace at once (30 seconds each); an Open one answers with
    passages and their global ids, a Sealed one with kinds, times and scores
    only (Delta refuses anything else from it) and the passages sealed for
    the devices. `workspaceTools`/`workspaceTool` run an Open workspace's
    tools (reading ones unless it may act), `workspaceItem` fetches one
    item. Delta's own data is still searched by its own tools until H makes
    Personal a workspace, which then answers the same calls. Found on the
    way: a workspace's WebSocket that dropped with an error left its long
    poll running on Delta, which took the next question to the dead socket;
    now everything a dropped socket was doing stops.*
- [x] **D2. The rules:**
  - answered from another account; *done 2026-12-14: sent mail is kept
    (`SentMessages`) and published with what it answers; `CrossRules` on
    Delta matches it to an email waiting for a reply in another workspace
    (the same token, or the same plain message id) and sends `answered`,
    which marks the email replied and closes its loops;*
  - someone wrote in (touch); *done 2026-12-14: a message that came into one
    workspace referencing the message a waiting-on loop in another came from
    (the same token, or the same plain id), after the loop began, sends
    `touch`, which closes it as their answer would there. A name alone
    closes nothing;*
  - the same thing twice; *done 2026-12-14: other workspaces' events join
    Delta's through the calendar's own rule (the same title and start: one
    event on both calendars), and a Sealed workspace's copy is dropped when
    its title token matches (events carry one; it works across processes
    once the match key is shared, B4). The same email in two workspaces is
    one loop on the lists, and closing one (done or won't do) closes its
    twin;*
  - loop groups across workspaces; *Open ones done 2026-12-14: `LoopGroups`
    on Delta compares open loops from different workspaces by meaning, then
    LoopMerge's model check (claiming both workspaces' labels), and keeps the
    pairs in picture.db. A group is one row on the loops page, its other
    workspaces' loops among its places ("In HGC"); closing one closes the
    rest. Workspaces whose mail Delta reads itself are left to LoopMerge.
    Sealed ones done too: a Sealed workspace may receive your open loops
    (the new "loops" part of what comes in, off by default); `LoopLinks`
    there links its own to them by meaning and its own model check, and
    publishes "related to your loop 88" unless only busy may cross; Delta
    groups what it's told. Where links may not cross, the device shows the
    link once sealed cards exist (E1);*
  - re-checks; *done 2026-12-14: "not for me" on a loop in one workspace (or
    agreeing with Delta's closing one) makes `CrossRechecks` on Delta find
    the most similar open loops in the other Open workspaces and send each
    `recheck` with the user's judgement; that workspace's review asks its
    model again with the judgement first, and closes what isn't the user's
    for the evening review. Sealed workspaces re-check their own;*
  - "separate". *For groups, done 2026-12-14: Separate on one of a group's
    places (website and phone) takes it out on Delta, never grouped with
    those again; within a workspace it's still the `separate` command.*
- [x] **D3. Fix the existing HGC import**: merges and conflicts stay with
  Delta, and ids are global.
  - *Done 2026-12-14: insights (conflicts and travel warnings among them)
    stay with Delta, whose checks keep them; a merge across the line becomes
    a loop group on Delta, each loop staying with its source; loops and
    notes keep their numbers, an item that becomes the workspace's moves to
    its new global id in Delta's picture.db, and the workspace's feed takes
    over its records. Not run: the real move waits for G (ask first).*
- [x] **D4. Commands that fail, and rules that find the same again
  (audit of 2026-12-15).**
  - *A command the workspace couldn't do just now (its engine down, an
    error) stays pending and is handed out again after 1, 2, 4… minutes (at
    most 30); one it can't do (the item gone, refused), or not taken in 7
    days, closes and Today shows it for a day ("Couldn't close a loop in
    Work"), in Delta's words. Delta's own rules' commands aren't shown.*
  - *A Sealed workspace says why a command failed only in fixed words, and
    never an exception's text; Open ones as before.*
  - *A done command stays pending until the records that carry it have come
    (the workspace says which batch, `seq`), so a closed item doesn't come
    back for a moment.*
  - *`CrossRules` doesn't send or count a command Delta already has (it
    used to wake every 5 minutes for the same ones); `CrossRechecks` sends
    loop text only to a workspace whose settings let others' loops in.*

## E. Composite outputs

- [x] **E1. Sealed cards** in records, opened on the device (seal.js and the
  phone). *(2026-12-14: a Sealed workspace's loop, event, booking, package, note,
  notice, insight and person records carry a card (title, who, where, from…) that
  it seals for the user's approved devices as it sends them (`CardSealer`, told
  who they are each time HubLink reads the key directory; not sent at all until
  then; all sealed again when the devices change, and every KeepDays/2 so Delta's
  copy never expires; with no limit, the default, they never expire at all). Delta keeps the envelope and the record names it by ref
  (`SealedCards.Ref`); a plain card, or another workspace's ref, is refused. The
  loops page on the website and the phone opens them, so "Something in Work" shows
  what and who on an approved device. Other views use them in E2.)*
- [x] **E2. Composites:**
  - cards (Today, loops, the review);
  - briefs (each workspace writes its part);
  - chat (sealed parts stored sealed, never shown to later turns);
  - notifications (text opened on the phone);
  - people's profiles. *(2026-12-14: Today's
  events and needs-you loops, the schedule, trips, the loops page and the review
  carry a Sealed workspace's card; an approved website or phone opens it for what,
  who and where (`seal.openCards`, `Sealed.OpenCardsAsync`), the widget only where
  that workspace may be spoken. Its notifications' titles are the card's ref,
  opened on the phone (the watch: only where it may be spoken). Briefs: each
  connected Sealed workspace writes its part on its own model (`BriefPartsAsync`),
  its cleaned line in Delta's facts and its full part a sealed card under the
  brief (chat and Today). Chat was already so (D1). A person's profile shows the
  Sealed workspace's card of them (what it keeps). Not built: a cleaned line per
  Sealed record for Delta (it has structure only, "Something in Work").)*
- [x] **E3. Jobs for Sealed workspaces:** "work this out with what you have",
  answered cleaned + sealed. *(2026-12-14: a job rides the ask channel
  (`PendingAsk.Job`: its kind and what Delta sends, each part an "in" part the
  workspace may receive, filtered on Delta and again in the workspace, each under
  its label in the workspace's prompt; the question is Delta's code's own words).
  `WorkspaceJobs` on Delta asks once per key in the background and keeps the
  answer, so a check never waits (no answer: again after an hour). Jobs: a
  double booking with a Sealed event (its cleaned line in the insight, its full
  answer the insight's card, opened on the devices), its part of the brief, and
  its side of a trip's notes (sent only the trip's window). The workspace's audit
  log keeps what each job sent. Not jobs yet: travel legs, needs before a
  meeting and patterns inside a workspace.)*
- [x] **E4. The audit log** of what crossed, readable on the phone. *(2026-12-14:
  the workspace's log also keeps what came in (the context's parts as it took
  them, notes from a device) and each job with what Delta sent. `AuditSealer`
  seals each day's log (today's and yesterday's, again when it changes or the
  devices do) as `{name}:audit-{day}`; `GET /api/workspaces/{name}/audit` lists
  them; the phone (Encryption → What crossed) and the website (Workspaces → What
  crossed) open them.)*

## F. Protocol v2 and setup

- [x] **F1. A WebSocket link** that the workspace opens. All the messages, a
  version handshake, numbered records, resend. *(2026-12-14: Delta's side is
  `SpokeApi` (every message, whichever way it came) with `SpokeSocket` on
  `/api/spoke/socket` and the old HTTP endpoints as the same calls
  (`SpokeEndpoints`). The workspace's `HubSocket` sends hello with its version
  and the last batch Delta took; Delta answers welcome (or an error, and
  closes), and whether to resend. Calls carry ids and are answered out of
  order; a note's file comes in 1 MB pieces; the pairing is checked per
  message. A Delta or proxy that won't upgrade (400/404/405/426/501) gets HTTP
  for ten minutes. One `HubConnection` per workspace process, shared by its
  link and its engine's records. Records: a batch after a gap isn't taken and
  Delta asks for everything again (also on the wait for news, from the
  workspace's last sent number); the first batch of a full send says
  `reset` and replaces the feed's records. IIS already has the WebSocket
  Protocol feature, and its rewrite proxies `/api/spoke/socket` as-is.)*
- [x] **F2. `IWorkspaceLink` over the wire**: the same tests, run against both
  implementations. *(2026-12-14: `SpokeServer` in the tests serves Delta's own
  endpoints on a local port; the hand-made relays are gone. The note (a
  1.5 MB file), command and records tests and the new link tests (a question
  with a job, resend, removal mid-link, refusals) run over both, and check
  the socket runs didn't fall back; plus the fallback and the version
  handshake.)*
- [x] **F3. Connector setup from the website and the phone.**
  - The work in progress: sealed setup requests, the engine hold, the
    restart policy.
  - Mail, Home Assistant (calendars, to-dos, devices, people), Monarch
    (PKCE), Maps, bridges.
  *(2026-12-14: Settings → Workspaces → Connectors on the website and
  Settings → Encryption → Connectors on the phone. Each request is sealed on
  the device with a reply ref; the workspace tries it, answers sealed and
  restarts. The engine's state shows, held included. Home Assistant: each
  calendar yours, someone's or birthdays; to-do lists by name; people
  followed; whether it runs the house (`HomeControl`, `PresencePeople`, also
  honoured by Delta's own house checks). Monarch: the workspace holds the
  verifier, Delta's callback keeps the code for the device that's waiting
  (`MonarchRelay`). Maps: tried on a route. Bridges: DeltaBridge gets a pull
  mode (claim, pull, ack, release; `pull.go`), and a workspace that has it
  fetches its texts itself (`BridgePuller`); Messenger's cookies go sealed.
  Tested end to end over both transports. Deploying needs the new
  `delta-bridge.exe`.)*
- [x] **F3b. What's chosen within a connector:** mail folders and Monarch
  accounts. *(2026-12-14: a mailbox reads the folders chosen (Gmail labels
  are folders); each extra one is its own mailbox entry, `name-folder`, with
  the same password, and the first reads Sent. A message in two folders of
  one address is read once. Monarch: only the chosen accounts and their
  transactions are kept; with only some, the household's budget isn't read;
  a new choice fetches history again and drops what's no longer chosen.
  `MailAccountOptions.Folder`/`ReadsSent` and `MonarchAccounts` work for
  Delta's own settings too.)*
- [x] **F4. A workspace's local model**, with its own "in" setting.
  *(2026-12-14: Ollama, set up from the website or the phone (`local-probe`,
  `local-save`, `local-remove`); a Sealed workspace's must be on its own
  machine. Settings `localIn`: parts that come in for the local model only
  (`LocalClearance`; the cloud model's `Clearance` is unchanged). They're kept
  apart in `ReceivedContext` and never reach the engine or the cloud model;
  a busy time's title is stripped for a model that may not see titles. A job
  carrying one runs on the local model, and its cleaner reads the draft under
  the draft's own labels, so a cloud cleaner would refuse it. With only a
  local model, everything runs there.)*
- [x] **F5. The link when versions differ or a workspace goes away
  (audit of 2026-12-15).** *No version bump: everything added is a field an
  older side ignores (hello `boot`, error `code`, the records answer's
  `skipped`, commandDone's `retry` and `seq`). A WebSocket outside the
  versions Delta takes (`SpokeSocket.MinVersion`..`SpokeApi.Version`) is
  refused with `code: "version"`; the workspace goes over HTTP meanwhile
  (logged once) and the settings check says which side to update, until it
  connects again. When a workspace's last socket closes it's offline at once,
  and a question it was handed fails after 10 seconds unless it's back; a new
  run (another `boot`) fails what the old one was handed at once. A workspace
  only on HTTP still waits out the question's 2 minutes.*

## G. HGC moves out — **deploy**

- [ ] **G1.** Connect HGC's Home Assistant from the website.
- [ ] **G2.** A dry run of the corrected import. **Ask before applying.**
- [ ] **G3.** HGC runs as its own process and feeds the picture. Check
  against the conflicts, reply closing and briefs from before the move.

## H. Personal moves out — **deploy**

- [ ] **H1.** A Personal workspace on the same server. Delta's engine, data
  and credentials move there; Delta keeps only its own tables.
  - [x] *Part 1, 2026-12-14:* the engine's own pages (notes, people,
    shopping, money, connectors, items by their local ids) are one module,
    `EngineApi`, that every engine serves.
  - [x] *Parts 2 and 3, 2026-12-14:* a workspace serves those pages on its
    own machine only (a loopback port, its process's token). Delta forwards
    a device's request to the workspace it's for (`?in=`, else
    `DefaultWorkspace`, Personal) over the link as a `page` call. A file
    comes back in parts and an upload goes in parts. Only an Open workspace
    serves pages; a Sealed one's stay on its machine. While Delta still runs
    its own engine (`Engine`, on until the move), its own pages are served
    here.
  - [x] Delta's views that still read its own engine (Today, the schedule,
    the review, sync and the offline snapshot, briefs and checks) read only
    the picture, and Delta's own findings get an owner of their own:
    - [x] V1. Without an engine, Delta's own compartment is "delta", and
      what Today, the brief, the checks, reflection and the evening review
      read only from its own engine (loops, bookings, events, insights,
      packages, places to leave for) comes from the picture. *(2026-12-14:
      no workspace may be named "delta". Loops (`IOtherLoops`) and
      bookings (`Itineraries.Everywhere`) from every workspace reach the
      brief, the schedule, leave-by times, errands, reflection, the digest
      and the needs check. Today's "when you talk to" includes them, and
      they stay out of "needs you". The calendar tools join every
      workspace, each item carrying its own label. The brief and the post
      office nudge list every workspace's packages. Check-in and leave-by
      notices key on the booking's global id. Without an engine, Delta
      reads no calendars of its own. What Delta noticed is part V5.)*
    - [x] V2. Mail waiting for a reply, from message records.
      *(2026-12-14: Today's "needs you" and its count, the brief, and the
      brief's links include the Open workspaces' emails. An email is left
      out once a loop made from it is settled, and its row carries that
      loop's gid. Message records carry their Gmail mailbox, so Delta's
      links open them without a mail account of its own.)*
    - [x] V3. People: relation, organization, city and card notes, and the
      notes waiting for the user, in person records, with keep and drop as
      commands. *(2026-12-14: person records also carry how many notes are
      waiting and when the last note was made. Notes are kept, dropped or
      forgotten with `keep-note`, `drop-note` and `remove-note` on the
      person's gid, giving the note's id. Delta's people page, the brief,
      reflection and the offline snapshot read every workspace's people.
      Fixed on the way: a command's number argument was read only when
      sent as a long.)*
    - [x] V4. Bookings: flight status, changes and open dates.
      *(2026-12-14: a booking record carries its flight's latest status,
      so Delta's trip pages and notes show it. Open-dated tickets stay in
      the picture. A workspace's moved or cancelled bookings and its
      flight-status changes go to Delta as notification candidates
      (`TravelNotices`); one due within 12 hours uses the new "interrupt"
      channel, which skips the daily budget and quiet hours.)*
    - [x] V5. What Delta noticed by global id: its ranking from the
      reactions in the picture, a notice's chat and the `noticed` tool.
      *(2026-12-14: each workspace sends how useful the user found each
      kind of finding, including ones already settled, as a structure-only
      record. Delta adds every workspace's together to rank, quiet and
      choose the brief's notices. The brief keeps its notices by global id
      and is rewritten once one is settled anywhere. The `noticed` tool
      lists every workspace's and acts on another's with a command. A note
      goes to the desk there that found it, through the new `note` verb.
      A notice's chat is Delta's, by global id, on the website and the
      phone. Delta's hub services are registered in one place
      (`DeltaServices.AddHub`), which the tests share.)*
    - [x] V6. New items made from Delta (a loop, a booking, the shopping
      list) go to the workspace, offline sync too. The shopping list is a
      connector.
      *(2026-12-14: the pages and chat tools that add items already went
      to the workspace (H1 parts 2–3 and c). Without an engine, the phone's
      offline changes to loops, the shopping list, to-do lists and
      reminders go to the default workspace (`/api/sync/engine`, a page
      call). The workspace applies and merges them as Delta did, and the
      phone's refs come back mapped. Facts, memories and the conversation
      stay Delta's. The offline snapshot's lists come from every Open
      workspace that's online. Without an engine, Delta lists no loops of
      its own. In Home Assistant, a workspace can choose a to-do list that
      feeds its shopping list, on the website and the phone. Fixed on the
      way: a synced loop change in a workspace with no mailbox failed,
      because its mail tables didn't exist yet.)*
    - [x] V7. A workspace's health (its bridge, its budget) reaches Today.
      *(2026-12-14: each workspace publishes a structure-only health
      record: each message bridge's state, or offline when it has one it
      can't reach, and whether its background reading is paused for the
      budget. Today's alerts name the workspace and open its connectors, on
      the website and the phone. A workspace out of touch for 15 minutes or
      more is an alert too, and its last health record is set aside until
      it's back. Without an engine, Delta checks no bridge or budget of its
      own.)*
    - [x] V8. The checks split: a workspace runs those on its own data,
      Delta the ones that join workspaces.
      *(2026-12-14: the watchtower runs in every workspace, on its own
      promises, unanswered texts, mail notices, money, packages, house and
      watches. Delta runs the checks that join workspaces: clashes, being
      away, travel time, other people's calendars and needs, lodging,
      check-ins, and deliveries while away. Delta does both while it still
      has an engine. A workspace never notifies: its urgent findings go to
      Delta as candidates that name them, and Delta pushes them through its
      caps with Handled / Later / Not a thing, which act in that workspace.
      The daily review is Delta's only desk. It reads every Open
      workspace's flagged findings, trusted habits (now records in the
      picture) and close people's birthdays. A workspace can't choose it.)*
  - [x] Chat's engine tools go to the workspace that owns the data.
    *(2026-12-14: without an engine of its own, Delta's chat offers its
    own tools (the phone, memory, habits, places, what it noticed, the
    workspaces) and the default workspace's list, the house's tools
    included. Every other tool runs there as a `tool` call, and what it
    says carries that workspace's label.)*
    *(2026-12-15: every workspace, not just the default. The tools offered
    are every Open, connected workspace's together, each list asked for in
    the background (a turn never waits on one; until one comes, this
    program's tools that its settings allow stand in). A tool that only
    reads runs in each of them, the answers joined under each workspace's
    name, each carrying its own label, and one that isn't connected is
    said to be missing. A tool that acts or drafts runs in the default, or
    in the workspace named in its new `workspace` input. Read, draft and
    act are one rule (`ToolAccess`): read is every tool that only reads,
    draft adds drafting, act is all. The `tool` call carries the user's
    words and, for `saveNote`, the attached files, and returns the cards
    the tool made, which show under the reply. The prompt's fixed part
    lists the workspaces, Open or Sealed, what Delta may do in each and the
    default; one that isn't connected is named in the part that changes.
    Delta's contacts come from the Open workspaces' person records with
    relation, organization, city and notes (`PeopleCards`), so "my wife"
    and "Mom" resolve, and "when you talk to" reminders come from every
    workspace's loops. A question to a workspace is held to its In first
    (`WorkspaceIngress`): cleaned on Delta's model, then checked for names
    of people the workspace may not be told about, and not sent if they
    remain.)*
  - [x] A workspace runs everything Delta's engine ran. *(2026-12-14:
    people, desks, plans from its calendar, trips and quotes join its
    background work, and the house's tools when it runs the house. Its
    messages were already its own connector. Desks are chosen per workspace
    (`desks-save`; none until chosen, Delta keeps every one), so a desk
    reads only that workspace's data. Routines, the bridge's health check
    and notifying stay Delta's.)*
  - [x] The website and the phone say which workspace a page is for.
    *(2026-12-14: Delta says where pages can be read (`/api/pages/workspaces`:
    its own engine while it has one, and each Open workspace) and which one
    is the default. Notes, shopping, money, habits and routines, and the
    bridge, mail and Monarch settings show "In Personal", with a choice when
    there's more than one. The choice is the device's, the same on every
    page. Delta's own habits and routines (alarms it sets from chat) are
    under `/api/delta` once it has no engine, shown alongside and marked as
    Delta's. A workspace runs the routines kept from its own habits. A
    person's profile is read in the workspace that knows them, with what
    the others know from Delta. An item from another workspace goes to the
    one that has it: a loop's quote (`?in=` and its local id), a PO box slip
    (opened by that workspace's global id), and a note link, which now
    names its workspace (`delta://notes/12/hgc`) for the website, the
    phone and notifications. Another workspace's loop now carries where it
    came from (its email, its note) unless it's Sealed. Engine pages make
    sure the mail tables exist first: a person page could fail on a fresh
    workspace.)*
  - [ ] The move: Personal's data, files and credentials go to the Personal
    workspace (a dry run; **ask before applying**), and Delta runs without
    an engine.
    *(2026-12-14, built; the move itself waits for the deploy:
    `workspace --name personal import-delta [--apply]`. For the workspace
    whose compartment Delta's engine was, the whole engine moves
    (`EngineMove`). Every table in Delta's database is classified as Delta's
    own, the engine's, shared, or split by rule, and a test fails when a new
    table isn't. The split tables: what the joining checks and the review
    desk found, what the user had Delta do in chat and the briefs they
    opened, alarms, and About-you suggestions from chat stay Delta's (under
    Delta's own global ids, with what was shown carried over); the rest goes
    to Personal. Notes' files and the publisher's state move, so Personal's
    feed carries on where Delta's left off. Delta's connectors become the
    workspace's own: its mailboxes (moved rows renamed to the workspace's
    mailbox names), Home Assistant, calendars, lists, the people it follows,
    Monarch, carriers' keys, the bridge and the desks that read its data,
    with their credentials copied into the workspace's secrets. Delta's
    copies are listed for the user to remove. Another workspace's mail
    still in Delta, or a workspace waiting for its own import, stops the
    move: HGC goes first. After the move, `engine-moved.json` in Delta's
    folder turns its engine off and makes Personal the default, whatever
    appsettings says, so it can never read the mail again from the start.)*
- [x] **H2.** Machine services shared across processes: transcription and
  embeddings, with one queue. *(2026-12-14: the GPU has one queue per
  machine (`MachineQueue`, a turn file in the machine's folder that every
  workspace on it shares with Delta). Speech to text and the wake-word
  training take turns, whichever process asks, and a turn ends with its
  process. Embeddings go through the machine's Ollama, which queues them.
  The model is Delta's: it goes to every workspace in the context
  ("machine"), so search scores compare, and a change re-embeds. A Sealed
  workspace embeds only on its own machine: its local model's Ollama or a
  local address, never the server's. Also: a change to what a workspace's
  records carry (Open or Sealed, what goes out, how long cards keep) now
  restarts its engine. Before, the engine kept what it started with.)*
- [x] **H3.** What Delta without an engine still did with credentials it no
  longer has, or only with the default workspace. *(2026-12-15: Delta reads
  no service credential without an engine, only its model key (`Holds`), and
  the move lists exactly the files it no longer needs. Calendars shared with
  the user and the birthdays calendar come from the workspaces that read
  them (`shared` records, `SharedEventProjector`), so theirCalendar,
  freeEvenings, the people prompt, the brief, the clash checks and the
  user's birthday work again. Live traffic comes through a new `route` call
  to an Open workspace with a Maps key. A local model that stops answering
  (a workspace's, in its health record; Delta's own, `LocalModelWatch`) is
  on Today and in Settings → Check with its address and since when. A
  workspace's "Talking with" reminder goes on the interrupt channel with
  its buttons, which act on its loops. `/presence` asks every Open
  workspace; errands and birthdays come from every workspace; offline list
  and shopping changes go to the workspace that has the list (the phone
  now offers every list in its snapshot; older phones' still go to the
  default). A recording is named for a meeting in another workspace's
  events when titles may come in. Left: the travel-time check never used
  live traffic (OSRM), and the route call isn't asked of Sealed workspaces,
  whose connectors are their own.)*

## I. Settings, Delta Host and first-time setup — **deploy**

- [x] **I1.** Settings as pages: Devices, Workspaces (Connectors, Model, flow
  settings, Attention, Desks), Delta. The website and the phone.
  *(2026-12-14. The website's Settings is an index of three pages:
  `#settings/devices`, `#settings/workspaces` and `#settings/delta`, with
  `#settings/workspace/<name>` for each workspace.*
  - *Devices: the account, devices, browsers, encryption, and each
    workspace's log of what crossed.*
  - *A workspace's page: its state (in touch, its identity and approval, its
    engine), Connectors, Model (its own key, the models it answers and
    cleans with, its background budget: `model-save`, `budget` in
    workspace.json), what flows (signed here), Attention, Desks and Remove.
    The connectors dialog became a section of the page.*
  - *Delta: its model, the embedding model, the budgets, briefs, the caps
    and quiet hours, the checks across workspaces, and today's use, Delta's
    and each workspace's (from its health record).*
  - *Delta's own settings are kept in `settings.json` in its folder
    (`DeltaSettings`), over appsettings', and take effect at once.
    `Watchtower` skips a check the user turned off. While Delta still has
    its own engine, its bridges, mail and Monarch show on the Delta page.*
  - *The phone has the same pages: Settings groups Devices, each Workspace
    (`WorkspacePage`, which signs what flows on the phone), Delta
    (`DeltaSettingsPage`), and This phone.*
  - *Checked in a local test Delta with a paired test workspace: the sealed
    setup round trip, saving desks, attention and checks.)*
- [x] **I2.** Delta Host: create, start, stop, update and remove workspaces on
  the server, on device-signed requests.
  *(2026-12-14. `Delta.Agent.exe host`, the DeltaHost service that
  install-service.ps1 installs beside Delta.*
  - *A device signs the request, `{id, op, name}` under
    `SealFormat.HostStatement`. Delta checks it, then leaves it in
    `<Delta's folder>\host\requests` with the key directory. For create, it
    adds a pairing code made for that name.*
  - *Host checks the signature itself (`DeltaHost.Check`): it must come from
    an approved device under the owner key Host pinned the first time.
    Requests older than 10 minutes are refused, and none is done twice. A
    different owner is refused until `host --repin` on the server.*
  - *`WindowsHostActions` does what install-workspace.ps1 does:
    DeltaWorkspace-<name> runs as its own account, from
    <apps>\workspace-app, with a data folder only that account,
    SYSTEM and Administrators can open. It pairs the workspace with the code
    and starts it. Update copies Delta's app over the workspaces' and
    restarts the ones that were running. Remove deletes the service and
    keeps the data.*
  - *Host's status (`status.json`, every few seconds) says which workspaces
    it runs. A workspace's page shows "On this server" with Start and Stop,
    the Workspaces page shows Delta Host with "Update them", and Add a
    workspace offers "Create on this server". Remove has Host remove the
    service first. The phone has the same, except Remove, which stays on
    the website like pairing.*
  - *Both Delta and Host run as LocalSystem, so this guards against misuse
    of Delta's website and API, not against code running inside Delta.)*
- [x] **I3.** The installer and the setup guide.
  *(2026-12-14.)*
  - *install-service.ps1 makes Delta's folder (SYSTEM and Administrators
    only), installs Delta and Delta Host, and prints the website's address.
    It no longer needs a key or token file first.*
  - *Delta starts without a model key (`Secrets` reads it when used). The
    key is typed on the website, in the guide or under Settings → Delta, and
    saved in Delta's folder.*
  - *A folder Delta has never run in starts without an engine
    (`EngineMoved` with `fresh`), so Personal is the default, and
    import-delta says there's nothing to move. The live server keeps its
    engine until its move.*
  - *The guide (`#settings/setup`, inside Settings; `SetupGuide`/`setup.js`) opens after the account is
    made, and on any sign-in while Delta has no key or no Personal. Its
    steps: the phone (paired, encryption set up, approved), this browser,
    Delta's key, Personal created through Delta Host and approved, and
    Personal running (its key and a connector). More workspaces are
    optional. Each step is read from what's really there.*
  - *Checked on a new local Delta with an empty folder: it starts cleanly,
    the account leads to the guide, a bad key is refused, a good one ticks
    its step, and Today is fine with no Personal. Fixed on the way: Today
    printed "null" when it had nothing at the top.)*

## J. Learning across workspaces

- [x] **J1.** Open workspaces' corrections are tuned together, and the rules
  and thresholds are sent down. *(2026-12-14: Delta's nightly self-tuning
  reads every Open workspace's corrections (`labels` over its link,
  `WorkspaceLearning`) with its own: the re-check threshold is measured on
  all of them, and a draft of the rules is drafted from half of them and
  judged on the other half where each correction's source is (`judge`: the
  workspace judges its own, with its own corrections as examples). What the
  user keeps goes down in the context ("rules": the rules and the
  threshold); an Open workspace uses them as they are and doesn't tune
  itself.)*
- [x] **J2.** Sealed workspaces start from the Open rules and tune on their
  own corrections. *(2026-12-14: "rules" is an "in" part, on by default for
  a Sealed workspace. It runs its own self-tuning on its own corrections
  only (the rules and the threshold), refining what it was sent, and keeps
  a draft that measures better without asking: it can't ask (only Delta
  notifies, and the rules come from what may not leave it), and the same
  test that decides what Delta offers decides it. Once it has tuned one
  itself, Delta's no longer replaces it. Its corrections and its rules never
  leave it.)*
- [x] **J3.** Each workspace runs its own reflection; you can share a lesson
  with all of them. *(2026-12-14: reflection runs in every workspace's
  engine. What it proposes (facts and lessons) goes to Delta as records of a
  new kind, "suggestion": plain from an Open workspace, a sealed card from a
  Sealed one. The Notebook (website and phone) shows them under About you or
  How I work with the workspace's name, a Sealed one's opened on the device.
  Keep, change or "not right" go to the workspace as item commands; what
  it keeps joins its agent's instructions. "Keep in every workspace" also
  keeps it in Delta's own How I work (a lesson) or About you (anything else),
  in the user's words from the device, and from there it goes down to each
  workspace whose "in" settings let it in.)*

## K. Work on the laptop — **deploy**

- [ ] **K1.** Install, pair, flow settings (in: busy times and How I work;
  out: structure and cleaned answers), and a local model if the laptop can
  run one.
- [ ] **K2.** Work's connectors as they arrive (Slack, Linear, Zendesk,
  Zoom).

## Security audit fixes (2026-12-15)

From the audit of the workspace boundary, with a compromised Delta in the threat
model ([workspaces.md](workspaces.md), "Settings per workspace" and "Isolation
on one machine"; [orchestrator.md](orchestrator.md), "Enforcement").

- [x] **Settings can't be replayed.** The signed settings carry a version that
  only goes up; a workspace takes signed settings only when newer than the
  last it took (older ones count as unsigned: they can only tighten), and
  Delta refuses older ones when a device saves them. Settings signed before
  count as version 0. The website and the phone sign the next version.
- [x] **The owner key isn't trusted on Delta's word.** A workspace's pairing
  code carries an owner check made on the device from the owner key it
  trusts (PBKDF2, 10 letters). The workspace pins the owner key Delta shows
  only when it matches; a code without one is refused, and `owner-check`
  sets it for one paired before. Delta Host adds it from its own pin. Host's
  pin and the requests it did moved to `host-private\`, out of Delta's reach.
- [x] **Stored settings are checked at every read.** `workspace.json` keeps
  the signed JSON, its signature and approval chain and the version; whenever
  the file changes they're verified again against the pinned owner key, and
  anything looser than what was signed falls back to the defaults (never
  signed) or the tightest settings.
- [x] **Delta runs as its own account** (`NT SERVICE\Delta`), with access only
  to what it needs: not the workspaces' folders, Host's state, the backups
  made before a move, the bridge's sessions, or the apps and the Python that
  LocalSystem and the workspaces run. Host refuses links in the queue's
  folders. Each workspace caches Whisper's models in its own folder.
  `install-service.ps1` sets all of it on every run (and moves an install
  from before over); `install-workspace.ps1`, `install-bridge.ps1` and Host
  match it.
- [x] **The gate holds known names in any case.** Names from the workspace's
  contacts, its mail's senders and their domains, and its loops' people are
  held lower-case too, not just capitalized words.
- [x] **What was made in an Open time is withheld once Sealed.** Messages,
  side threads, topics, facts and insights carry the label of what they were
  made from; when a workspace turns Sealed, what carries its content is
  redacted in place (facts taken from it deleted) before anything is read,
  and overwritten on disk. Rows from before labels count as made from
  everything Delta could see at the first sweep.
- Left, and why: calendar attendees aren't in the gate's known names (they
  aren't stored where the workspace can read them back); Delta's suggestions
  and kept lessons aren't labelled (lessons are kept by the user, in their
  words); Delta can still hold back newer settings or inflate the version
  devices see (it only stops changes); Host pins the owner key from the
  first request on a new server; secrets stay DPAPI machine scope, kept in
  by each folder's access list.

*(2026-12-18: Delta's own engine is gone for good. Every install has moved
(or started without one), so the mode where Delta reads sources itself is
removed, with `import-delta`, `EngineMove`, `WorkspaceImport`, `hold` and
`release`, and the Delta page's own bridges, mail and Monarch cards. Delta's
process is always the orchestrator; see [data.md](data.md).)*
