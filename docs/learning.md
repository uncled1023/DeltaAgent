# Delta learns: design

Goal: Delta should **learn** about you, **notice** things you miss, **find
patterns** in your life, and **get better at its own job** over time.

**Status:**
- **Built:** step 1, feedback plus correction-driven extractors (sections 1
  and 5a). How it works is in
  [delta.md](delta.md#learning-from-corrections).
- **Built:** step 2, the watchtower (section 3), in
  [delta.md](delta.md#the-watchtower-what-youd-miss-watchtowercs-insightscs-mailnoticescs).
  Not done from that section: passport and license expiry, and cold email
  threads (those need step 3's per-person baselines).
- **Built:** step 3, patterns (section 4), in
  [delta.md](delta.md#patterns-what-you-do-regularly-activitycs-patternscs).
  It covers money, deliveries, texts, mail, calls, things you ask Delta, and
  home presence; HA history beyond `person.*` isn't read yet.
- **Built:** step 4, reflection: suggested facts and lessons (sections 2 and
  5b), in
  [delta.md](delta.md#reflection-what-delta-learns-on-its-own-reflectioncs-suggestionscs).
  Lessons are called rules in the app (the Notebook's How I work).
- **Built:** step 5, measured self-tuning (section 5c), in
  [delta.md](delta.md#self-tuning-delta-measures-and-adjusts-itself-selftuningcs-tuningcs).
  What's tuned today: when nudges and briefs are sent, the re-check threshold,
  and rules for spotting your items. Not tuned: `MemoryMinScore` (nothing
  labels which memories were relevant yet), and the 41 hand-checked emails
  from the 2026-11-25 eval aren't part of the set (they were never stored in
  Delta's database).

## Where Delta is today (2026-11-27, live `delta.db`)

- **Plenty to learn from:** 7,256 emails, 3,941 texts, 195 loops, 43
  bookings, 21 topics, 45 chat exchanges (`episodes`).
- **Almost nothing learned:** About you holds 1 fact. Facts from topics stay
  inside their memory unless you promote them.
- **Your corrections are wasted:** about 45 loops you marked *done* and 4
  *won't do*, plus 11 that Delta's own email recheck closed as *not mine*.
  None of it reaches the extractors, so they keep making the same mistakes.
  There's also no way to say "this isn't mine": Done and Won't do are the only
  ways to clear an item.
- **No feedback on what Delta says first:** 12 notifications (9 briefs,
  2 nudges). Delta doesn't know if you opened, ignored or dismissed any of
  them.
- **Every source is read on its own:** email, texts, calendar, trips and loops
  each have their own worker. Nothing looks across all of them at once.
- **Home Assistant is hands only:** Delta calls HA but never reads its
  history (`/api/history`, `/api/logbook`).

## One loop for all four goals

```
 sources ──> signals ──> detectors ──> insights ──> delivery ──> your reaction
 (email,      (one         (rules +      (table,      (brief,       (accept, dismiss,
  texts,       event        stats +       evidence,    nudge,        correct, ignore)
  calendar,    log)         LLM pass)     confidence)  Notebook)          │
  HA, chat)                                                               │
     ▲                                                                    │
     └───────────── feedback tunes detectors, prompts and timing ─────────┘
```

Everything below is a piece of that loop. **Nothing Delta learns becomes
permanent context without your OK.** That's the same rule the Notebook uses
today, so a bad guess or a prompt injection can't settle in.

## 1. Feedback: record what happened (the foundation)

Learning needs outcomes. One `feedback` table: `(ts, subject_kind,
subject_id, signal, detail)`.

| Signal | Where it comes from |
|---|---|
| loop `notMine`, `wontDo`, `done`, reopened | Loops screen (already stored, just not used) |
| notification opened, dismissed, ignored for 12 h | the app reports Android notification taps and dismisses (`POST /api/feedback`) |
| insight 👍 / 👎 / "don't tell me this again" | buttons on the notification and in the Notebook |
| chat correction ("no, I meant…", rephrasing within 60 s, undoing an action) | the topic checker, which already reads each exchange, also flags corrections |
| tool error, empty result, "I couldn't find…" answers | `DeltaAgent`, at answer time |

## 2. Learn: Delta proposes, you approve

A nightly **reflection** job (Sonnet, about 30–60k tokens) reads the day's
topics, episodes and feedback. It proposes Notebook entries:
- **Facts and preferences:** "Jordan prefers morning appointments", "Robin likes
  window seats".
- **Defaults:** your usual alarm label or timer length, the calendar you add
  events to, how you like replies worded.
- **People:** a new name that keeps coming up, a relationship it inferred
  ("Caleb seems to be a coworker at HGC").

The proposals land in a **Suggested** section of the Notebook with the
evidence behind each one: ✓ adds it to About you, ✕ rejects it, and the
rejection is remembered so it isn't proposed again. Facts from your own
words in chat can be accepted from the morning brief ("I learned 2 things
yesterday, keep them?").

What it reads is limited to your chat, your own corrections, and the typed
fields the quarantined extractors already produce. Never raw email bodies.

## 3. Notice: a watchtower across sources

Deterministic **detectors** run after each sync and once a day. Each is a
small C# class that returns insights with evidence and a link. They're cheap
and testable, and they never make things up.

- **Schedule:** a meeting during a flight; two events at once; an event with
  no travel time from the last one; a trip with no hotel for some nights.
- **People:** a birthday in 10 days with no gift loop; someone who has texted
  twice with no reply (unlike your usual pattern with them); a thread with
  someone you usually answer quickly that has gone cold.
- **Promises:** something you said you'd do in a text or email, with a date
  that has passed and no loop closing it.
- **Money and renewals:** subscription or renewal emails, price increases,
  trial-ending notices, a charge that appears twice.
- **Deliveries and travel:** a package arriving while you're away; a
  check-in window; a passport or license expiry mentioned in email.
- **Home** (HA history): door unlocked or garage open late at night, a leak
  or smoke sensor, anything left on while everyone is away. These go through
  HA's own entities, read only.

Then **one LLM pass a day** (Sonnet, no tools) reads a compact digest: the
next 7 days of schedule, open loops, quiet threads, trips and new insights. It
answers one question: "What would a sharp chief of staff point out that the
rules missed?" Its output goes through the same insights table, so it gets the
same feedback and the same suppression.

Insights are de-duplicated by key, ranked by urgency × confidence × your past
reactions to that kind, and delivered through what exists: urgent ones as a
nudge (inside the daily budget and quiet hours), the rest in the brief.

## 4. Patterns: what you usually do

A **patterns** job (statistics in C#, no model) runs nightly over the
history already stored, and writes a `patterns` table: kind, subject,
period, typical time, confidence and evidence count.

- **Rhythms:** recurring times for calendar items, alarms, timers, and HA
  routines (when lights go off, when the house empties). Found with
  inter-arrival times (median and spread), so "every ~9 days" counts, not
  only weekly.
- **Consumption:** how often an item comes back on the shopping list, so it
  can be suggested before you run out ("milk was last added 8 days ago; it's
  usually every 9").
- **Communication:** your normal reply time per person and channel, who you
  talk to when, and which emails you always ignore.
- **Your engagement with Delta:** what times you open briefs, which nudge
  kinds you act on, and which you dismiss.

Patterns are used three ways:
1. As **baselines for the watchtower**: "unusual" means unusual *for you*
   (the cold-thread and unreplied-text detectors above depend on this).
2. As **suggestions**: "you set a 6:30 alarm every weekday; want it set
   automatically?" Accepting creates the routine. Delta never acts on a
   pattern without asking first.
3. In the Notebook, under **Patterns**: visible, editable, deletable, like
   facts.

## 5. Improve itself: lessons, gated by measurement

Three levels, from safest to boldest:

**a. Learn from corrections (the extractors).**
- Every *not mine*, *won't do* and reopened loop becomes a **labelled
  example**: the email or text's typed fields plus your verdict.
- The quarantined extractors (`Quarantine.cs`, mail triage, texts) get the
  most similar past corrections as few-shot examples, found with the
  embeddings `MemoryIndex` already uses.
- This attacks the failure the 2026-11-25 eval found: asks aimed at someone
  else counted as yours.
- Versioned: when the examples change, recent open loops are re-checked under
  the new version (the same as the existing `email-recheck`).

**b. Lessons for the chat agent.**
- The nightly reflection also looks at what went wrong: corrections, tool
  errors, re-asks and dismissed nudges.
- It writes short **lessons** ("When Jordan says 'the lights', he means the
  living room", "Don't include weather in the evening brief"). They're stored
  in a `lessons` table and shown in the Notebook as **How I work**.
- Approved lessons sit in the cached prompt prefix next to the pinned core,
  with their own cap. Editing them re-caches.

**c. Measured self-tuning (prompts, thresholds, timing).**
- A **regression set** is built automatically from your labels: corrected
  loops, accepted and rejected insights, and the 41 hand-checked emails from
  the eval.
- Delta can propose a change to one of its own prompts or thresholds
  (`MemoryMinScore`, nudge times, detector settings). The change is scored
  on the set first, and offered to you only if it beats the current version
  ("Triage prompt v4: 95.1% vs 92.7%. Switch?").
- Timing tunes itself within limits: brief time, which nudge kinds are
  worth a notification, and the daily budget per kind, all from engagement.
- Delta never edits its own code, never widens its own tools, and never
  changes anything outside its own settings without your OK.

## Cost

On Claude credit, per day: reflection about 30–60k tokens, the watchtower
pass about 20–40k, and correction examples add about 1–2k per extraction.
That's under 5% of the 3M background budget. Detectors and patterns are
plain code and cost nothing. Each new job gets its own name in `UsageByJob`.

## Suggested build order

1. **Feedback + correction-driven extractors (1, 5a).** This has the most
   real data right now (15 labelled mistakes), it's measurable, and every
   later step needs the feedback table.
2. **Watchtower detectors + the daily "what did I miss" pass (3).** The most
   visible win.
3. **Patterns (4),** including HA history, which also sharpens the
   watchtower's "unusual for you".
4. **Reflection: suggested facts and lessons (2, 5b).**
5. **Measured self-tuning (5c),** once enough labels have built up.
