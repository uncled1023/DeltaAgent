# Delta as the orchestrator: every source in a workspace

Status: **design in progress, 2026-12-14. Not built.** It replaces the
"personal Delta plus spokes" shape in [workspaces.md](workspaces.md). What's
already built carries over: sealing, pairing, the workspace runtime and
engine, moving data, and strict cleaning.

Decided so far (all of it gets built; the order is only for safety):
- Every workspace is its own process. They're all the same program with
  different settings. Personal is the first one, made by default.
- A workspace can be created on the main server from the website, or
  installed by hand elsewhere and paired.
- Delta must use what every workspace knows, across all of them, Sealed ones
  included, as much as their privacy allows.
- HGC is Open.
- The model key is a setting on Delta and on each workspace. Personal and
  HGC use the same key as Delta.
- Into Work by default: your busy times and How I work only. Event titles,
  About you and the directory are separate switches.
- Out of Work by default: busy times, counts and urgency, and person tokens.
  Each can be turned off.
- Work data is processed only on the machine Work is installed on.

## Why change

Today Delta is two things at once. It is the hub every device talks to, and
it is the personal agent, holding all the personal data and credentials.
Workspaces are a second, separate kind of thing.

The new shape has one rule: **every data source belongs to a workspace.**
Delta becomes the orchestrator. It knows you, your devices and your
workspaces, and it decides what to show, say and interrupt with.

## What splitting the data breaks

Today one process reads one database. A lot of Delta works by putting sources
side by side, often in a single SQL join that nothing marks as crossing
sources. A survey of every component on 2026-12-14 found nine kinds of thing
that break once each workspace has its own process and database:

1. **Checks that need every calendar and booking together** stop:
   - double bookings, and a meeting while you're away;
   - too little time to drive between two events;
   - the council's calendar against HGC's;
   - a package arriving while you're away;
   - "nothing planned" for a birthday;
   - what someone needs before a meeting.
2. **Things stop closing across accounts.**
   - A reply sent from personal Gmail no longer marks HGC mail as answered.
   - "Waiting on Hazel" closes only when she writes to the same account.
   - The same task said in an email and a text shows twice.
3. **One person becomes many.**
   - A person is a name string, matched through the phone's contacts, which
     only Delta has.
   - A workspace with no contacts learns nothing about people from mail.
   - Someone who texts you and emails HGC becomes two half people.
4. **Learning splits.** A correction on any source teaches every source
   today. There is one set of learned rules, one set of thresholds, and one
   usefulness score per kind of insight.
5. **Attention multiplies and collides.**
   - The caps and quiet hours are per database.
   - Item numbers (`loop:450`) collide in notification buttons, "later" and
     phone sync.
   - **Already broken:** the HGC engine writes notifications to an outbox
     nothing reads.
6. **Trips split by mailbox**, giving false "no place to stay" warnings.
7. **Pages and search** (Today, the schedule, loops, the review, the offline
   snapshot) each mix and rank every source in one response.
8. **The machine:**
   - transcription's one-job-at-a-time limit holds only within one process;
   - the token budget is per process;
   - search scores only compare when every workspace uses the same embedding
     model.
9. **The HGC move as built:**
   - a loop merged across the two databases ends up hidden for good;
   - conflict warnings move into HGC, where nothing checks them again;
   - item numbers overlap between the two databases.

The useful parts of Delta are joins across sources. With Sealed workspaces in
the mix, some of those joins mix content that must not meet in the same
place. So the design starts from **where each piece of information may go**,
and puts every job somewhere it's allowed to see everything it needs.

## The idea: compartments, labels, and taking the work to the data

### Compartments

Each workspace is a **compartment**. So is Delta's own data: the
conversation, About you, How I work. A compartment's settings say two things:

- **What may go out**, and to where: in full, cleaned, as structure only, or
  sealed to your devices.
- **What may come in**, from which other compartments. This matters too,
  because Work's model runs on the employer's account, and anything sent into
  Work is seen there.

"Open" and "Sealed" are just two common settings:

| | Out to Delta | In from others |
| --- | --- | --- |
| **Open** (Personal, HGC) | in full | from other Open compartments in full; from Sealed ones what they allow out |
| **Sealed** (Work) | structure, cleaned answers, sealed cards | what you allow: by default your schedule's busy times and How I work |

Every workspace is the same program. Only these settings differ.

### Labels

Everything a workspace knows, and everything worked out from it, carries a
**label**: the set of compartments it came from.
- A Personal loop is labelled {personal}.
- A conflict between a Personal dinner and a Work meeting is
  {personal, work}.
- A cleaned answer that Work let out is {work→cleaned}.

Labels are fields in the data, not conventions. Every place that can *see*
something has a **clearance**: the labels it may see.

| Place | Its clearance |
| --- | --- |
| Delta's model (personal key) | Delta's own, every Open compartment, and what Sealed ones let out |
| A workspace's model | its own, plus what may come in |
| Delta's database (the picture) | the same as Delta's model, plus sealed cards it can't open |
| Your devices (phone, signed-in browsers) | everything: they hold the keys |
| The watch and speaking aloud | each workspace's "Speak aloud" setting |
| A notification on the lock screen | the same as the device; its text is opened on the phone |
| A workspace's local model | its own, plus what may come in to it (may be wider than its cloud model's) |

A job's output carries the labels of everything it read. It can go only to
places cleared for that label. The code enforces this (see "Enforcement"
below), so a prompt can't pick up Work content by accident. That is how
today's code goes wrong: it puts raw text from every mail account into
whatever prompt is being built.

### Four ways to use information across compartments

When a job needs things from compartments that can't all meet in one place,
there are four ways to do it, in this order:

1. **Structure crosses; content doesn't.**
   - Some things aren't content, so every compartment shares them: time
     (busy from 3 to 4), kinds and urgency ("a conflict, urgent"), counts,
     scores, and **match tokens**.
   - A match token is HMAC(match key, an address, number or message id).
     Every workspace and device holds the match key; Delta never does.
   - From these Delta can tell that two things overlap, that two people are
     the same, or that one message answers another, without knowing who or
     what.
   - Most cross-workspace checks need nothing more: conflicts, the same thing
     twice, answered elsewhere, someone wrote in, ranking, caps.
2. **Take the work to the data.**
   - When the job needs content, it runs inside the compartment that has the
     strictest rules, and the others send in what that compartment may
     receive.
   - Example: is a work trip clashing with a personal dinner? Delta sends
     Work your personal evening ("busy 7–9 pm", or the title too if you allow
     it). Work's model checks against its own trip, with full detail. It
     answers in two parts: a cleaned line ("a Work trip overlaps your
     Thursday evening") and a sealed card with everything.
   - Delta's model never sees the trip. Work's model never sees more of your
     personal life than you allowed in.
3. **Put it together on your device.**
   - Your phone and signed-in browsers hold the keys, so they're the one
     place that may see everything.
   - Every page, brief, chat reply and notification is a **composite**: parts
     written by different compartments, each by a model cleared for it, then
     assembled and opened on the device.
   - The phone also ranks the parts together, and works offline.
4. **Let it out on purpose.**
   - Only the compartment that owns something can make a less private version
     of it. That's strict cleaning, on its own model, under its settings,
     logged.
   - **You** can also let one item out: "Delta may know this" on a Work card,
     approved with the device's key. A work trip you want planned with your
     personal travel becomes {work→you shared} and is treated as Open from
     then on.

**Where a job runs:** in one place cleared for everything it reads. If there
isn't one, the job splits: the structural part runs on Delta, each content
part runs in its own compartment (or in another one it may go into), and the
device puts the results together.

### A workspace's local model (instead of a "joint")

Some reasoning needs a workspace's content together with more of your
personal life than its cloud model account may see. Example: "plan my week
across work and home". Work's cloud model runs on the employer's account, so
it gets only your busy times. Delta's model is on your personal key, so it
never sees Work.

**Work data is processed only on the machine where the Work workspace is
installed** (decided 2026-12-14). So that reasoning happens there:
- **A workspace can have a local model** (Ollama on its own machine), next to
  its cloud model.
- The local model has its own "in" setting, which may be wider than the cloud
  model's. For example, it may get your personal event titles, which never
  reach the employer's account.
- **A job that needs more coming in than the cloud model may receive runs on
  the local model.** Its answer still leaves the workspace only as cleaned +
  sealed.
- Without a local model, those jobs fall back to structure and composites,
  which cover most of them.

## The picture: a labelled index on Delta

Delta keeps a copy of every workspace's items, as **records** under global
ids (`{workspace}:{kind}:{id}`). Each field of a record carries its own label,
so one record holds as much as Delta may see, and no more:

| Record | Structure (shared by all) | Content (Open: plain; Sealed: in its sealed card, or cleaned if allowed) |
| --- | --- | --- |
| event | start, end, busy, calendar uid token | title, place, attendees |
| booking | kind (flight, hotel), when, away window | where, confirmation, carrier |
| loop | direction, due, status, urgency, person tokens, group | what, who, its link |
| person | match tokens, which workspaces know them, last contact, counts | names, addresses, role |
| message | message tokens, reply-to tokens, when, sent or received | subject, from, to |
| notice | kind (bill, delivery, expiry), date, size band | amount, payee |
| package | status, pickup deadline | carrier, sender |
| note | when, matched event | title, summary |
| activity | stream, when, entity token | entity |
| insight | kind, urgency, subjects, channel hint | text, actions |

Why keep a copy rather than ask every time:
- The watchtower reads 280 days of calendar every few minutes.
- Pages need answers in milliseconds.
- Ranking needs every candidate in one place.
- A workspace that's down, or a laptop that's asleep, mustn't vanish from the
  checks.

The copy:
- is fed by each workspace's numbered changes;
- is marked with when each workspace was last heard from;
- can be rebuilt from the workspaces at any time.

Raw content (mail bodies, texts, transcripts, transactions) is never copied;
it's fetched for one item when needed. Sealed cards are in the picture but
only devices can open them.

A Sealed workspace's ids and structure say nothing of what's in them. An id
made from content (an event's title, a person's name, a mail's Message-ID)
goes to Delta as an opaque id, an HMAC under a key only the workspace holds,
and a command Delta sends for it is applied to the item it stands for. In its
structure, a string is a word, a number, a date, a token or the id of one of
its own items; anything else isn't sent. Delta checks the same, and skips a
record that doesn't fit, rather than keep it.

## Composite outputs

Everything you see is assembled from parts, each with its own label:

- **Cards** (Today, loops, the review, the schedule): the structure, Delta's
  part (plain for Open items, the cleaned line for Sealed ones) and a sealed
  card. The device opens the card and shows one item. On the website, a
  browser without keys shows "a Work item".
- **Briefs.**
  - Delta writes its part from what it may see, plus Work's cleaned digest
    ("a heavy Work day, 5 meetings, out at 6").
  - Work writes its own part on its own model, knowing your day's busy times.
  - The device shows them as one brief.
  - Speaking it aloud reads only the parts whose workspace allows that.
- **Chat.** You ask "can I make Pat's dinner Thursday?":
  1. Delta sees from the picture that Thursday evening has Work busy time.
  2. It asks Work, sending what Work may receive: "dinner 7 pm Thursday,
     Lakeside". The question is held to Work's In before it goes: cleaned on
     Delta's model, then checked by code for the names of people Work may
     not be told about. If any remain, it isn't sent.
  3. Work answers with a cleaned part ("a Work commitment ends at 6:30, in
     town") and a sealed part ("the vendor review runs to 6:30 at the
     downtown office").
  4. Delta's model writes the reply from its part, and the sealed part is
     shown under it on your device.
  5. The conversation stores the sealed part sealed. Later turns of Delta's
     model see only the cleaned part.

  Chat's tools on your data reach every Open workspace. A tool that only
  reads ("any mail from the dentist?") runs in each one that's connected,
  and the answers come back under each workspace's name, each carrying its
  own label. A tool that acts or drafts runs in the default workspace (the
  house's, for shopping and home control, once one is chosen), or in the one
  the model names (the one the item came from). The model is told
  which workspaces there are, Open or Sealed, and which isn't connected
  right now, so it says so rather than answering without it.
- **Notifications.**
  - Delta decides whether to interrupt from structure: kind, urgency, the
    cap, quiet hours.
  - The text is a sealed card, opened by the phone before it's shown.
  - A Work alert can say exactly what it is on your phone, while Delta only
    knew "urgent, Work, conflict".
- **A person's profile.**
  - Delta's part comes from Open workspaces.
  - Each Sealed workspace adds a sealed card, and a cleaned line if its names
    may cross.
  - The device shows Pat as one person, with what Work knows about Pat
    alongside what Personal does.

## How each joined job works, with Sealed workspaces too

| Job | Between Open workspaces | When a Sealed workspace is involved |
| --- | --- | --- |
| Double bookings, away, overlaps | Delta, on the picture | Delta, on structure (busy, away windows); the card names the Work side on the device |
| Travel time between events | Delta | Work works out its own legs (it has the place) using the next personal event's place, if that may go in; otherwise the device |
| Shared calendars (the council) | Delta | the same, with Work's busy time |
| Trips | Delta puts bookings together | Work's away windows join the trip on Delta; Work writes the part of the trip notes about its side |
| Answered from another account | Delta matches message tokens, then sends `answered` to the owner | the same: tokens only |
| Someone wrote in ("waiting on", "talk to") | Delta matches person tokens, then sends `touch` | the same |
| The same thing twice (invite on two calendars, mail to two addresses) | tokens, Delta | tokens, Delta |
| Loop groups (one task in two places) | Delta: embeddings and a model check | Work checks its loops against Open loops it may receive. With a match it sends a group link, which tells Delta only "related to your loop 88" if links may cross; otherwise the device shows the link |
| People: one person across workspaces | person tokens; Delta's profile joins | Work's facet is a sealed card; its names cross only if allowed |
| Needs before a meeting | Delta, from loops and events | Work works out needs for its own people and meetings, with your busy times sent in |
| Patterns ("what follows what") | Delta, from activity | Work finds its own patterns; across the line Delta sees structure: "after a late Work meeting, you skip the gym" uses only Work's busy time |
| Search | Delta for items; `gather` fans out for passages | Work returns scores (structure) and sealed passages; the device ranks them together |
| Specialist desks | where their sources are | each desk can run inside a workspace; the review desk on Delta reads Work's cleaned digest |
| Briefs, the review, notifications | Delta | composite: Work writes its parts, and Delta decides from structure |
| Reflection (About you, How I work) | Delta | Work runs its own reflection, and its lessons stay Work's (shown on the device). You can share a lesson with all of them |
| Learning to spot items | Delta tunes on every Open workspace's corrections, and sends rules down | Work starts from those rules and refines them on its own corrections; its rules never go up |
| Hard joint reasoning (plan my week) | Delta | Work's local model, with more of your context allowed in; or a composite (each side plans its own, and Delta lines them up on structure) |

## Enforcement

The rules above are kept by code, not by care:

- **Labelled values.** Content is held as `Labelled<T>`: the value and its
  label. Records, answers and digests are built from them.
- **One gate per model.** Every call to a model goes through a gateway that
  knows its clearance. A prompt part whose label isn't cleared is refused
  (and the job fails loudly), never trimmed silently.
- **Outbound filters in each workspace.** What leaves is built from fields
  allowed out; cleaned text goes through strict cleaning
  ([workspaces.md](workspaces.md)). What comes in is checked against what it
  may receive.
- **An audit log on your devices.** Every cleaned answer, shared item and
  incoming context is logged with the question that asked for it. You can
  read it on the phone.
- **What Delta kept is labelled too** (`Withholding`). Its messages, side
  threads, packaged topics, the facts taken from them and its findings
  (insights) are kept with the label of what they were made from: a chat turn
  with what its prompt was checked for, what the tools carried and the
  messages and topics it was given; a topic with its messages'; a brief with
  the workspaces' cleaned parts. When a workspace that was Open turns Sealed,
  what was made while its content reached Delta's model no longer may: before
  anything is read back for a prompt (or a page), it's withheld where it's
  kept. A message or topic keeps its place with fixed words instead of its
  text (no cards, no search entry, no embedding), a fact taken from a topic
  is deleted, and a finding keeps its status but not its title, detail,
  person or link. SQLite overwrites what's freed (`secure_delete`), the
  search index is merged and the log written back, so it isn't left on disk
  either. What was kept before labels were is taken as made from everything
  Delta's model could see then: the first sweep gives it the label of
  everything it may see at that moment, Open workspaces' content included.
  So a workspace that turns Sealed later has all of it withheld; one that was
  already Sealed when Delta was updated can't be told apart from Delta's own,
  and what was made in its Open time before that stays (it was never
  labelled).
- **Tests** check that no path builds a prompt mixing labels it isn't cleared
  for.

## Identity: one person across every workspace

- Every workspace publishes match tokens for the addresses and numbers it
  knows. Open ones also send the plain values.
- **The people index** on Delta gives each person a person id. It joins
  entries by shared tokens, and you confirm uncertain matches. Delta never
  merges on a name alone.
- **The directory flows in.** The phone's contacts are a Personal connector.
  Delta sends each workspace a directory, as far as it may receive one, so
  HGC's mail triage knows Hazel E. is Hazel Ellis, and not bulk mail.
  Work keeps its own directory, and gets yours only if you allow it.
- **A profile is put together, not copied.** Each workspace keeps its own
  notes on a person; the device shows them together.

## Learning

- Corrections stay with the item (the evidence is raw text).
- **Open workspaces learn together.** Delta tunes on all their corrections
  and sends the same rules and thresholds back down, so a correction on a
  HGC email still improves how your texts are read.
- **Sealed workspaces start from the Open rules** (they're about how to read,
  not about content) and refine them on their own corrections, which never go
  up. (Built: the rules and the re-check threshold come down in the context
  as the "rules" part; a Sealed workspace keeps what it has tuned itself.)
- **Re-checks:** marking something "not for me" re-checks similar items in
  every Open workspace (`recheck`). Work re-checks its own.
- **About you and How I work** are Delta's, learned from chat, corrections
  and the picture. They flow into each workspace as far as it may receive
  them.
- **Each workspace reflects on its own.** What it proposes waits in the
  Notebook (sealed from a Sealed one); kept, it stays with that workspace,
  or "keep in every workspace" makes it Delta's too.
- **Usefulness and muting** are scored by kind (structure), across every
  workspace. A mute can cover every workspace or just one.

## Attention

- Only Delta notifies:
  - 3 interruptions a day;
  - per-kind limits;
  - quiet hours;
  - any-hour home alarms.
- Workspaces publish **candidates** with a kind, urgency, subjects (global
  ids) and a sealed card. Delta drops duplicates by subject and token, ranks
  candidates together, picks the channel and decides from structure.
- Each workspace resolves its own candidates; Delta resolves the ones it
  found.
- A reminder the user set for themselves ("Talking with Pat", when Pat
  calls) goes as an `interrupt` candidate: it's shown at once, not through
  the caps. It names the workspace's loops it's about (`about`, its own
  global ids only) and the buttons it offers (`actions`: done, later, not a
  thing, drop, with their labels in the content). Delta shows those buttons,
  and they act on that workspace's loops through its commands.
- A workspace's local model that stops answering is in its health record
  (`localModelsDown`: address, since when); Delta checks its own the same
  way. Each shows on Today and in Settings → Check, naming the address and
  since when. Nothing is checked when no local model is set.
- A workspace's model calls go as `usage` records, one a day for the last 400
  days (`UsageProjector`): by hour, engine, model and effort, and by job, with
  the tokens and the cost. Numbers and code words only, so a Sealed
  workspace's fits too: a job goes without which desk it was, and a model's
  name as a code word (`ministral-3:3b` is `ministral-3-3b`). Delta adds them
  to its own for the Usage page.
- Location, presence and the phone's state are Delta's. Workspaces get the
  parts they may receive.

## Machine services, budgets and versions

- **Shared services on a machine.** Speech-to-text, embeddings and the bridge
  processes run once per machine, with one queue across processes (Delta Host
  on the server).
- **One embedding model.** It is set on Delta, so search scores compare
  across workspaces.
- **Work stays on its own machine.** Work on the laptop uses only the laptop
  and its own model account.
- **Budgets.** Each workspace has a daily budget. Workspaces on "same as
  Delta" share Delta's budget, by allowance.
- **Versions.** The protocol has a version, and Delta takes a range of them
  (what changed within it is only added, which the older side ignores). A
  workspace outside the range is told why and goes over plain HTTP meanwhile;
  the settings check says which to update. A record of a kind Delta doesn't
  know yet is skipped, not the batch, and the settings check says so; Delta
  asks for everything again once it knows the kind.

## When things go wrong

- **A workspace is down, or the laptop is asleep:**
  - its records stay, marked "as of";
  - checks still run on them;
  - pages show "last heard";
  - Host restarts the ones on the server.
- **Delta is down:** workspaces queue their numbered changes. A batch whose
  answer was lost is sent again exactly as it was.
- **A workspace's link closes:** it's offline at once, and a question it was
  handed fails within seconds unless it's back. If it restarted, what it was
  handed is failed as it reconnects.
- **Commands** are safe to apply twice. One the workspace couldn't do just
  now is tried again, later each time; one it can't do, or not taken in a
  week, is shown on Today. A done command stays pending until the records that
  carry the change have come. A page showing a pending item ("saving…") loads
  again on its own until it isn't: after 1, 2, 4 and 8 seconds, then every
  30 seconds, while it's on screen.
- **A record Delta can't take** (a kind it doesn't know, text from a Sealed
  workspace, a label it may not hold) is skipped and the rest taken; the
  settings check shows why, never what.
- **Delta's database is lost:** the picture is rebuilt from the workspaces.
  Delta's own data is in its backup.
- **Delta is compromised:** Open content and structure are exposed. Sealed
  content isn't. Sending, paying and deleting need a device's approval.
- **The structure of a Sealed workspace leaks a little:** Delta sees when you
  are busy at work, how many urgent items there are, and that a person is
  known to Work. A Sealed workspace can turn each of these off, at the cost
  of the checks that use it.

## The future: what this needs to hold

| Coming | Where it fits |
| --- | --- |
| Geofenced reminders, errands on arrival | Delta (location, places); to-dos from Personal |
| Drafting and sending replies | in the workspace that has the mail, in your voice for that workspace; sending needs approval |
| Work: Slack, Linear, Zendesk, Zoom | Work connectors; composite cards, cleaned digests |
| HGC's own Zoom | a HGC connector; the note is matched to HGC's calendar |
| "When am I free?" and offering times | Delta, on every workspace's busy time |
| A trip mixing work and personal days | Delta's trip, with Work's away windows and Work's part of the notes; share the trip to plan it fully |
| HGC's own money | a HGC connector and finance desk |
| Watch and health data | a Personal connector; Delta uses it for timing |
| Doing something across workspaces | Delta plans it; each step is a command to its owner |
| A new workspace (family, side project) | the same program, its own flow settings |
| Moving an item to the right workspace | the owner gives it up, and the device seals it for the new one |

### Rules for anything new

1. Every value carries a label, and every model call goes through the gate.
2. A job runs in one place cleared for everything it reads. If there isn't
   one, it splits: structure on Delta, content in each compartment, put
   together on the device.
3. A new kind of item is a record type. It says which fields are structure.
4. Every item is pointed at by a global id.
5. Nothing but Delta notifies.
6. Crossing workspaces works by commands to the owners, never by reaching
   into their data.

## The protocol between them

Each workspace keeps one WebSocket open to Delta. The workspace opens it, so
the laptop needs no open port.

| Message | Direction | What it carries |
| --- | --- | --- |
| **records** | workspace → Delta | Changed records, numbered and labelled field by field. Delta confirms up to the number it has. |
| **resend** | Delta → workspace | Send everything again. |
| **command** | Delta → workspace | An action on its item: close, snooze, due, answered, touch, recheck, separate, draft, send, give up. |
| **context** | Delta → workspace | What it may receive: the directory, About you, How I work, learned rules, busy times, Open items for a job. |
| **job** | Delta → workspace | "Work this out with what you have": a conflict detail, its part of a brief, a loop match, a trip's notes. The answer is cleaned + sealed. |
| **ask** | Delta → workspace | A question from chat, with context it may receive. The answer is cleaned + sealed (built). |
| **tool** | Delta → workspace | Chat calls a tool, with the user's words (and the attached files, for a tool that keeps them); the answer carries the cards the tool made. Open: the tools its actions allow (read: every tool that only reads; draft: and drafting; act: all). Sealed: `ask`, `gather`, `person`. |
| **gather** | Delta → every workspace | Search its own text; returns scores, plus passages (plain from Open, sealed from Sealed). |
| **fetch** | Delta → workspace | Raw content for one item (Open). |
| **home** | Delta → the house's workspace (the default, until one is chosen: [household.md](household.md)) | Delta has no Home Assistant of its own. Where home is (`zone`, for home reminders, leave times, Today's weather), and a watch home command (`converse`, only when it may act). Open. |
| **errands** | Delta → every Open workspace | What could be done at a store: its shopping list, other lists and gifts (Delta adds every workspace's loops). Another workspace's are marked with its name. |
| **route** | Delta → an Open workspace | Delta has no Maps key. A drive (`minutes`, `km`) or transit trip with traffic, from the workspace's own Google Maps key. One that has none says so and isn't asked again for 30 minutes; without any, Delta uses the free routers (no traffic). |
| **directions** | Delta → an Open workspace | The same key, for chat's travel times: a place by name (`place`), every way to drive with live traffic (`drives`), transit leaving at a time (`trip`), or a picture of the way (`map`, not written in the log). `failed` when Google can't be asked just now. |
| **presence** | Delta → every Open workspace | Who's calling or texting: each workspace answers with its own reminders about them (only the default records the activity); Delta shows them as one. |
| **sync** | Delta → the workspace with the list | An offline change to a list or shopping goes to the workspace that has that list (Delta remembers which from the snapshots it sent; `in` names it outright). Older phones' changes go to the default. |
| **inbound** | device → workspace | Notes, shared items, setup, sealed and signed (built). |
| **setup** | device → workspace | Connector and model setup, sealed both ways (in progress). |

## Every workspace has the same settings

| Setting | Personal | HGC | Work |
| --- | --- | --- | --- |
| Out to Delta: in full, cleaned, structure only | in full | in full | structure + cleaned |
| Structure that may cross: busy times, counts, person tokens, links | all | all | all (default) |
| Names that may cross | all | all | coworkers |
| In from others: directory, About you, How I work, busy times, titles, open loops, the learned rules | all | all | busy times, How I work, the rules |
| What it may do: answer, draft, act after asking | act | act | draft |
| Speak aloud | yes | yes | no |
| Attention: what may interrupt | | | |
| Model: its own key or "same as Delta"; budget | same as Delta | same as Delta | its own |
| Connectors | | | |
| Desks | finance | | |
| Local model, and what may come in to it | none | none | if the laptop can run one |

A setting that lets more out, or lets more in, needs a device's signature.

## Connectors

A connector is one source a workspace reads or acts on. Each type says what
it needs (a credential), how you sign in, **what you choose it to reach**,
and what records it feeds.

| Connector | Sign in | What you choose | Feeds |
| --- | --- | --- | --- |
| Mail (IMAP) | address, app password | which folders | messages, loops, notices, packages, bookings, people |
| Home Assistant | address, long-lived token | calendars (yours and others'); to-do lists; devices and areas; people and zones | events, to-dos, home control, presence |
| Phone contacts | the paired phone | (all) | people, the directory |
| Google Messages | emoji pairing on the phone | (all conversations) | messages, loops, people |
| Messenger | login on the phone | (all conversations) | messages, loops, people |
| Monarch | Monarch's sign-in page | which accounts | notices, money summary |
| Google Maps | an API key | (none) | travel times (Delta asks for routes with traffic through `route`) |
| Later: Slack, Linear, Zendesk, Zoom, Garmin | per service | channels, projects | per type |

- **Setting up a connector** happens on the website or the phone, never a
  command line:
  1. The device seals the credential for the workspace.
  2. The workspace tries it and answers with what it can reach.
  3. You pick.
- **Sign-in pages** (Monarch) come back through Delta, unread. The workspace
  holds the PKCE verifier.
- Home Assistant's "devices and areas" are what HA exposes to Assist: the
  choice in the workspace is whether it runs the house at all.
- Calendars shared with you (Robin's, the council's) and the birthdays
  calendar are read by the workspace whose Home Assistant has them. It
  publishes them as `shared` records (each calendar, its events from 45 days
  back to 120 ahead, birthdays for a year), and Delta's tools, brief, people
  prompt and clash checks read them from the picture. A Sealed workspace's
  go as structure only, so Delta can't say whose they are.
- Delta without an engine reads no service credential at all (Home
  Assistant token, Maps key, mail passwords, carriers' keys, Monarch): only
  its own model key.
- Mail folders: each folder chosen is read as its own mailbox entry (the
  first also reads Sent); a message in two of them is read once. Monarch
  accounts: with only some chosen, the household's budget isn't read.

## Where workspaces run

- **On the main server, from the website.** The installer adds **Delta Host**.
  It creates, starts, stops, updates and removes workspaces on the server. It
  acts only on a request signed by an approved device, and it runs the shared
  machine services. Delta runs as its own account (`NT SERVICE\Delta`), each
  workspace as its own, and Host as LocalSystem; what each may touch is in
  [workspaces.md](workspaces.md), "Isolation on one machine". A workspace's
  pairing code carries an owner check made on your device, so a new workspace
  trusts only your owner key, and its settings are versioned and checked
  against that key every time they change on disk.
- **Anywhere else, by hand.** Run the workspace installer there, then pair it
  with a code made for it by name.

## First-time setup

1. Run the installer once. It installs Delta and Delta Host, and prints the
   website's address.
2. Open the website. The first visit creates the account.
3. Follow the set up guide, a step at a time: who Delta is for (just you, or a
   household), your name, the recovery key, the Claude key, then Delta makes
   Personal (and Household) itself. The phone, connectors and other
   workspaces can wait. See [household.md](household.md), "Setting it up".

**Adding a workspace later:** Settings → Workspaces → Add a workspace.
1. Name it and choose where it runs.
2. Approve its fingerprint.
3. Set Model, Connectors and flow settings. It starts Sealed.

## Settings, as pages

Settings has its own sidebar: the overview, each workspace (and Add a
workspace), then Delta's own pages (about you; its model, briefs and usage;
devices and encryption) and the set-up guide. Each page shows where it sits
(Settings › Personal › Privacy). Cards sit side by side, as many as fit the
width; on a phone the sidebar becomes a row across the top.

- **Overview:** the check first (`GET /api/settings/check`, SettingsCheck).
  - It lists what needs fixing, then what's suggested, then what's only
    noted. Each links to the page, and a workspace's tab, it's changed on.
  - Each page shows its own at the top. The website adds whether this
    browser is approved.
  - The sidebar shows how many things need fixing.
  - Then a tile for each workspace (Open or Sealed, what Delta may do,
    keeping, whether it's connected), one to add another, and Delta Host.
- **A workspace**, in tabs:
  - Overview: status, its connectors at a glance, what Delta sees and does,
    attention;
  - Connectors: one card per connector set up, and **Add a connector**. That
    picks Home Assistant, a mailbox (any number), Monarch, message bridges,
    Google Maps or a local model, says what each needs, then walks through
    its setup. One already connected can't be picked again;
  - Privacy: Open or Sealed, what Delta may do, keeping (the days show only
    with a limit), and what comes in from the other workspaces;
  - Model and desks;
  - Advanced: its identity, its log of what crossed, and Remove.

  What only a Sealed workspace uses (what its answers may carry, names,
  speaking) shows only when it's Sealed. Connectors, model and desks show only
  on an approved browser, once the workspace is approved.
- **About you:** your names and time zone, addresses, post office and email
  addresses, kept in Delta's database and sent to every workspace
  ([data.md](data.md), "Facts: typed models").
- **Delta:**
  - its model, key and budgets;
  - usage today (every day, by workspace and model, is on the Usage page);
  - briefs and quiet hours (what may buzz you);
  - checks across workspaces;
  - Advanced: the embedding model.
- **Devices:** the account, devices, browsers and encryption.

The phone has the same pages.

## Moving from today

The picture, the labels and the gate come first, built inside today's Delta,
so nothing is lost when the data moves out.

1. **Labels, records and global ids inside today's Delta.**
   - Today's engine publishes labelled records into the picture, still in one
     process.
   - Model calls go through the gate.
   - Cross-source jobs read the picture, and notifications go through
     candidates.
   - Tests show nothing changed for you.
2. **Tokens, the people index and the directory.**
3. **Commands and jobs**, and the rules that cross workspaces, split by owner
   but still in one process.
4. **Composite outputs:** cards, briefs, chat, notifications, opened on the
   device.
5. **Protocol v2 and connector setup from the website** (setup is half
   built).
6. **HGC moves out**, with a corrected import: merges and conflicts stay
   with Delta, and ids are global.
7. **Personal moves out.**
8. **Settings pages, Delta Host and the setup guide.**
9. **Work** on the laptop, with its local model if the laptop can run one.
