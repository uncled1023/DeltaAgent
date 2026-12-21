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
  The **phone** uses native pages, so its work is a separate stage at the end.

Where data lives decides how a page reaches it:

| Data | Store | Route kind | Client |
|---|---|---|---|
| Goals, life profile | DeltaDb | hub (`Program.cs` / own `*Api.cs`) | `api` |
| Actions, autonomy, playbooks | LocalDb (hub **and** each engine) | engine **plus** a `/delta/...` hub copy (like `MapHabits`) | `engineApi` + "Delta" choice in the picker |
| Wellness, outbox, calendar blocks, relations, styles | EngineDb | engine | `engineApi` |
| Curation, routing, vocabulary, specialists, suggestions, tuning | LocalDb (hub) | hub | `api` |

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
  - a way to clear `TargetDate`: `Update` takes `Optional<DateOnly?>`, or
    a `clearTargetDate` flag.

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
    so on). "Link…" searches `/notebook/relevant`.
  - The weekly review text sits at the top.
- [x] **A3. Life profile panel** on the same page ("Right now"): four fields
  that save on change.
  - A small "you edited this" mark on each user-edited field, with "Let
    Delta update it" to clear the mark.
  - The time Delta last refreshed it, and a **Refresh now** button (`POST
    /life-profile/refresh`, which shows the 503 "background paused" state).
  - API change: `PUT /life-profile` also takes `release: [field]`, to drop a
    user-edited mark without clearing the text.
- [x] **A4. Tests:** every route; a milestone round trip; a delete cascades;
  clearing the target date; releasing a field lets `RefreshAsync` rewrite
  it.

## B. Actions, autonomy and playbooks (`#actions`)

Tabs: **Queue · Autonomy · Playbooks · Sending · Calendar**, with a workspace
picker. The picker includes "Delta" for the hub's own LocalDb.

- [ ] **B1. Hub copies.** Map a `MapActions(group)` like `MapHabits`, on the
  engine group and on `/delta`, so the hub's own queue and playbooks can be
  reached.
- [ ] **B2. Queue tab:**
  - Staged actions show title, summary, kind icon, the insight that led to
    them, and how long until they expire (48 h). Each has Approve and
    Dismiss.
  - Pending sends show a live 60 s countdown and Cancel.
  - Recent actions show their result note, with Undo while an undo payload
    exists.
  - A page-level `whileSaving` handles relayed rows. The sidebar badge
    comes from `refreshBadge`.
  - Endpoint missing: `POST /actions/{id}/dismiss`. Today the only way to
    dismiss is `/items/{gid}/dismissAction`.
- [ ] **B3. Autonomy tab:**
  - One row per pattern: tier (Inform → Stage → Act & tell me →
    Autonomous), approvals in a row (n/4 toward the next tier), undos, and
    any upgrade on offer.
  - **Set the tier by hand** through a new `PUT /autonomy/{patternKey}
    {tier}`, which calls `Actions.SetTier`. Setting it resets
    `ConsecutiveApprovals`, and that is logged to the audit log.
  - Also `DELETE /autonomy/{patternKey}`, to forget a pattern.
  - Pending `autonomyUpgrade` suggestions show inline, with Keep / Turn
    down.
- [ ] **B4. Playbooks tab.** A list showing enabled state, trigger, tier,
  cooldown, last run and recent runs.
  - The editor covers name, description, enabled, tier and cooldown; the
    trigger kind with config (a form for each kind: schedule time and days,
    presence state, home entity and state, minutes before an event, insight
    kind); conditions (quiet hours, days, at home only); and steps (kind,
    title, payload as checked JSON, undo payload).
  - Endpoints:
    - `POST /playbooks`
    - `PUT /playbooks/{id}`: `Playbooks.Update` grows to take trigger kind
      and conditions.
    - `POST /playbooks/{id}/run`: runs `ExecutePlaybookAsync` now, still
      subject to the tier.
    - `GET /playbooks/{id}/runs`
- [ ] **B5. Sending tab** (engine only):
  - The send allowlist, with contact, channel, recipient, rule and
    max/day. Add calls the unused `MailOutbox.Allow`; revoke and re-enable
    are also here.
  - The outbound log (drafts, sent, cancelled, failed).
  - Endpoints: `POST /outbox/allowlist` and `PUT
    /outbox/allowlist/{id}` (enabled, maxPerDay).
- [ ] **B6. Calendar tab.** Managed blocks (title, when, source), with
  "Remove block" and "Open in Google".
  - Endpoint: `DELETE /calendar/blocks/{id}`, which calls
    `RemoveManagedBlockAsync`.
  - If Google Calendar isn't connected, this tab shows a link to the
    connector card.
- [ ] **B7. Tests:** hub and engine routing for both maps; set-tier, then
  approve keeps counting from the new tier; playbook create/update/run;
  allowlist add obeys the Open-workspace rule; a block delete removes the
  Google event (faked).

## C. Wellness (`#wellness`)

- [ ] **C1. API.** Missing endpoints:
  - `POST /health/sync` (Garmin now, which reuses
    `GarminConnector.SyncAsync` and returns the new connector state);
  - `POST /health/manual` (a day's values or a workout, with source
    `manual`, through the existing upsert);
  - `DELETE /health/workouts/{id}` (manual entries only);
  - `PUT /health/connectors/{name}` (enabled).
- [ ] **C2. Page:**
  - **Today strip:** readiness note (with the low-readiness look when
    `IsLowReadiness`), sleep (with deep/REM breakdown), body battery
    high/low/now, resting HR, HRV with its status, stress, steps and active
    minutes.
  - **Trends:** 7 / 30 / 90-day switch and SVG sparklines/bars for sleep,
    resting HR, HRV, body battery and steps. Missing days show as gaps, not
    zeros.
  - **Workouts:** type, duration, distance, average HR, load. Manual ones
    can be deleted.
  - **Sources:** Garmin and Health Connect with last sync, last error, an
    enable switch and Sync now. A source that isn't set up links to
    Settings › Connectors.
  - **Add manually:** a dialog.
  - The workspace picker shows only workspaces that have health data.
- [ ] **C3. Today card:** a one-line readiness summary that links to
  `#wellness`, shown only when there is data.
- [ ] **C4. Tests:** sync endpoint with a faked connector; a manual upsert
  does not overwrite device fields from other sources; day ranges.

## D. Notebook: suggestions, desks, people

- [ ] **D1. Auto-kept this week.** Render `autoKept` from `GET
  /suggestions`, with Undo (`POST /suggestions/{id}/undo`).
  - Give `specialistBrief` and `autonomyUpgrade` their own look: show the
    brief as a diff against the current brief, and the upgrade's pattern
    with old tier → new tier. They no longer fall into "About you".
- [ ] **D2. Desks tab.** A new `GET /specialists` returns, for each desk:
  - name, what it covers, and which workspaces have it on;
  - the current brief, and whether an override is active, with its history
    entries;
  - its notes, including retired ones (from `SpecialistNotes.All`).

  Actions: edit the brief by hand (`PUT /specialists/{name}/brief`, written
  with `.history` like `ApplyBrief`), Undo the brief, retire / restore /
  remove a note, and **Tune now** (`POST /specialists/tune?force=true`,
  showing the report lines).
- [ ] **D3. People: relations and style.** On a person's page:
  - **Relations:** a list with pending ones on top (Keep / Turn down),
    add a relation (person, relation, person), remove.
  - **Communication style:** five fields, edited in place.
  - Endpoints (engine): `GET /people/{name}/relations`, `POST
    /people/relations`, `POST /people/relations/{id}/decide`, `DELETE
    /people/relations/{id}`, and `GET|PUT /people/{name}/style`.
  - Add `relations` and `style` to `PersonProfile` so the page needs only
    one load.
  - *Open question (below):* nothing in Delta proposes relations or styles
    yet.
- [ ] **D4. How I work:** a "Run tuning now" button (`POST /tuning/run`).
  Show tuning trials next to the changes.
- [ ] **D5. Tests:** the specialists GET shape; a brief edit writes history
  and undo restores it; the relation decide/remove life cycle; style upsert.

## E. Settings › Delta › Learning (`#settings/delta/learning`)

- [ ] **E1. Curation:**
  - Runs list (time, counts, summary). Open a run to see its `DetailJson`
    items, each with **Restore** (facts: `/profile/{id}/restore`; notes:
    `/specialists/notes/{id}/restore`).
  - **Run now.**
  - Endpoint: `GET /curation/{id}`, which shows the detail with each
    item's current state, so restored items show as restored.
- [ ] **E2. Routing:**
  - A rules table: domain, model tier, effort, successes / friction.
    **Pin** a domain to a tier or effort, or **Reset** it to learned. This
    needs a `Pinned` flag on `ComputeRouteRule` (EF migration) so that
    `RecomputePolicies` leaves pinned rules alone.
  - Recent outcomes, shown as a compact log.
- [ ] **E3. Learned phrases.** Phrase → tool, with hits and last seen.
  **Forget** uses `DELETE /routing/phrases` with `{phrase, tool}`, which
  calls `ToolVocabulary.Forget`.
- [ ] **E4. Budget and feedback:**
  - How much of the 75% learning budget has been spent this period. This
    needs the budget figures added to `GET /routing` or a small `GET
    /learning/budget`.
  - The feedback log (`GET /feedback`), filterable by kind.
- [ ] **E5. Tests:** a pinned rule survives recompute; phrase forget; the
  curation detail shows restored state.

## F. Today and presence

- [ ] **F1. Desktop presence chip** in the sidebar foot / Today header:
  available, in a meeting, presenting, deep focus or away (from `GET
  /presence/desktop`), and "holding non-urgent" while it applies.
  Read-only.
- [ ] **F2. Today cards:**
  - "Waiting for you": staged actions with Approve, linking to `#actions`.
  - "Goals this week": milestones due within 7 days.
  - The readiness line (C3).

## G. Phone (native pages)

- [ ] **G1.** Native pages, the same as the web ones, in the order Actions →
  Goals → Wellness → the Notebook additions, all using the same
  endpoints. This is planned separately once A–F are done.

## Open questions

1. **Person relations and styles are never written by Delta.** Nothing calls
   `AddRelation`, `SetStyle` or `DecideRelation`. D3 lets the user fill them
   in by hand. Should Delta also *propose* them (the People job writes
   relations as `pending` and styles from message history), as a stage
   in this branch?
2. **Phone pages in this branch or later?** Stage G is written as later.
3. **Navigation:** three new top-level pages (Goals, Actions, Wellness), as
   above, or fewer, e.g. Goals under Notebook?
