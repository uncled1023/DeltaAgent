# Learning UI: seeing and changing what Delta learns

Commit 8725c6e gave Delta goals, a living life profile, playbooks, an autonomy
ladder with an action queue, a health store, curation, specialist tuning,
compute routing, a learned tool vocabulary, person relations and styles, a
send allowlist and managed calendar blocks. None of the web pages show any of
it. This plan adds pages so every one of those things can be seen and, where it
makes sense, changed by hand.

Rules for every stage:

- **Nothing is read-only that Delta can change.** If Delta can write a value,
  the user can edit it, undo it or turn it off from a page. The endpoint comes
  first, then the page.
- **Edits by the user win.** Edits keep the marks the code already has (life
  profile `UserEditedFields`, playbook/brief `.history`, tier downgrades on
  undo). A hand edit to a tier or a brief counts as the user's choice, so the
  next automatic pass doesn't overwrite it.
- **Pages follow the existing ones.** Plain ES modules, `h()`, `api` /
  `engineApi`, `attempt` → reload, `whileSaving` for relayed rows, `toast`
  with Undo, CSP-safe (no inline style or script). Charts are hand-made SVG
  built with `h()` and use the colours from `delta.css`.
- **Each stage ends with every test passing**, with xUnit tests for each new
  endpoint (same style as `Phase*Tests.cs`). Tick an item when it is
  committed.
- The **desktop app gets every page for free** (WebView2 shows the site).
- **The phone gets each stage in the same branch.** The phone uses native
  pages (`src/Interfaces/Phone/Delta.Phone`, code-only MAUI). A stage isn't
  done until its phone page is.
  - Management screens call the same routes directly through `DeltaClient`,
    as lessons, people notes, cards and tuning do. Their reads are saved for
    offline use.
  - Only changes that must work with no signal go through the sync journal
    (`Sync.cs` kinds). None in this plan need to, so none are added.
  - New pages open from the More sheet (`AppShell.ShowMoreMenu`).

The pattern every stage follows (settled by the review of stage A):

- **Stores own the rules.** Clipping lengths, checking that a child belongs to
  its parent, and "nothing changed, so nothing is written" live in the store,
  so chat, the website and the phone all get them. Routes only read the
  request and pick the status code.
- **Pages send only what changed.** A form that was open doesn't put back
  something changed meanwhile in chat or on the phone.
- **A redraw never loses typing.** Unsaved text is kept in drafts (or the page
  is patched in place) when something next to it changes.
- **Routes return data, not prompt text.** Text written for a brief stays in
  the brief.
- **Links are real global ids** (`owner:kind:id`), chosen with the shared
  `pickItem` (over `GET /items/search`) and opened with `itemHref`.
- **Every route is tested over HTTP** on a loopback server
  (`GoalsRoutesTests.cs`), including the JSON names and refusals.
- **A delete either asks first or can be undone.**
- **What a page edits is in the change log** (H): its row class has
  `[Logged]`, and its editor has a History button (`historyButton`).
- Hub route files hold hub data only. Engine data goes in `EngineApi`, with a
  `/delta` copy where the hub has its own.

Where data lives decides how a page reaches it:

| Data | Store | Route kind | Client |
|---|---|---|---|
| Goals, life profile | DeltaDb | hub (`Program.cs` / own `*Api.cs`) | `api` |
| Actions, autonomy, playbooks | LocalDb (hub **and** each engine) | engine **plus** a `/delta/...` hub copy (like `MapHabits`) | `engineApi` + "Delta" choice in the picker |
| Wellness, outbox, calendar blocks, relations, styles | EngineDb | engine | `engineApi` |
| Curation, routing, vocabulary, specialists, suggestions, tuning | LocalDb (hub) | hub | `api` |

Order of work: A → (review) → G-A → H (the change log) → B + G-B → C + G-C → D (with D3b) + G-D →
E + G-E → F + G-F.

## Navigation

New sidebar entries: **Goals**, **Actions** (badge = staged + pending sends)
and **Wellness**. All three go under "More" on phones. Everything else goes
on an existing page:

- **Notebook** gets a new **Desks** tab, and its People and suggestions
  sections get more.
- **Settings › Delta** gets a **Learning** page: curation, routing, phrases,
  budget, feedback.
- **Today** gets small cards that link to the new pages.

## A. Goals and life profile (`#goals`)

- [x] **A1. Goals API** (`Goals/GoalsApi.cs`, hub). Code that's missing:
  - `Goals.Delete` (hard delete, with milestones and links going with it);
  - `UpdateMilestone` (title, due) and `DeleteMilestone`;
  - a way to clear `TargetDate`: a `clearTargetDate` flag on `Update`;
  - `Review`: per goal, what's overdue, what's next and whether it stalled.
    The brief's `WeeklyReviewSummary` is written from it.

  Routes:
  - `GET /goals?status=`
  - `GET /goals/{id}`
  - `PUT /goals/{id}`
  - `DELETE /goals/{id}`
  - `POST /goals/{id}/milestones`
  - `PUT|DELETE /goals/{id}/milestones/{mid}`
  - `POST /goals/{id}/milestones/{mid}/status`
  - `POST /goals/{id}/links` (gid, label)
  - `DELETE /goals/{id}/links/{lid}`

  Move the existing `GET/POST /goals` and `/life-profile` routes into the
  new file.
- [x] **A2. Goals page.** Filter by status (active / paused / done / dropped).
  - Each goal is a card: title, why, target date with how far off it is, a
    priority pill, and progress (milestones done / total).
  - Open a card to edit it in place, the same as `shopping.js`.
  - Milestones are a checklist: add, rename, set a due date, done / skip,
    delete.
  - Linked items appear as chips that open the item (loop, note, trip and
    so on). "Link…" searches every workspace through `GET /items/search`
    (`Picture/ItemSearch.cs`).
  - The weekly review sits at the top.
- [x] **A3. Life profile panel** on the same page ("Right now"): four fields
  that save on change.
  - A small "you edited this" mark on each user-edited field, with "Let
    Delta update it" to clear the mark.
  - The time Delta last refreshed it (`Refreshed`, apart from `Updated`, which
    a hand edit moves too), and a **Refresh now** button (`POST
    /life-profile/refresh`, which shows the 503 "background paused" state).
  - API change: `PUT /life-profile` also takes `release: [field]`, to drop a
    user-edited mark without clearing the text.
- [x] **A4. Tests:** every route over HTTP, except the refresh (it needs a
  model); a milestone round trip; a delete cascades;
  clearing the target date; releasing a field lets `RefreshAsync` rewrite
  it.

## B. Actions, autonomy and playbooks (`#actions`)

Tabs: **Queue · Autonomy · Playbooks · Sending · Calendar**. Delta's own and
each workspace's are read together, and each row names where it is.

- [x] **B1. Routes** (`ActionsApi.cs`), for each workspace and a `/delta` copy.
  Sending and the calendar are only a workspace's: Delta itself has neither.
- [x] **B2. Queue tab:** what waits (with all of a message's text, where it came
  from and when it goes away), a message's minute counting down, and what was
  decided lately with Undo. The sidebar badge counts what waits.
- [x] **B3. Autonomy tab:** one row for each thing Delta can do, set everywhere
  at once ("Differs" when the places don't agree); how often it was approved or
  undone; "Start over"; and the offers to do something by itself.
- [x] **B4. Playbooks tab:** list, on/off, run now, runs, and an editor. The
  server says what each trigger and step takes (`PlaybookForm.cs`), so the
  website, the phone and the chat follow one set of rules.
- [x] **B5. Sending tab:** whom a playbook may message by itself, how many a
  day, and what was sent. Only a recipient of one of its playbooks can be
  allowed. A message that isn't allowed waits for a tap.
- [x] **B6. Calendar tab:** the time Delta blocked, and taking it off.
- [x] **B7. Tests:** `PlaybookTests.cs`, `Phase3ActionsTests.cs`.

What had to work first, or the page would have shown settings nothing followed:

- Autonomy levels are followed for what Delta notices, and "only at home" for
  playbooks. Every trigger fires (`PlaybookRunner.cs`, every minute).
- An action is done once, however many times it's tapped. A failed undo stays
  "done", and says why.
- A travel block is before the event it's for. A stopped message is in the log.
- A message is sent at most once. It's marked "may have been sent" before it
  goes, and stays so when whoever sends it doesn't answer or Delta stops.
- A message in its minute is checked again as it goes: turned off meanwhile, or
  over ten minutes late, it waits for a tap.
- How the house and people were is kept (`WatchedStates`), so a restart is
  nobody arriving, and what happened while nobody looked isn't news.
- Locking a door or closing a gate has no Undo, on purpose: that would put an
  unlock button in a notification.

## C. Wellness (`#wellness`)

- [x] **C1. API** (`HealthApi.cs`, `HealthSync.cs`):
  - `GET /wellness?days=` (1 to 90): the days, workouts, sources, and which
    fields can be typed in;
  - `POST /health/connectors/{name}/sync` starts a fetch and answers at once;
    the page looks again until it's in. One fetch at a time, whether the page
    or the two-hourly job started it. 409 says why it can't;
  - `PUT /health/connectors/{name}` (enabled). Off means nothing is fetched,
    and what a phone sends is ignored;
  - `PUT /health/days/{day}` types in a day's values, or takes them away. What
    a device knows is never replaced, and the answer names what was kept;
  - `POST /health/workouts`, and `DELETE /health/workouts/{id}` for typed ones.
- [x] **C2. Page** (`js/wellness.js`, charts in `js/chart.js`):
  - **Today strip:** a low-recovery notice, sleep (with deep and REM), Body
    Battery, resting HR, HRV, stress, steps and active minutes. When today has
    nothing yet it shows the latest day, under its own date.
  - **Trends:** 7, 30 or 90 days of sleep, resting HR, HRV, Body Battery and
    steps, a chart each. A missing day is a gap, never a zero. The pointer or
    arrow keys read a day; "Show the numbers" has them as a table.
  - **Workouts,** and deleting typed ones.
  - **Sources:** last fetch, last error, a switch, Sync now, and Connect when
    it isn't set up. Health Connect shows once a phone has sent something.
  - **Fill in a day** and **Add a workout.**
  - The workspace picker shows only workspaces that have health data.
- [x] **C3. Today card:** one line that links to `#wellness`, only when there
  is data for today.
- [x] **C4. Tests:** `WellnessTests.cs`.

What was wrong underneath, and is fixed:

- Low recovery went by Body Battery *now*, so every evening looked like a bad
  night. It goes by the day's peak.
- Typed-in days and workouts are in the change log and can be put back. What a
  watch sends isn't, so it doesn't flood it.
- Undoing what was typed goes field by field and leaves the watch's numbers
  alone, though the log never saw them arrive (`HealthReverters.cs`).
- A day Garmin didn't answer for is remembered and asked for again. It used to
  count as read, and stayed a gap.

Not done: nothing on the phone reads Android's Health Connect yet, though the
server takes it (`POST /health/ingest`) and Settings says the phone app does.

## D. Notebook: suggestions, desks, people

**As built** (where it differs from the items below):

- **Desks belong to where they run.** Each workspace process has its own
  desks, briefs and notes, and runs its own tuner; Delta runs only the daily
  review. So the routes are per process (`DesksApi.cs`): `/specialists…?in=`
  for a workspace, `/delta/specialists…` for Delta's. The page shows them
  together, each naming where it is.
- **A drafted brief waits on its desk**, not among the suggestions
  (`POST /specialists/proposals/{id}`). A workspace's was never shown
  anywhere before.
- **Undoing a brief brings back the notes folded into it.** A reworded
  summary can no longer replace a brief.
- **`People.ReadVersion`** has everyone read once more, over the following
  nights. `NoteVersion` would have re-read only people with something to ask
  about.

- [x] **D1. Auto-kept this week.** Render `autoKept` from `GET
  /suggestions`, with Undo (`POST /suggestions/{id}/undo`).
  - Give `specialistBrief` and `autonomyUpgrade` their own look: show the
    brief as a diff against the current brief, and the upgrade's pattern
    with old tier → new tier. They no longer fall into "About you".
- [x] **D2. Desks tab.** A new `GET /specialists` returns, for each desk:
  - name, what it covers, and which workspaces have it on;
  - the current brief, and whether an override is active, with its history
    entries;
  - its notes, including retired ones (from `SpecialistNotes.All`).

  Actions: edit the brief by hand (`PUT /specialists/{name}/brief`, written
  with `.history` like `ApplyBrief`), Undo the brief, retire / restore /
  remove a note, and **Tune now** (`POST /specialists/tune?force=true`,
  showing the report lines).
- [x] **D3. People: relations and style.** On a person's page:
  - **Relations:** a list with pending ones on top (Keep / Turn down),
    add a relation (person, relation, person), remove.
  - **Communication style:** five fields, edited in place.
  - Endpoints (engine): `GET /people/{name}/relations`, `POST
    /people/relations`, `POST /people/relations/{id}/decide`, `DELETE
    /people/relations/{id}`, and `GET|PUT /people/{name}/style`.
  - Add `relations` and `style` to `PersonProfile` so the page needs only
    one load.
- [x] **D3b. Delta proposes relations and styles.** Today nothing calls
  `AddRelation`, `SetStyle` or `DecideRelation`. The People job reads each
  person's new messages with one model call (`People.ReadAsync`); this adds
  two things to that same call:
  - **`relations`:** `{relation, other, why}`, only for relationships the
    messages state in so many words. This keeps the job's existing rule
    against working out who's related to whom from hints. They're written
    with `AddRelation(source: Texts|Email)`, so they arrive **pending**.
    The `why` (the evidence) is stored on a new `PersonRelation.Why`
    column.
  - **`style`:** the five style fields, as observed. They fill only the
    fields the user hasn't edited. `PersonStyle` gets `UserEditedFields`,
    which works the same way as the life profile (EF migration): a field
    the user edits is never overwritten, and "Let Delta update it" releases
    it.
  - The other person in a relation is resolved through `Contacts.NameFor`,
    so "my sister Robin" points at the same person as the contact card.
  - Bump `People.NoteVersion`, so people already read are read again once
    under the new rules (the existing versioned re-read).
  - Pending relations show on the person's page with Keep / Turn down, and
    in the Notebook's pending people count.
  - Tests: a stated relation is proposed as pending and a hinted one isn't
    (prompt contract, checked with a stubbed model answer); a user-edited
    style field survives a learned update; a turned-down relation isn't
    proposed again.
- [x] **D4. How I work:** a "Run tuning now" button (`POST /tuning/run`).
  Show tuning trials next to the changes.
- [x] **D5. Tests:** the specialists GET shape; a brief edit writes history
  and undo restores it; the relation decide/remove life cycle; style upsert.

## E. Settings › Delta › Learning (`#settings/delta/learning`)

- [x] **E1. The weekly tidying** (`Curation`):
  - Runs from Delta itself and every workspace, together. Open one to see each
    thing it did, what replaced it, why, and how it stands now, with **Bring
    back**. **Tidy now**, for each place.
- [x] **E2. How hard it thinks** (`ComputeRouter`):
  - Every kind of question with its model, effort and how its answers went.
    Choosing pins it (`ComputeRouteRule.Pinned`): Delta goes by it exactly,
    also below where it starts, and `RecomputePolicies` leaves it alone. **Let
    Delta decide** gives it back.
  - The last 50 answers, as a compact table.
- [x] **E3. Learned phrases.** Phrase → tool, with hits and last seen, and
  **Forget** (put back from its history).
- [x] **E4. Budget and log:** how much of today's budget is used and where
  learning pauses, for each place; and what the user did with what Delta
  produced, by kind, from every place in order.
- [x] **E5. Tests:** `LearningRoutesTests`, over HTTP.

**As built** (`LearningApi.cs`):

- Each process tidies its own memory, so `/learning/...` is an engine route
  (`?in=`), and Delta's own is `/delta/learning/...`, as with the desks. It
  took the place of `/curation`, which only showed Delta's own.
- `/routing` is only Delta's: its chat is what routes.
- A run keeps typed items (`CurationItem`), not sentences; older runs' sentences
  are still read. What each says is read from where it lives, so something
  erased is gone from the run too.
- What the user brought back isn't set aside again, and rules proposed as one
  aren't proposed again while they wait or once they're turned down
  (`Curation.Unsettled`). Left to expire, or undone in History, counts too.
- Rules kept as one now take the place of the ones they say. Before, keeping
  the new rule left the old ones beside it. One reworded since stays. Delete
  the new one later, and its run offers the old ones back.
- Erasing something also takes what the runs and proposals said of it, and the
  proposals' own history (`Curation.Forget`). The proposal it was kept from
  goes whole.

## F. Today and presence

- [x] **F1. Desktop presence chip** in the sidebar foot / Today header:
  available, in a meeting, presenting, deep focus or away (from `GET
  /presence/desktop`), and "holding non-urgent" while it applies.
  Read-only.
- [x] **F2. Today cards:**
  - "Waiting for you": staged actions with Approve, linking to `#actions`.
  - "Goals this week": milestones due within 7 days.
  - The readiness line (C3).

**As built** (`DesktopPresence.Map`, `Goals.DueWithin`, `presence.js`, `today.js`):

- With no PC reporting, `GET /presence/desktop` gives no state, and there's no
  chip. Before, it said "available", which nothing knew.
- On a wide window the chip is at the foot of the sidebar, on every page; on a
  narrow one, under Today's greeting.
- What waits is asked of each place by the page, as on Actions, after Today is
  up: a workspace that's slow doesn't hold Today up. It's asked for each time
  Today is opened.
- Each row says what it would do, not only its title. What didn't change isn't
  drawn again, and a tap right after a change does nothing, so a new row can't
  take a tap meant for another. A place that didn't answer is named, also when
  nothing else waits.
- A message is never approved from Today. Its row opens Actions, where all of
  it can be read first.
- "Goals this week" also has what's overdue. `/today` sends only the day, so a
  copy the phone saved still says "tomorrow" on the right day.

## G. Phone (native pages, one per stage)

Each stage's phone page lands with that stage. All of them use the same
routes as the web pages, through `DeltaClient`.

- [x] **G-A. Goals** (`GoalsPage.cs`, under More):
  - goals by status, each opening to its own page (`GoalPage`) with its
    fields, a milestone checklist (tap to tick) and links;
  - "Right now" as four fields with "changed by you" marks.
  - What isn't drawing (`Assistant/GoalForm.cs`) is tested on plain .NET.
- [x] **G-B. Actions** (`ActionsPage.cs`, `PlaybookPage.cs`, under More): all
  five tabs, with the playbook editor drawn from the same form as the website.
  - What isn't drawing (`Assistant/ActionForm.cs`) is tested on plain .NET.
- [x] **G-C. Wellness** (`WellnessPage.cs`, `DayChart.cs`, under More): the
  same as the website, and the line on Today. Slide along a chart to read a day.
  - What isn't drawing (`Assistant/WellnessForm.cs`) is tested on plain .NET.
- [x] **G-D. Notebook:** auto-kept with undo, Desks, and person relations
  and style on `PeoplePage`.
- [x] **G-E. Learning** (`LearningPage.cs`, under Settings › Delta): the same as
  the website, with a page for a run and one for the log.
  - What isn't drawing (`Assistant/LearningForm.cs`) is tested on plain .NET.
- [x] **G-F. Today:** the same cards as the web, and the chip under the
  greeting (`TodayForm.cs`). What waits isn't shown from a saved copy: it could
  be approved already.

**Seen on a phone** (Pixel 9 Pro, 2026-12-21, made-up data): every page above and
History. What that changed:

- A date can be picked in the past where that makes sense (`DateField.Earliest`
  and `Latest`): every date picker started at today.
- A form that isn't saved by itself is an `IKeepsTyping` (goal, playbook, a
  desk's brief). Leaving it with changes, by the arrow, the back gesture or
  another tab, asks first; `AppShell` does it for all of them.
- An offer to do something by itself, and "Allow someone", say whose they are,
  on the website too.

## H. The change log (`#history`)

Every change to what the user and Delta decide or edit, with who, when and why,
and putting it back. How it works: [data.md](data.md), "The change log".

- [x] **H1. Recording:** `[Logged]` tables, triggers, `ChangeScope`, and every
  background service a `Job`, so its changes carry its name.
- [x] **H2. Routes** (`ChangesApi`), for each workspace and a `/delta` copy:
  list and filter, put back one change or a whole group (409 with what changed
  since, then `force`), erase for good, and what was asked in chat.
- [x] **H3. History page:** Delta's log and each workspace's as one. Filters
  for who, what, where, name and date. A History button on goals, "Right now",
  loops, shopping, bookings, memories, facts, How I work and notes about
  people.
- [x] **H4. Phone:** `HistoryPage.cs`, the same, under More and from the
  screens for the items above.
- [x] **H5. Learning:** what the user puts back of Delta's own changes is
  feedback Reflection reads.

## Decided (2026-12-21)

- History is kept indefinitely, with "Erase for good" for one item. The change
  log is built before stage B.

- Delta proposes relations and styles (D3b), in this branch.
- Phone pages are built in this branch, with each stage (G).
- Navigation: the three new top-level pages (Goals, Actions, Wellness), under
  More on phones.
