# Delta: the personal agent service

Delta is the assistant's brain: a small ASP.NET Core (.NET 10) service on the
home server that runs as the **Delta** Windows Service. It uses Claude
through the Anthropic API, with the Max plan's included monthly API credit,
and uses Home Assistant as its hands. The design and the reasons for it are
in `reports/Personal assistant agent architecture.md`.

```
watch ─Garmin─> phone app ─┬─> HA built-in commands (instant: lights, weather, time)
                           ├─> Delta  POST /api/ask  (everything else)
                           │     └─ Claude (Haiku 5.5) ─tools─> Home Assistant REST
                           └─> HA's own LLM agent, if Delta can't be reached
```

## What it can do (phase 1)

Each tool is narrow and typed and maps to one specific HA call
(`src/Core/Delta.Agent/DeltaTools.cs`). There is no generic "call any service"
tool.

| Tool | Does |
|---|---|
| `setAlarm`, `setTimer`, `setReminder` | The `phone_*` scripts (Clock alarms and timers, reminders); see [phone-control.md](../interfaces/phone-control.md) |
| `phoneSetting` | Do not disturb, ringer mode, flashlight |
| `getCalendarEvents`, `createCalendarEvent` | Google Calendar through HA (`calendar.get_events` / `create_event`) |
| `getTodos`, `addTodo`, `completeTodo` | The notes and reminders lists in HA: read, add, check off (`todo.update_item` by uid; what the user said is matched to the item forgivingly, `TodoMatch.cs`) |
| `addShopping`, `shoppingList`, `gotShopping`, `removeShopping` | The shopping list, Delta's own (see [The shopping list](#the-shopping-list-shoppingcs)): add with amount, note and store; the list by store plus what's usually bought by now; check off ("got them" after a store nudge); take off |
| `home_*` | The house through HA's own Assist tools over its MCP server: live state, on/off, light brightness and color, thermostat, media, exposed scripts (`HomeTools.cs`, [home-assistant.md](../connectors/home-assistant.md)) |
| `homeControl` | One sentence to HA's built-in intent agent: the watch's instant commands, routines and the weather. The chat model uses the `home_*` tools instead once they're loaded |

| `searchMemory` | Searches earlier topics (summaries, facts, open items) |

## One conversation, split into topics

Delta keeps **one continuous conversation**, shared by the phone app and the
watch, and stored in `delta.db` (`messages`). Behind the scenes it is split
into **topics** (`ThreadStore.cs`, `TopicManager.cs`):

- **What the model sees:** only the **open topic** (up to its last 30
  messages), plus:
  - short summaries of the last 5 closed topics
  - up to 3 older topics that match the question (SQLite FTS5 search)
  - the `searchMemory` tool for digging further back
- **When a topic closes:**
  - after 2 hours with no messages (checked before answering)
  - when the subject changes: after each reply, Haiku checks in the
    background whether the latest exchange started a new subject; if so,
    that exchange moves into a new topic
  - when you tap **New topic** in the app
  - when a topic reaches 40 messages
- **Packaging:** each closed topic becomes a memory: a title, a 1–3 sentence
  summary, lasting personal facts, and open items (offers or follow-ups not
  yet answered). The packaging prompt uses the user's name, never
  he/she/his/her, and leaves out trivia and anything the tools already show
  (calendar events).

**Tested (2026-11-23, scratch database):**
- "And on Thursday?" stayed in the calendar topic.
- News about a visiting sister, and then an octopus question, each started a
  new topic. "Another one, please" stayed with the octopus topic.
- After New topic, "What should I cook when my sister visits?" still knew what
  she likes, from the packaged memory.

## Memory: what Delta knows and remembers

Like Cortana's Notebook, everything Delta keeps about you is visible and
editable in the app (**Memory** under More, `NotebookPage.cs`): Facts, Past chats and Habits.
Your rules are in Settings.
- **About you** (`ProfileFacts`): lasting facts. ★ **Pinned** ones are
  always in Delta's context; the rest are recalled when relevant (see below).
  - **Adding:** in Memory, or by telling Delta "remember that…" (the
    `remember` tool).
  - **Editing:** tap a fact to edit it; ✕ deletes it.
  - Your names, email and postal addresses and post office aren't facts
    here: they're typed, in Settings → About you (docs/data.md, "Facts").
    Telling Delta one ("my PO box is 118") proposes it (`proposeDetail`),
    asked as a "Delta asks" card until you say yes; `yourDetails` reads
    them.
- **Memories** (packaged topics): search them, or tap one to edit its title,
  summary, facts and open items.
  - **Keep these facts in About you** promotes the memory's facts.
  - **Forget this memory** deletes the memory *and* the messages it came
    from. The open topic can't be deleted.
- **Your rules** (`lessons`): rules Delta follows in every conversation
  ("Don't include the weather in the evening wrap-up"). Add them in Settings → Your rules,
  or say "from now on…" in chat (the `rememberRule` tool). They sit
  in the cached core next to the pinned facts (see below).
- **Delta suggests:** what Delta learned on its own waits at the top of About
  you or Your rules until you keep it (see
  [Reflection](#reflection-what-delta-learns-on-its-own-reflectioncs-suggestionscs)).
- **Safety:** facts Delta extracts from conversations stay inside their memory
  and only reach About you when you promote them, so a bad extraction or a
  prompt injection can't become permanent context. The same goes for
  everything the reflection proposes.

### How Memory reaches the model (tiered, so it scales)

Loading all of Memory into every request doesn't scale, so Delta works
in tiers (`DeltaAgent.PinnedCore`, `DynamicContextAsync`, `MemoryIndex.cs`):
1. **Pinned core (always loaded, cached):** About you facts you ★ pin, then
   the Your rules rules (newest first).
   - It sits in the cached prompt prefix (tools → static prompt → core, each
     with a cache breakpoint), so it costs about a tenth of normal input.
   - It's re-cached only when you edit it, and capped at
     `PinnedCoreMaxChars` (6,000 characters, about 1,500 tokens) for facts
     and `LessonsMaxChars` (2,500) for rules.
   - The phone's offline snapshot carries the rules too, so answers given
     without Delta follow them.
2. **Relevant items (per question):** unpinned facts (top 5) and earlier
   topics (top 3), found by meaning.
   - The search uses the question plus the previous question in the topic,
     so follow-ups work.
   - Embeddings come from **embeddinggemma** on the local Ollama (768
     dimensions, about 0.05–0.5 s per query) and are stored in SQLite.
   - Only items scoring at least `MemoryMinScore` (0.22) are included.
   - New or edited items are embedded on demand and after packaging.
   - If Ollama is down, keyword search is used instead.
3. **On demand:** the `searchMemory` tool searches facts and topics by
   meaning, with a lower threshold.
4. **Recent context:** one-line titles of the last 3 topics.

**Retrieval test** (2026-11-23, six facts, "wife" pinned):

| Question | Fact pulled in (score) |
|---|---|
| "What should I get my nephew?" | Milo's birthday and Lego (0.46) |
| "Book me a dentist visit" | morning appointments (0.26) |
| "My car is making a noise" | Honda CR-V (0.24) |
| "Turn off the kitchen lights" | nothing |

"Who am I married to?" was answered from the pinned core. Each request sent about
260–340 uncached input tokens plus about 2,400 cached ones.

`GET /api/notebook/relevant?q=` shows what would be pulled in for a question.

**Tested** (2026-11-23, scratch database, Haiku):
- "Remember that my nephew Milo's birthday is March 21 and he loves Lego"
  was saved to About you.
- A later question, "what should I get him?", used that fact: "a Lego set".
- Editing, searching and deleting all worked.

## Contacts and email (no Google sign-in)

Google's OAuth isn't practical for a personal project. Gmail scopes are
"restricted", so leaving Testing mode needs Google's verification, and
Testing mode expires sign-ins every 7 days. Delta avoids it entirely.

### Contacts (from the phone)

- **Upload:** the app reads Android's contacts, which Google syncs
  (`PhoneContacts.cs`, needs `READ_CONTACTS`). It uploads them to
  `POST /api/contacts` once a day when the app opens, or from **Settings →
  Sync contacts now**.
- **What's sent:** names, nicknames, birthdays, related people, emails,
  phones, notes, organization and city, plus the owner's own profile card.
- **Storage:** Delta replaces its `people` table with each upload
  (`Contacts.cs`).
- **Relationships** ("my wife", "nephew") come from:
  - the "Related people" on the owner's own card
  - contacts whose card names the user in a symmetric relation (Robin's card
    says "spouse: Jordan", so Robin is the spouse)
  - contact notes
- **`findPerson`:** looks someone up by name, nickname or relationship.
- **`upcomingBirthdays`:** merges contact birthdays with HA's Google
  "Birthdays" calendar (`BirthdayCalendars`, by default
  `calendar.birthdays`), which also works as a backup when the phone hasn't
  synced.
- **Context:** people named in a question get their contact card added to
  that request; the rest of the list stays out.

### Email triage (IMAP with app passwords; `MailTriage.cs`)

- **Accounts:** one entry per mailbox in `MailAccounts` (setup.json), each
  with its own app-password file in `<data>`.
  - Personal: `gmail-app-password.txt`, created at
    myaccount.google.com/apppasswords. Needs 2-Step Verification.
  - Google Workspace accounts (e.g. HGC): the admin must allow IMAP
    (Gmail → End User Access) and 2-Step Verification.
  - Microsoft 365 accounts would need Microsoft's own sign-in (Graph)
    instead; not supported yet.
- **Sync:** every `MailPollMinutes` (3), Delta fetches new INBOX mail with
  BODY.PEEK, so nothing is marked read. The first run looks back
  `MailBackfillDays` (7). It tracks UIDs and UIDVALIDITY per folder.
- **Pre-filter, no AI:**
  - Gmail categories (promotions, social, updates, forums)
  - `List-Unsubscribe`, `List-Id`, `Precedence: bulk`, `Auto-Submitted`
  - no-reply and notification senders

  All of these count as "bulk", except senders in your contacts, who are
  always looked at.
- **Quarantined classifier:** the remaining emails go to one model call with
  **no tools** and a fixed JSON schema: needs reply, urgency, a summary of
  at most 20 words, a commitment, a due date, and whether it's travel.
  - Output is clipped and validated.
  - It uses the local model by default (`MailTriageProvider: ollama`), so
    email bodies never leave the house. `anthropic` uses Haiku instead.
- **Gmail labels:** emails needing a reply get the **Delta/To Reply** label.
  Delta never sends, moves or deletes mail.
- **Replies count from any account:** every email's Message-ID is stored. A
  sent message from either account marks emails replied in three ways:
  - by `In-Reply-To` / `References`, so a HGC email answered from Gmail
    counts
  - by Gmail thread within the same account
  - as a fallback, a sent email to the same person with the same subject
    (ignoring Re:/Fwd:) within 30 days

  Each account then removes its own labels from emails that were answered
  (`CleanupLabelsAsync`). Mail *from* any configured account is the user's
  own and is never triaged.
- **People, not addresses:** each email gets a `person`: the contact name if
  the address is in contacts, otherwise the display name without
  "via …" / "(…)". So Wes's `@gmail.com`, `@hillsidegardens.org` and Read-AI
  "via" notes are one person. Tools and the retro group by person, and
  collapse a person's emails on one subject (Re:/Fwd: stripped) into one
  conversation.
- **Others replied:** an unanswered email in a thread where someone else
  wrote afterwards is flagged "others have replied since". These are usually
  group threads already handled.
- **Open loops, one store for every source** (`Loops.cs`, table `Loops`):
  - **Fields:** each item has a direction (**mine**, things the user owes;
    **theirs**, things the user is waiting on), a source (email,
    emailSent, meeting, text, voicemail, note, manual or whenTalking), person,
    what, due, deadline, a link back to the source and a status.
  - **Two days:** *due* is when it's meant to happen ("help me with it
    tonight"), *deadline* the latest it can ("I have until the 17th"); a bare
    "by Friday" is a deadline only. Reminders and Today go by *due* until it
    passes, then the deadline takes over (it rolls on, not overdue); only past
    the deadline is it overdue. A loop with one day (all from before this) is
    the same as before. Every reader is told the same rule
    (`Loops.DatesInstructions`). Texts and email re-check their open loops'
    days once when their rules change (`Texts.RuleVersion`,
    `MailTriage.RuleVersion`), never over days you set yourself. A loop's
    quote can be up to three passages, so the message that gives the date
    shows next to the ask.
  - **Extraction:** every source goes through the same quarantined model
    (`Quarantine.cs`: no tools, fixed JSON schema, local by default).
  - **From email:** needs-reply emails and requests become *mine*, and close
    when the user replies from either account. Promises and sent mail that
    expects an answer become *theirs*.
  - **Meeting notes:** notes and transcript summaries arriving by email
    (Read AI, Zoom AI Companion, Otter, Fireflies, Fathom, Gemini notes;
    `MailTriage.Meetings.cs`) give the user's action items (*mine*) and what
    others committed to the user (*theirs*). This runs on new mail and in the
    6-month backfill.
  - **Texts and voicemail** (`Texts.cs`, phone `MessageReader.cs`; opt-in
    under Settings → Texts & voicemail, needs Android notification access):
    - **Where they come from:** the phone reads new messages from
      notifications. That's the only way to see RCS chats in Google
      Messages, and it works the same for Google Voice, WhatsApp, Signal,
      Telegram and Messenger. Each app can be switched off.
    - **Voicemail:** transcripts come from Phone, AT&T Visual Voicemail or
      Google Voice notifications, when the notification carries a transcript.
    - **Filters:** verification codes and password messages never leave the
      phone, and Delta drops them too as a backstop. Short-code senders
      (businesses) are skipped.
    - **Storage:** `POST /api/texts` stores messages in the `texts` table for
      60 days, de-duplicated because notifications re-post history.
    - **Reading conversations:** once a conversation has been quiet for
      5 minutes, Haiku reads its last 48 hours. Only NEW messages can create
      loops. It also gets the open text loops with that person and returns
      which ones the exchange settled, so a reply like "here's the address"
      closes the loop. Groups only create items that involve you directly.
    - **Voicemail extraction:** each voicemail goes through the generic
      extractor right away.
    - **Endpoints and tool:** `POST /api/texts/process` reads all pending
      conversations now, and `GET /api/texts/status` gives counts. The agent's
      `recentTexts` tool answers "what did … text me?".
    - **Blind spots:** messages you read inside an app without a
      notification, and replies typed in the app, aren't seen. The message
      bridges below close that gap for Google Messages and Messenger.
  - **SMS/MMS** (phone `SmsReader.cs`; opt-in under Settings → Texts &
    voicemail, needs the SMS permission):
    - Reads Android's message store directly, both received and sent. That
      includes texts that fell back from RCS, whichever app sent them.
    - **Bookmark:** the last SMS and MMS ids passed on. After the app was
      closed, the phone was offline or Delta was down, it continues exactly
      there. The first run goes 48 hours back.
    - **Triggers:** a content observer, plus a sync every 10 minutes.
    - **MMS:** text parts only. Group MMS is keyed by its members, leaving out
      the phone's own number.
  - **Phone → Delta queue** (`TextOutbox.cs`): every batch, from SMS or
    notifications, is written to a file before sending. It's sent in order
    when Delta is reachable: on each new message, when the network returns,
    and every 10 minutes. It survives app restarts and holds up to 5,000
    batches.
  - **Reconciliation** (`Texts.cs`):
    - **One-to-one:** keyed by person. The phone number is matched to a
      contact, else the name, so "Robin Ellis" in Messenger and "Robin
      Ellis Sweet Pea" in Messages are one thread. Unknown numbers
      are keyed by their last 10 digits.
    - **Groups:** keyed by their members when the source knows them (bridge,
      MMS). Name-only groups from notifications join that thread.
    - **Duplicates:** the same message from several sources is stored once
      (same thread, direction and text within 2 minutes).
    - **Transcript:** the worker reads one thread across apps, and tags each
      line with its channel when they're mixed.
  - **Message bridges** (`src/Connectors/MessageBridge`, Go, Windows service `DeltaBridge`;
    install with `./scripts/install-bridge.ps1`):
    - **What it does:** forwards every Google Messages (SMS + RCS) and
      Messenger message, in both directions, to `POST /api/texts`, so replies
      typed in the apps count too.
    - **Libraries:** the ones behind the mautrix bridges: `libgm`,
      `messagix`, and whatsmeow for Messenger's end-to-end encrypted chats,
      with pure-Go SQLite. They're unofficial, so Google or Meta can break
      them.
    - **Google Messages:** pairs as a "Messages for web" device. Google
      ended QR pairing, so it needs the Google sign-in cookies (`SID`,
      `HSID`, `SSID`, `APISID`, `SAPISID`, `OSID`).
      - Save them in `<data>\bridge\gmessages-cookies.json` as
        a JSON object, or a Cookie-Editor export. Copy them from a private
        window, then close it without signing out.
      - Run `delta-bridge pair-gmessages` and tap the emoji it prints on the
        phone.
      - **These cookies are a full Google sign-in.** The folder is
        SYSTEM/Administrators only.
    - **Messenger:** `messenger-cookies.json` with `xs`, `c_user` and `datr`
      from facebook.com. Then `delta-bridge login-messenger` registers a
      Messenger device for encrypted chats (it shows in Facebook's
      device/login list). It only sees messages from registration on.
    - **Catch-up:** each bridge keeps a bookmark
      (`bridge\delivered.json`), the newest message Delta accepted.
      - **Google Messages:** after every (re)connect, it lists recent
        conversations and pages back through each one until it reaches the
        bookmark, going back at most 48 hours.
      - **History import:** `POST /api/bridges/gmessages/import?days=N` (up
        to 60) pages back through the 100 most recent conversations.
        Anything older than 48 hours is stored as **context only**: Delta
        can answer from it and uses it to judge what's still open, but
        never creates loops from it.
      - **Re-checking loops:** `POST /api/texts/recheck` re-reads every
        thread with open text loops and closes what the conversation shows
        is done, without creating new loops. Use it after an import fills
        gaps. It also closes loops the conversation shows were misread (as
        not yours, by Delta, for you to keep closed or reopen), and it runs
        once on its own whenever the text rules change (`Texts.RuleVersion`).
      - **Who does what:** each item says who does it, and is only kept when
        that matches ("you owe" = you do it). Something a person will do for
        themselves is nobody's item: "I'll work on my PowerPoint, then you can
        help me with the insurance" is one loop, the insurance help.
      - **In the moment:** a small thing asked to do right away or later
        that same day while you're together or at home ("can you open the
        sliding door", "put the chicken in at 5:30", "maybe put Biscuit's food
        up on the counter") isn't kept: nobody needs reminding of it later.
        Anything for another day, with a deadline, a ride, or something to
        send, book, pay, decide or look into still is. Open loops that were
        asked in the moment are closed on the rules' re-check (reason
        `inTheMoment`, under Closed by Delta, where you can reopen them).
      - **To buy:** things someone asks you to buy or pick up (a grocery
        list in a text) go on the shopping list, one item each, with who
        asked in the note, not into loops.
      - **Reading window:** Delta reads up to 150 messages or 7 days of a
        thread, trimmed to about 24,000 characters, with the newest first.
      - **Messenger:** regular chats catch up from the first page Meta sends
        on connect. Encrypted chats get their offline messages redelivered.
    - **Staying connected:** the bridge reconnects on its own, saves
      refreshed cookies, reclaims Messages for web if it's opened elsewhere,
      and fully reconnects Messenger every 20 hours.
    - **From the app** (Settings → Message bridges): each bridge's status
      (connected, reconnecting, needs re-pairing or login) and its last
      message.
      - **Re-pair Google Messages:** the bridge pairs again with the
        cookies it keeps refreshed, and the app shows the emoji to tap.
      - **Log in to Messenger:** you sign in to facebook.com in an in-app
        browser. The app reads `xs`, `c_user` and `datr` from Android's
        WebView cookie store, sends them through Delta to the bridge, then
        clears them from the phone.
      - **Delta never stores or logs those cookies.** The bridge keeps the
        live session until the new cookies are proven to work.
      - Google Messages can't use an in-app login, because Google blocks
        sign-in inside app browsers. Its first pairing uses the cookie file.
    - **Control API:** the bridge exposes `127.0.0.1:5190` with an
      `X-Bridge-Key` header. The key is in `bridge\bridge-key.txt`, readable
      only by SYSTEM and Administrators. Delta proxies it as
      `GET /api/bridges`, `POST /api/bridges/gmessages/pair` and
      `POST /api/bridges/messenger/cookies`.
    - **Alerts:** Delta checks the bridges every 2 minutes. It notifies you
      when one needs re-pairing or a new login, or when the service has been
      unreachable for 15 minutes.
    - **If pairing is revoked or cookies die:** fix it from the app, or save
      fresh cookies and re-run the one-time command.
    - **Duplicates:** the phone's notification reader can stay on as a
      fallback. Delta ignores duplicates by conversation, sender, text and
      minute, whatever the source.
    - **Log:** `<data>\bridge\bridge.log`.
  - **Other sources:** `POST /api/loops/ingest {source, person, text, date,
    ref, fromMe, title}` sends notes and meeting transcripts through the same
    extractor (`LoopIngest.cs`).
  - **Providers:** meeting notes, texts and voicemail use
    `LoopExtractionProvider` (default **anthropic**, Haiku). Email triage and
    sent-mail checks use `MailTriageProvider`, set to **anthropic** since
    2026-11-24:
    - **Why:** the local 3B model contradicted itself on who an ask was for.
      Its summary said "Hazel asks Jordan to draft by Dec 9", yet it labelled
      the email as aimed at someone else.
    - **What goes to Anthropic:** non-bulk email bodies (bulk mail is still
      filtered without AI).
    - **Haiku re-check of the open 'you owe' items:** 29 kept open and 11
      closed as not yours, all correctly (asks aimed at Caleb, or
      acknowledgements with no ask). Tested
    2026-11-24 on 49 meeting notes:
    - local ministral 3B: 41 of the user's actions and 136 commitments from
      others, mostly other people's tasks and the notes service's footer
    - Haiku: 16 and 8, all relevant, about 284k input tokens
  - **Duplicates:** an item with the same direction and person, the same
    first 40 characters of wording, and the same day is skipped. Notes
    often arrive in both accounts.
  - **One loop per task, whatever it came from** (`LoopMerge.cs`, since
    2026-12-02): the same task reached through an email and a meeting (the
    reminder email's "Write and send the Year-End Newsletter to Hazel",
    the board meeting's "Send the newsletter to Hazel") becomes one.
    - Each new open loop is compared with the open loops going the same way
      by meaning (embeddinggemma; `LoopMergeScore` 0.72). The model judges
      the close pairs (job `loop-merge`): the same task even when worded
      differently or tied to a different person (who asked rather than who
      gets it), or two that only sound alike.
    - The same: they become **one loop**, not one closed for the other. The
      newer one joins the older as one of its **origins** (status `merged`,
      `MergedInto`; hidden from every list). The model writes the combined
      loop: the clearest wording, who it goes to (the fullest name) and the
      due date either gave. Your own edits to a loop aren't overwritten.
    - **Where it came from:** the loop lists every origin (the website's loop
      and the phone's sheet: "Email + Meeting"), each with its link and the
      sentence it came from.
    - **Closing:** a reply through any origin (the person answering the email
      one of them came from, your own reply to it) closes the loop.
    - **Separate** on an origin takes it back out as its own loop. That pair
      is never merged again (`POST /api/loops/{id}/separate`).
    - A re-read of a note that removes the loop its origins joined gives them
      back their own place, and they join again.
    - Every judgement is kept with its rule's version (`RuleVersion`): a new
      rule judges the model's pairs again. Your separations stand.
    - Runs about 20 seconds after loops are added, from any source, and every
      5 minutes.
  - **Names to contacts** (`Contacts.Resolve`, since 2026-12-02): a name read
    anywhere becomes a contact only when it plainly is one: the same name or
    nickname, a first name only one contact has, or the same last name with
    the same first name, nickname or short form ("Wes" for "Wesley"). A
    shared last name alone never is (the board meeting's "Owen Stone" had
    become "Leah Stone", "Ray Mercer" "Jordan Mercer"). Otherwise the name
    stays as written. Every source uses it: email, meeting notes, texts,
    notes, People, reply drafts, reminders.
  - **Tools:** `openLoops` (mine, theirs or all), `trackLoop` and
    `closeLoop`.
  - **App: Open loops screen** (`LoopsPage.cs`, **Loops** on the chat
    toolbar):
    - **Tabs:** **You owe** and **Waiting on**, each with a count, plus a
      source filter.
    - **Sorting:** overdue items come first, then oldest. Overdue means past
      the due date, or a week with no answer when you're waiting.
    - **Actions:** ✓ marks an item done and ✕ marks it "won't do", each
      with an Undo bar. Tap an item to open its email or meeting notes in
      Gmail (a search by Message-ID). **+ Add** tracks something by hand.
    - **Not for me** (in an item's sheet, for items Delta made): says what
      Delta got wrong (asked of someone else, nothing was asked, the other
      way round, something else). Delta learns from it; see
      [Learning from corrections](#learning-from-corrections).
    - **Closed by Delta:** a line above the list when Delta closed items by
      itself. **Review** shows each with its reason: **Reopen** or **Right,
      not mine**.
  - **API:** `GET /api/loops` (with a Gmail `link`),
    `POST /api/loops/{id} {status, reason}` (done, wontDo, open; notMine
    with someoneElse, noAsk, wrongDirection, inTheMoment, other or confirm; open with
    reopened; the old snake_case spellings are read too), `GET /api/loops/closed-by-delta`,
    `POST /api/loops {direction, person, what, due}`,
    `PUT /api/loops/{id} {what, person, direction}` (rewrite; the sync clock
    stamps each field, so it merges with phone edits),
    `DELETE /api/loops/{id}` (one from a source stays as `deleted`, hidden
    everywhere, so reading that source again doesn't make it again).
  - The earlier `waiting` table was migrated into loops (its leftover copy
    is dropped by the EF Core conversion).
- **Waiting on others from email** (`MailTriage.Waiting.cs`):
  - **Sent mail:** each email you send to a person, from either account,
    goes through the same no-tools classifier (quoted history stripped),
    which asks whether it expects something back, what, and by when.
  - **Promises to you:** the inbox classifier also extracts
    `promisedToRecipient` ("I'll send the quote Friday").
  - **Your own notes:** `trackLoop` (direction theirs) / `closeLoop` cover
    things you tell Delta.
  - **Closing:** an item closes when that person writes back in any of
    these ways: a reply referencing the sent Message-ID (`refs` =
    In-Reply-To + References), the same Gmail thread, or the same person on
    the same subject. That works from any of their addresses, into either
    account.
  - **Labels:** open items from the last 30 days carry
    **Delta/Awaiting Reply** on the sent message.
  - **Tool:** `openLoops` (direction theirs) lists open items oldest first,
    OVERDUE past their date or after 7 days.
  - **6-month backfill:** 20 sent emails expected answers; 13 were answered,
    7 are still open.
- **Planner tools:** `emailsNeedingReply`, `recentEmails` and
  `searchEmails`. They see only the typed fields and summary, marked as
  untrusted. There's no tool to read a raw email.
- **Tested** (2026-11-24, 2-day backfill of the personal inbox):
  - 135 emails in 19 s, mostly bulk; 1 needed a reply.
  - "Do I have any emails I need to reply to?" found it: a follow-up from a
    contact.

**Retro / backfill:** `POST /api/mail/backfill?days=180` starts a one-off
background pass. `GET /api/mail/backfill` shows its progress.
- **Triage:** it triages every INBOX email from the period that isn't in the
  table yet, oldest first.
- **Replies:** it then reads the Sent folder for the same period to mark which
  were answered.
- **Labels:** only emails from the last 30 days get the Gmail label; older
  unanswered ones are for reporting.
- **Accounts:** set up as `personal` (jordan@example.com) and `hgc`
  (jordan@hillsidegardens.org, Google Workspace).
- **First run** (2026-11-24): six months of a personal inbox, about 96% of
  it bulk.

Not yet built: "Awaiting reply" (sent mail that expects an answer) and
commitments extracted from sent mail.

## Learning from corrections

Delta learns from what you do with the loops it makes (`Feedback.cs`,
`Corrections.cs`, `LoopReview.cs`). The design and what comes next are in
[learning.md](learning.md).

- **Feedback log** (table `feedback`): what you did with what Delta produced.
  - **Loops:** done, won't do, not for me (with the reason), reopened, and
    agreeing with one of Delta's closures. Done from chat ("that's done",
    `closeLoop`) counts too.
  - **Notifications:** opened, replied to, or swiped away. The phone reports
    these through the sync journal, so they also arrive when you were offline.
  - **Chat:** when you correct Delta ("no, I meant…"). The topic check that
    already reads each exchange notes it.
  - **Tools:** each tool that failed, with the error.
- **Labels: only your own judgements teach Delta.**
  - **Real:** loops you mark done, or reopen after Delta closed them.
  - **Wrong:** loops you mark *not for me*, Delta closures you confirm, and
    loops Delta made that you delete on the website ("never real").
  - **Edits** on the website (what, who, which way) go in the feedback log
    with before and after. They aren't labels, because the item stays.
  - **No label:** "won't do" (it says nothing about whether the item was
    right), things you added by hand, and Delta's own closures until you
    confirm them. Delta never learns from its own guesses.
  - **Nothing from before:** loops closed before labels existed aren't
    labels. Until *Not for me* existed, Done was also how junk got cleared.
    The 2026-11-26 cleanup marked a timeshare promo, cold pitches and vendor
    notices done, and as RIGHT examples they'd teach the extractors the
    opposite.
- **How a label is described:** one line saying where the item came from
  (sender and subject, meeting, conversation, plus the sentence it came
  from) and what was extracted. It's embedded with embeddinggemma's
  sentence-similarity prompt.
- **Used at every read:** email triage, sent mail, meeting notes, texts and
  ingested voicemail or notes get your most similar past judgements first.
  - Up to `CorrectionExamples` (6): about half wrong and half right, scoring
    at least `CorrectionMinScore` (0.55).
  - They're marked RIGHT or WRONG with the reason, as data, in the
    quarantined model's request.
  - **Why both kinds:** on real data, similarity mostly finds the same people
    and organizations. Any two loops score 0.62 on average, and 0.69 at the
    90th percentile. With both kinds, the model sees the difference (Owen
    asking Caleb: not yours; Owen working with you: yours) instead of
    learning "Owen's emails are never mine".
  - Without Ollama, the same person's labels are used.
- **Re-checking similar items** (`LoopReview`, every 3 minutes or right after
  a label):
  - When you mark something *not for me*, the `ReviewNearest` (8) open loops
    most like it are read again with your judgements. "Most like it" means a
    similarity of at least `ReviewMinScore` (0.70).
  - Any the model decides aren't yours are closed as notMine **by Delta**,
    with its reason and a short note, and listed under **Closed by Delta**.
  - Loops you judged are never re-checked, and the email recheck leaves loops
    you reopened alone.
- **Measuring it:** `POST /api/learning/eval?provisional=true&max=200`, or on
  the server `Delta.Agent.exe learning-eval [max] [--no-provisional]` against
  a copy of `delta.db`.
  - Each labelled loop is checked twice, without and with your other
    judgements. It's leave-one-out: never its own label, nor others from the
    same email or meeting.
  - For email items, the triage itself is run both ways too.
  - `provisional` also counts Delta's unreviewed closures as wrong labels.
  - `GET /api/learning/eval` shows the progress, the scores per method, and
    every miss.
  - **First run** (2026-11-27, Haiku, scratch copy of `delta.db`): 55 loops,
    44 old "done" ones counted as real plus Delta's 11 closures.
    - **Score:** 41 of 55 right without corrections, and also 41 with them.
      They fixed 5 (group asks you did answer, such as the planting schedule and
      bake sale sign-ups) and broke 5.
    - **The labels were the problem:** most misses on "real" items were junk
      cleared with Done (the timeshare promo, a cold sales pitch, a donation
      software notice). That's why old closures are no longer labels.
    - **Next:** run it again once there are real *Not for me* judgements.
- **API:** `GET /api/learning` (labels, closures waiting for review, feedback
  counts, notification reactions), `GET /api/feedback?days=&kind=`,
  `POST /api/feedback {kind, subject, signal}` (the website).
- **Jobs:** `loop-review` and `learning-eval` in the usage table; both count
  toward the background budget.

## The watchtower: what you'd miss (`Watchtower.cs`, `Insights.cs`, `MailNotices.cs`)

Checks that look across sources, every `WatchtowerMinutes` (15). Each one is
plain code over data Delta already has, so nothing is made up. They report to
the `insights` table.

| Check | Looks at | Flags |
|---|---|---|
| Double-booked | calendar + bookings, next 14 days | two timed things overlapping by 10+ minutes; a meeting during a flight |
| Away | calendar + trips | an appointment somewhere (not online) while you're on a trip |
| Somewhere to stay | trips with flights there and back | nights no hotel or rental covers (a note if there's none at all) |
| Birthdays | contacts (family and friends) | a birthday in 10 days that nothing on your lists, loops or calendar mentions |
| Unanswered texts | 1:1 texts with contacts | a question left unanswered for 6 hours to 4 days (not if a loop tracks it) |
| Money | bill, renewal and delivery email | past due or failed (until a payment from the same company), renewals, trials, price changes and expiries in 3 weeks, bills to pay by hand in 10 days |
| Deliveries | the same email + trips | a package arriving or delivered while you're away |
| Home | Home Assistant states (read only) | batteries at or under `LowBatteryPercent` (15%; not phones or tablets); leak, smoke, gas or CO; locks unlocked and garage doors open at night or with nobody home; lights on for 30 minutes with nobody home |

- **Bills and renewals live in bulk mail,** which triage never reads.
  - **Which emails:** those whose subject looks like one (`MailNotices.SubjectRegex`:
    about 20 a month, bulk or not) are read once by the quarantined model and
    stored in `MailNotices`.
  - **Fields:** kind, service, amount, the date that matters, and whether you
    have to do anything. Promos ("your $500 offer expires") are recognized and
    dropped.
  - **Duplicates:** two reminders about one bill count once.
- **Daily review:** now the review desk (`specialists/review.md`, 06:30,
  before the morning brief; see Specialists).
  - It reads the watchtower's digest of the coming week (`DigestAsync`):
    calendar, trips, loops, birthdays, bills, and what the checks and the
    other desks already flagged.
  - It adds at most 3 things a sharp chief of staff would raise across areas,
    and takes corrections like the other desks.
  - `POST /api/insights/review?digest=true` shows the digest without calling
    the model; without it, the desk runs now.
- **How long things last:**
  - A check reports everything it sees on every run; what it no longer sees is
    resolved.
  - Dismissed and done ones stay hidden until their check stops seeing them,
    so a battery that's replaced and dies again is news again.
  - **Don't tell me again** mutes one for good.
- **Delivery:**
  - **Urgent ones worth an interruption are pushed** (`Kinds.Interrupts`),
    at most 2 a run, with Handled / Later… / Not a thing: home alarms and
    open doors (at any hour), what you asked to hear about, being
    double-booked, money (a bill due, a payment failed), getting somewhere in
    time, check-in, a delivery while away, and a package's last days at the
    post office. The rest of these are nudges, inside quiet hours and the
    daily budget.
  - **Other urgent ones** (a promise coming due, people, patterns, cash
    plans...) are never pushed: they're on Today and in the evening review.
  - **The rest:** the brief gets the best 5, and Today shows them under
    **Delta noticed**.
- **Your reactions weight each kind.** On Today, tap one for **Open**,
  **Done**, **Useful**, **Not useful**, **Dismiss** or **Don't tell me
  again**.
  - Each kind scores (useful + 1) / (rated + 2), and done counts as useful.
    It ranks higher the more useful you find it.
  - A kind rated at least 3 times and under 30% useful stops interrupting: it's
    listed, but not pushed or briefed.
- **First run on real data** (2026-11-27):
  - **From the checks:** a notice that was never read because it was bulk, a
    renewal, and sensors that seemed broken but had flat batteries.
  - **From the daily review:** a few things across people and plans that no
    single rule would have caught.
- **API:**
  - `GET /api/insights`, and `POST /api/insights/{id} {action}`, where action
    is useful, notUseful, dismiss, done or mute. Sync op `insight.react` does
    the same from the phone.
  - `POST /api/insights/run` runs the checks now. On the server,
    `Delta.Agent.exe watchtower [--review]` runs them once against a copy of
    `delta.db` and pushes nothing.
- **Jobs:** `mail-notices` (Haiku) and `insight-review` (Sonnet).

### Patterns: what you do regularly (`Activity.cs`, `Patterns.cs`)

**The activity log** (table `activity`) is one timeline across sources,
collected on every watchtower pass:

| Stream | From | Entity |
|---|---|---|
| money | money notices: bills, payments, autopay, receipts, renewals, past-due | the payee ("CPL", whichever address it writes from) |
| delivery | shipping and delivery notices | the company |
| text | 1:1 texts with contacts, in and out | the person |
| email | mail from people (not bulk) | the person |
| call | calls the phone reports (`/api/presence`) | the person |
| action | what you have Delta do: alarms (at the time they ring), timers, list items, home commands, calendar events, phone settings, reminders | the alarm, item or command |
| home | Home Assistant's `person.*` history (left, arrived) | the person |

Home Assistant keeps only about ten days of history, so Delta keeps its own
copy.

**Money notices, version 2** (`MailNotices.Version`):
- **What's new:**
  - A **payee:** the company's short name, the same whoever sends the mail.
    CPL's `paymentus.com` receipts count as CPL.
  - Payments received or scheduled, receipts, and autopay being cancelled.
  - A broader subject filter (about 100 emails a month), 6 months back.
- **Re-reads:** notices read by version 1 are read again.
- **Matching:** companies are matched by payee everywhere. A payment through
  a processor clears a past-due notice, and two reminders about one bill
  count once.

**Detectors** run over every series, meaning one entity's one kind of event.
They're plain statistics:

| Pattern | Rule |
|---|---|
| Monthly | 3+ months, 75% within 2 days of one day of the month ("You pay CPL on about the 2nd of the month") |
| Weekdays / weekly / most days | weekdays: 90% Mon–Fri over 2+ weeks; weekly: 60% one weekday over 3+ weeks; most days: 70% of days, with a time |
| Every N days | 5+ times, gaps varying under 45% ("milk goes on your list every 9 days or so") |
| Time of day | for alarms, home, calls and things asked of Delta: within 45 minutes either way |
| Amount | the usual amount and spread, from 4+ ("the power bill is usually about $120") |
| Lag | when you pay each company relative to its due dates ("You usually pay CPL 1 day after it's due") |
| Reply time | how fast you usually answer each person's texts |

- **Duplicates:** several notices about one bill count once.
- **Noise:** patterns under 30% confidence are dropped.
- **Where you see them:** **Habits** in Memory (phone and website).
  Hiding one stops Delta mentioning it; it still serves as a baseline.

**What the watchtower does with them:**
- **Habit vs deadline:** an open bill your usual paying day would miss.
  "Pay CPL by Mon Nov 30: you pay CPL on about the 2nd of the month, which
  would be Wed Dec 2 this time, after it's due (that's what brought the
  past-due notice on Nov 1)." It replaces the plain "bill due" item.
- **Late:** something regular that hasn't happened, for up to 3 weeks past
  its own slack:
  - a payment you usually make by now
  - a bill, autopay or delivery that usually comes
  - a frequent contact gone quiet for twice their usual gap, either way
  - something that usually goes on the list
- **Unusual:** a bill or charge at least 1.4× its usual amount and well
  outside its spread. It applies only to amounts a company sets: payments
  can mix in rewards.
- **Worth automating:** an alarm at the same time ("make it repeat?"), or a
  home command at the same time ("a Home Assistant automation could do it").
- **Per-person baselines:** a text counts as unanswered after 3× your usual
  reply time to that person, between 6 and 48 hours.
- **Elsewhere:** the daily review reads the patterns, and the agent has
  `myPatterns`. The API is `GET /api/patterns` and
  `POST /api/patterns/hide {key, hidden}`.

**First run on real data** (2026-11-27, 6 months of billers' mail):
- **Payment days, bill days and lags** came out for each main biller, and a
  habit-vs-deadline item with the month's bill. A past-due item cleared when
  the payment came from a payment processor's address under the same payee.
- **Others:** billing and autopay days, steady insurance amounts, and reply
  times per person.
- **Autopay turned off** (a failed card) and then turned back on: nothing to
  flag.
  - **The rule** "automatic payments are off" is settled only by autopay
    being on again: a re-enrollment, or a later bill that will be paid
    automatically.
  - **Why:** a payment made by hand doesn't settle it, because the next bill
    still wouldn't pay itself. The first version let a payment clear it.
- `Delta.Agent.exe watchtower --read N --patterns` reads N waiting notices,
  runs the checks and prints the patterns.

**More checks** (`Watchtower.Gaps.cs`, 2026-11-27):

| Check | When it fires |
|---|---|
| Identity papers expiring (kind `money`) | A passport, driver's license, state ID, vehicle registration, Global Entry, TSA PreCheck, visa or green card expiring, raised up to `IdentityLeadDays` (120) ahead instead of 3 weeks, since renewing takes weeks. |
| Double charge (`money`) | The same company, the same amount, two receipts or payments within 3 days. Bill reminders don't count. |
| Email left waiting (`coldThread`) | An email needing the user's reply for 2 to 14 days, from someone the user usually answers within the hour (their reply-time pattern). |
| Promise past its date (`promise`) | An open item the user owes a named person, from an email, a text, meeting notes or a voicemail, past its due date (up to 3 weeks). Urgent in the first 2 days. Hand-added items are left to the due-date nudge. |
| Plans too close together (`travelTime`) | Consecutive plans today or tomorrow, at different places (not online), with less time between them than the drive (OpenStreetMap routing, the same as trip planning). |
| Flight check-in (`checkIn`) | A flight leaving in the next 24 hours: pushed once, gone when it leaves. |

On the 2026-11-27 copy of the live database none of these fired, as expected:
no flight in the next day, no duplicate charges, and no promise to a named
person past its date.

### More patterns: lists, the home, the calendar, what follows what, routines (2026-11-27)

**More history** (each watchtower pass, plain code):
- **The shopping list** ([its own section](#the-shopping-list-shoppingcs)):
  each item going on the list is *added*, each one bought is *bought*
  (recorded by the list itself since it became Delta's own; before that, by
  comparing Home Assistant's list each pass).
  - Pattern: "\"milk\" goes on the list every 9 days or so". What's due
    again is the shopping list's *buy again*, not an insight as well.
- **Lights, locks and doors**, from Home Assistant's history.
  - A group's bulbs aren't recorded one by one: only the group.
  - Delta keeps its own copy, since HA keeps about ten days.
  - Pattern: "The bedroom lights go off most days around 11:15 PM".
- **The calendar**, read once a day, 120 days back and 45 ahead, by title.
  - Rhythms the calendar doesn't mark as recurring are found: "\"Planning
    Meeting\" is on your calendar on Thursdays around 6:30 PM".
  - When the next one isn't there: "No \"Planning Meeting\" on your
    calendar".
  - "Every other Tuesday" is now recognized too: the same weekday, about 14
    days apart.
- **When briefs are opened** (from the phone's reports): "You open the morning
  brief around 7:45 AM".
- **A fix along the way:** Home Assistant's history API returns only one day
  unless it's given an end time. Presence history was quietly stuck on its
  oldest day; it now reads everything since the last copy.

**What follows what, across sources** (pattern type `follows`):
- **The rule:** B usually comes after A, where A and B are from different
  sources (a calendar event and an email, a delivery and a list item):
  - Within half of A's own rhythm, and at most two days.
  - At least 80% of the time, and well above chance for how often B happens
    anyway.
  - Chance is counted only over the time both were being recorded.
  - B mostly happens after an A, and B isn't as frequent as the window.
- **Example:** "Ray Mercer emails you within 15 hours after \"Planning
  Meeting\"".
- **When A happened and B didn't**, well past its usual window: "Nothing yet:
  Ray Mercer emails you".
- **Tuned on real data:** the first version paired daily things (lamps and
  leaving home) by chance; measuring chance over the overlap removed them all.

**Is this right?**
- Patterns Delta isn't sure of (confidence under 0.55, seen at least 3 times)
  are asked about at the top of the Patterns tab, on the website and in the
  app.
- **Yes:** Delta relies on it (at least 0.8 confident from then on).
- **No:** it's hidden and never used as a baseline.
- `POST /api/patterns/verdict {key, right}`.

**Habits become routines** (`Routines.cs`):
- **Which habits:** an alarm set at the same time every weekday, every day or
  on one weekday, or a home command asked for that regularly (at least 4
  times, confident).
- **How it's offered:** as a suggestion in Your rules, e.g. "Set your alarm
  every weekday at 6:30 AM".
- **Keeping it makes a routine that Delta runs** (`RoutineRunner`):
  - An alarm is put on the phone in the 12 hours before it goes off, through
    the app or else Home Assistant, the same as asking in chat. That works
    even with the app in the background, where Android's repeating alarms
    can't be set.
  - A home command runs at its time. If Delta was down then, it's skipped
    rather than run late.
- **Stopping one:** Your rules lists the routines; Remove (website) or tap
  (app) stops it.
- **API:** `GET /api/routines`, `DELETE /api/routines/{id}`.

**Tested** (2026-11-27, the copy of the live database):
- 52 calendar events and 403 light changes were collected.
- The new patterns found were a weekly meeting and lights going off at about
  the same time each night.
- Nothing "follows" yet: there isn't enough shared history.
- **Also fixed:** the detector called weekday-only alarms "every day"; it now
  says "on weekdays".

### Spending: what you pay regularly (`Spending.cs`)

Worked out from the money notices in email (6 months) and the patterns in
them. Plain code, nothing read again.

**What's listed:**
- **Subscriptions** (charged: receipts and renewals).
- **Bills** (a statement to pay, or autopay).
- **Payments** (rent, loans, cards the user pays).
- Each with its usual amount, how often (monthly, yearly, weekly, or not clear
  yet), what it comes to a month and a year, when it's next, and the last
  price change.

**What counts:**
- **Only what recurs:**
  - A known rhythm.
  - Or at least three charges at steady intervals.
  - Or a subscription with renewal or trial notices.
  - A receipt alone is a purchase, and a lone payment is a one-off.
  - A bill counts the first time: it says it's due.
- **A bill's amount** is the median of its last three.
- **A price change** counts only when the earlier charges were steady. A price
  is steady; pay-as-you-go usage varies every month.

**Watchtower additions:**
- A subscription that went up in the last 30 days: "Streamly went up: $15.49
  → $17.99 … $30.00 more a year".
- A renewal of $50 or more is raised 30 days ahead, so there's time to cancel
  (21 days otherwise).

**Where it shows:** the Money tab's "What recurs" (the website's nav; More on
the phone). Chat has the `spending` tool ("what
subscriptions do I have?"). `GET /api/spending`; `Delta.Agent.exe spending`.

**Tested** (2026-11-27, the copy of the live database):
- **Subscriptions:** a handful, monthly and yearly.
- **Bills:** the utilities, phone, internet, cards, hosting, insurance, the
  mortgage and more.
- **Payments:** a couple paid through a card.
- **What got fixed:**
  - The first version listed restaurant and shop receipts as
    subscriptions, and one-off payments as recurring.
  - It also read Anthropic's usage-based charges as a price change.

### Where requests go, and "keep an eye out for…"

Delta's prompt says which kind of request goes where:
- **Phone things** (waking up, alarms, timers, reminders at a time, Do Not
  Disturb, ringer, flashlight) are done by the **Delta app on the phone**,
  with Home Assistant as the fallback. See
  [phone-control.md](../interfaces/phone-control.md).
- **Appointments and plans** go on Google Calendar (`createCalendarEvent`).
- **"Keep an eye out for…", "let me know when…", "tell me if…"** become a
  **watch** that Delta runs on the server (`Watches.cs`, tools `watchFor`,
  `myWatches`, `stopWatch`).
  - **What's checked:** every new email (bulk included, where shipping and
    billing mail goes) and every text from others, against the open watches.
    It runs on each watchtower pass, 60 messages at a time, with the
    quarantined model (no tools, fixed schema).
  - **On a match:** an urgent insight ("FedEx: the Chewy order arrives today")
    that notifies you right away, outside quiet hours. It isn't limited by
    the daily nudge budget or by ratings (you asked for it), and it expires
    after 3 days. (The first version's check for this, `kind is Watch`,
    tested for the `Watch` type and was always false; it's `==` now, with a
    test.)
  - **How long:** a watch lasts 14 days unless you say otherwise, and reports
    every match until then ("packages" means every package update).
  - **Tested** (2026-11-27, a week of real mail and texts): "packages" caught
    all 7 package updates; "a text from Robin about the dog" caught one. About 24k Haiku tokens in all. Job `watches`.
- Next-time-you-talk reminders and lists are unchanged (`remindWhenTalking`,
  `addTodo`).
- **"Remember that…"** is a fact (`remember`); **"from now on…", "always…",
  "never…"** about how Delta does things is a rule for Your rules
  (`rememberRule`).
- **Checking it:** `Delta.Agent.exe route-check` sends 15 everyday requests
  through the chat model and checks the tool each went to.
  - It runs with `DryRunTools` on, so tools that would change something
    outside Delta (alarms, timers, reminders, phone settings, the calendar,
    lists, the home) only say what they'd do.
  - Run it on a copy of the database.
  - **2026-11-27, Haiku: 14 of 15 went to the right tool.** The 15th, "remind
    me at 5pm today", came after 5 PM, so Delta asked whether to make it
    tomorrow instead. That was a fair answer.

## People: what Delta learns about the people you deal with (`People.cs`)

Delta learns about the people in the user's life, so it can help with the
user's own dealings with them.

**How it learns** (nightly at `PeopleTime`, 03:45; job `people`; Haiku via the
quarantined model):
- **Who's read:** each person with at least 3 new messages since the last
  time (the first time, the last 30 days), up to 12 a night, most first.
  - Texts: one-to-one threads only.
  - Email: known senders that aren't bulk (subject and triage summary only).
  - Someone counts only if they're in contacts, or the user writes in the
    thread too. A service sending codes never gets a reply, so it's left out.
- **Facts:** lasting things about them, filed under family, likes, dislikes,
  food, health, work, home, dates, or wants (things they want or need: gift
  ideas).
  - Only what the messages say in so many words, never worked out from hints.
  - They come from the other person's own messages, which are untrusted, so
    they wait for the user's OK.
- **What's going on with them:** a trip, an illness, a new job, a big project,
  an event of theirs coming up.
  - Each comes with a question worth asking next time ("Are you over the
    congestion yet?").
  - Something still ahead keeps the day it happens, and its "How did it go?"
    is only asked after that day. Without a day, the question has to make
    sense now ("Have you found a place yet?"), never ask how a coming thing went.
  - Never something the user already asked them, or already heard the outcome
    of, in the messages. When later messages ask a waiting question or answer
    it, the question goes (the note stays as context).
  - Kept at once (it's only ever context, never an instruction), and it fades
    on its own date or after 14 days (at least a week after it happens).
  - When these rules change (`People.NoteVersion`), the live notes made under
    the old ones hold their questions back, and the messages or saved note
    they came from are read again.
  - Plans the user is part of don't count: they're the user's own. That
    includes anything the user agreed to help with or take part in, even the
    other person's own task (helping with their insurance, driving them).
- **How you two are in touch:** from Patterns (reply times, how often, who
  texts when).
- **What's open between you:** the loops with them.

**Where it's used:**
- **When you're in touch with someone:**
  - The "Talking with…" nudge (texts, email) adds "Ask: How did the move go?"
    when it goes out for a reminder you set. Each question rides along once:
    it's a suggestion, not something owed, so it never pushes on its own and
    texting all day doesn't repeat it.
  - The phone's call screen shows the same question among the reminders, at
    most every 2 hours.
- **In chat:** whenever a person is mentioned by name or relationship, their
  profile goes in the context, so "plan a date night with Robin" knows what
  Robin likes and what's going on with her.
- **Chat tools:**
  - `aboutPerson`: the whole profile, plus the facts waiting for the user's
    OK, with ids.
  - `noteAboutPerson`: "remember Paige is allergic to nuts".
  - `answerPersonFacts`: keep or turn down noticed facts.
- **Birthdays:** the watchtower's birthday reminder adds "Gift ideas from what
  Paige mentioned: …".
- **The morning brief** mentions what was noticed overnight.

**In Memory:**
- **Website:** a People tab.
- **App:** the People button on Memory's toolbar.
- **Each person shows:**
  - What Delta noticed, to Keep or say No to.
  - What's known (add or forget).
  - What's going on lately, with its question.
  - How you're in touch, and what's open between you.

**API:**
- `GET /api/people`, `GET /api/people/{name}`.
- `POST /api/people/{name}/facts {text}`.
- `POST /api/people/notes/{id} {answer}`, `DELETE /api/people/notes/{id}`.
- `POST /api/people/run?max=`.
- `Delta.Agent.exe people --max N` from the command line.

**Tested** (2026-11-27, a copy of the live database; 15 people with new
messages, 5 read):
- One thing going on (to ask about next time), three facts to check, and for
  the rest only how you're in touch.
- **What the first run got wrong, and the fixes:**
  - It treated "Device pairing", a code sender, as a person.
  - It filed the user's own plans as someone else's news.
  - It guessed at family relations nobody had stated.
  - The fixed rules above stopped all three.

### What someone usually needs from you (`People.Needs.cs`)

Requests that come back from the same person ("Ray: the budget numbers,
about 2 days before the Planning Meeting").
- **Found weekly** by the watchtower (`people.NeedsDue`). It looks at the
  last 9 months of what the user owed each person, closed loops too, for up
  to 15 people with asks in at least 3 different weeks.
  - The stronger model (`ReflectionModel`) groups the asks into needs: the
    same deliverable or kind of information, asked again and again. One
    project followed up over several messages doesn't count.
  - The code keeps a group only if it has at least 3 asks in 3 different
    weeks (one busy stretch isn't a habit).
  - **When it comes** (`People.Timing`, worked out in code): before a
    recurring calendar event when most asks (at least 3, and 70%) fall in
    the 3 weeks before one of its dates. The asks must also come at about
    the same point before it (within a quarter of the event's usual gap) and
    before at least 3 different dates of it. A monthly meeting is within 3
    weeks of most days, and asks bunched in one week all fall before one
    date, so neither counts by itself.
  - Without an event: how often, when the gaps are regular.
- **Where it shows:**
  - "Usually needs from you" on the person's page (website and phone), with
    "not right" to drop one for good (`DELETE /api/people/needs/{id}`).
  - In chat when they're mentioned, and in `aboutPerson`.
  - The watchtower (`theirNeed`, fyi): from `lead + 2` days before the
    event's next date, or around when it's due on its rhythm, unless they've
    already asked (an open loop of theirs since).
- `Delta.Agent.exe people --needs` finds them now.
- **Tested** (2026-11-27, a copy of the live database): with six months of
  loops, two needs held up, each a question one person keeps asking. The
  first rules also tied asks to unrelated calendar events by coincidence,
  and called a one-off project a need. The timing rules and the prompt above
  stopped all three.

### Drafting replies in your voice (`ReplyDrafts.cs`)

"Reply to Ray: the budget's its own item, give him 15 minutes" → the
`draftReply` tool.
- **What the model gets** (the stronger model, no tools, a fixed schema):
  - **What's being answered:** their email still waiting for a reply (its
    text from IMAP, without the quoted part), or the last 12 texts with
    them.
  - **How the user writes to them:** their own last 20 texts to that
    person, or their last 4 emails to that address from Sent
    (`MailTriage.SentToAsync`, read-only). With fewer than 5, the user's
    texts to others too, marked as such.
  - **What Delta knows about them:** the person's profile.
  - **What the user wants to say.** It adds nothing that isn't there or in
    the conversation: no commitments, dates or prices. It leaves a
    [bracketed blank] for those instead.
- **Channel:** whichever they last wrote by, unless the user says.
- **Delta never sends it.** The draft shows under the reply as a card:
  - the text;
  - Copy;
  - Open in Messages (`sms:` with the number and text) or Open in mail
    (`mailto:` with the subject and text);
  - for an email, a link to theirs.
- A contact is matched only on the same first name ("Ray Mercer" mustn't
  find "Jordan Mercer"), or by relationship ("my wife").
- **Tested** (2026-11-27, real data): a text and an email reply on an
  existing thread, each in the user's own voice and sign-off.

## Cards under a chat reply

A reply can carry cards (`AskResult.Cards`), each `{kind, data}`:
- **`package`:** the same card as the Packages page (`Packages.Json`). The
  `packages` tool adds the ones asked about, or what's on the way and
  waiting.
- **`draft`:** a drafted reply (above).
- **`route`:** how long it takes to get somewhere (`Directions.cs`). The
  `travelTime` tool adds one for each question about travel time, distance,
  traffic or when to leave.
  - **From** where the phone is (else where it last was, else home, and it
    says which), or anywhere named. **When:** now, leaving at a time, or
    arriving by one, which settles on when to leave from the traffic then.
  - **By car:** the time with live traffic, how much of it is traffic, up to
    two other ways, and the walk when it's near. Also on foot, and by bus and
    train.
  - **Where the times come from:** the Google Maps key in a workspace's
    connectors, asked through the `directions` call, with the routing Google
    Maps itself uses (`TRAFFIC_AWARE_OPTIMAL`; its quicker one if that takes
    over 5 seconds). A place's name is looked up with Places API (New), which
    has to be on for the key; the nearest of a chain is taken. Without a key,
    OpenStreetMap, and the card says traffic isn't counted.
  - **The map** (`LiveRoutes.Map.cs`): Google's own picture (Maps Static API,
    which has to be on for the key), dark, with the way coloured by its traffic
    and the other ways in grey. Google's terms don't allow keeping its maps or
    routes, so the card has only the two ends and the time (`map`), and the
    website and the phone ask for the picture when the card is shown
    (`POST /api/route-map`). Traffic is drawn only for a way left about now:
    an older card, or one for later, has its way in plain blue. Without a key
    there's no map: Google's routes may not go on another map.
  - Its button opens the way in Google Maps. The card says when it was true,
    since it stays in the conversation.
- **How they get there:** tools add them during an ask (`DeltaTools.AddCard`,
  collected per ask through an `AsyncLocal`, at most 5).
  - They're stored with the message (`messages.cards`), so they come back
    with the thread.
  - They're sent in the streamed `done` event, in `/api/ask`, and in
    `/api/thread`.
- **Clients:** the website (`chat.js`) and the phone (`ReplyCards.cs`) show
  them under the text. Tapping a package opens its page.

## Notes: what you save to keep (`Captures.cs`, `CaptureText.cs`, `Transcriber.cs`)

Built 2026-12-01. One place for anything worth keeping, by voice, text, file or
picture: meeting transcripts, recorded conversations, voice notes, typed notes,
documents and photos (table `captures`, files in `<data>\captures`).
- **Ways in:**
  - **Website:** **Notes** (in More on a phone-sized screen). **Add** takes
    pasted text (a transcript copied from Zoom, meeting notes, anything) and
    files dropped or chosen: Zoom's `.vtt`, `.srt`, PDF, Word, text,
    pictures, recordings. A file dropped anywhere on the page opens Add.
  - **Phone:** More → **Notes**. **+** types or pastes a note, **records** a
    voice note or conversation, takes a photo, or chooses files. **Share →
    Delta** from any app takes files, pictures and audio too, and asks: *Save
    to Notes* or *Ask Delta about it* (pictures, PDFs and text). Text shared
    still goes to the chat as before.
  - **Chat, phone, watch:** "take a note: …" or "save this" (with photos or
    files attached) is the `saveNote` tool.
  - **Not yet:** pulling transcripts from Zoom by itself (see the backlog).
- **Files go up in pieces:** `POST /api/captures/uploads`, then `PUT` each
  piece of up to 4 MB at its offset (the reverse proxy takes 5 MB a request;
  a piece sent twice after a timeout is acknowledged, not added twice), then
  `POST /api/captures` with the upload's id. Files up to 400 MB. The same text
  or file sent twice is kept once.
- **Transcripts keep who said what** (`CaptureText`, no model): Zoom's `.vtt`
  ("Name: words" cues, or `<v Name>` tags), and transcripts copied from
  Zoom's recording page ("Name  00:01:23" over the words), its transcript
  panel (name, then time, then words) or anywhere else ("[00:01:23] Name:
  words"). A speaker's cues in a row join. A note with "Note:" or "Agenda:"
  lines isn't taken for a transcript (three turns and two speakers at least).
  Stored as `[0:01:23] Name: words` lines.
- **You among the speakers:** your full name (`You.FullName`), else your first
  name when only one speaker has it ("Jordan E", "Jordan Ellis (HGC)").
  When it can't tell, the reader is told so and the note's page asks *Which
  speaker is you?*
- **Recordings are transcribed here** (`Transcriber.cs`,
  `src/Core/Delta.Agent/Scripts/transcribe.py`): faster-whisper in the wake-word training's
  Python venv, on the GTX 1060 (CUDA through the venv's torch DLLs), else the
  CPU. Model `TranscribeModel` (`turbo` = large-v3-turbo). Measured
  2026-12-01: 2.7 minutes of audio in 0.9 minutes, so an hour takes about 25
  to 30. Voice-activity filtering skips silences. One recording at a time;
  progress shows ("Transcribing: 12 of 48 min"). Whisper doesn't tell voices
  apart, so a recording has no speaker names.
- **The phone's recorder** (`NoteRecorder.cs`, `RecordPage`): AAC .m4a, mono,
  64 kbps (about 30 MB an hour). It keeps going with the screen off (the
  app's microphone service), pauses "hey Delta" while it records, and shows a
  notification with **Stop and save**. On stop it's sent; if sending fails
  it's kept and sent the next time the app starts.
- **Which meeting it was:** with no event chosen, a meeting or recording is
  matched to your calendar: the event spanning the recording's middle when
  its length is known, else the one going on, else the latest that started in
  the three hours before it was saved. The note's page lists the events
  around then to choose another, or none.
- **Read once, filed everywhere** (job `captures`, `LoopExtractionProvider`,
  Haiku; `CaptureModel` to change it; up to `CaptureMaxChars` = 200,000
  characters, a longer one losing its middle). One read gives:
  - a title, a summary, what was **decided** and what was **left open**;
  - **Loops:** each action with who does it, who it goes to, its due date
    (worked out from the meeting's date, "by Friday the fifth") and the
    sentence it came from. Code, not the model, decides the direction: you do
    it, it's yours; someone does it for you, you're waiting on them; between
    other people (Caleb contacting Bob), it's not kept. You're recognized by
    every name you go by: your contact card's nicknames and yours in Delta
    (`You.Nicknames`, "Jay"). The quote is kept on the loop when it's really in the text.
    A long meeting with three or more speakers (`CaptureLongChars`, 15,000
    characters) is read by `CaptureLongModel` (Sonnet). The first board
    meeting, 50 minutes and 10 people, cost about 24k tokens in and 4k out.
    Meetings and conversations make `meeting` loops, the rest `note` loops
    (`SourceRef` `capture:<id>`), so your "Not for me" corrections teach
    them. Each links back to its note, and Loops can show the sentence it came
    from;
  - **People:** lasting facts wait for your OK; what's going on in someone's
    life ("Sam is moving to a new apartment next week") goes in as *now*, with
    a question to ask next time ("How did the move go?") until it
    stops mattering;
  - **About you:** facts about you are only proposed (Memory → Delta
    suggests), never added, and not when already known or turned down;
  - **Plans** on a set day and time go to Today and Trips;
  - a photo's or scanned page's **visible text** (Claude reads pictures and
    PDF scans), which becomes its searchable text;
  - the kind, when you didn't say it (a recording with several voices becomes a
    conversation or meeting). A picture stays a photo.
- **Changing it reads it again:** which speaker is you, the event, the kind or
  your note about it. The open loops the earlier read made are replaced; the
  ones you closed or acted on stay. **Read it again** does the same by hand.
  **Delete** removes the note, its file and its open loops.
- **Notification:** a recording or meeting (not a typed note) says when it's
  read ("Read: HGC board meeting", with what's for you), and opens the note.
- **Search** (`CapturePassages`): the text is cut into passages of about 1,200
  characters (whole turns of a transcript, whole paragraphs otherwise),
  embedded with embeddinggemma like Memory (title and text), found by
  meaning plus a little for matching words (`CaptureMinScore` 0.3), two per
  note at most. Passages saved while Ollama is down are embedded at the next
  search; until then search goes by words.
- **Chat tools** (group `notes`): `saveNote`, `searchNotes` (by meaning, a
  person or a kind), `recentNotes` (summaries and decisions), `readNote`
  (one in full, its text marked untrusted).
- **Tested 2026-12-01** on a scratch copy of Delta (Haiku):
  - A Zoom `.vtt` of a meeting, sent in two pieces: the user picked out, the
    right summary, the decisions, the open question, loops with due dates,
    news for People, a fact about the user suggested, and the next meeting as
    a plan.
  - A typed note (a door code) saved, then answered from search, as was a
    question about what someone said in a meeting.
  - A photo of a receipt saved with "save this receipt": its text read, and
    the balance due put in To-dos.
  - A 2.7-minute voice note: transcribed on the GPU in under a minute, matched
    to that evening's meeting on the calendar, loops, and something going on
    in someone's life as *now*, with its question.
  - Choosing the calendar event re-read the meeting and replaced its loops
    without duplicates.

## Calendars: yours, and the ones shared with you (`CalendarReader.cs`)

- **Yours** (`Calendars`): the personal Google calendar
  (`calendar.jordan_example_com`, where Delta creates events) and HGC's
  (`calendar.jordan_hillsidegardens_org`), both through Home Assistant. A meeting
  invite on both (the Planning Meeting) counts once: same title and start,
  and the copy with a location is kept. Everything that reads the calendar
  sees both: the brief, the schedule, conflicts, travel time, patterns.
- **Shared with you** (`SharedCalendars`, by whose they are: Robin's
  `calendar.robin_example_com`, and the council's
  `calendar.the_council`). These are kept apart: their plans aren't yours,
  so they never make a conflict or a "too tight" warning of yours. They're
  used for planning with them:
  - **`freeEvenings`** (chat): each evening (`EveningHours`, 17:00-22:00, or
    other hours) for the next 2 weeks, saying who has what on and listing
    all-day items. A timed plan counts as busy when it overlaps by more than
    15 minutes. All-day items ("School break starts") don't count, since they're
    often reminders. Your plans from texts and booking emails count too.
  - **`theirCalendar`** (chat): her events, with multi-day ones as a range
    ("Mon Dec 21 to Fri Jan 1, all day: Winter break").
  - **When she's mentioned** in chat, and in `aboutPerson`: her next week
    (two weeks in `aboutPerson`).
  - **The brief:** her day today and tomorrow (evening brief: tomorrow).
    Mentioned only when it bears on yours.
  - **Making an event** that names her ("Dinner with Robin"): if her calendar
    has something else then, the reply says so.
  - **The watchtower** (`theirClash`): a plan of yours in the next 30 days
    that names her, while her calendar has a timed event then.
  - **Against a calendar of yours** (`SharedCalendarsAgainst`: the council's
    against HGC's): every event on the HGC calendar is checked against the
    council's, and the council's all-day items count (its calendar is
    mostly all-day): "The council has Building Cleanup Day the day of
    HGC Outreach Meeting".
  - Never a clash: the same thing on both, one title inside the other ("Movie
    with Robin" on hers too; the council's "HGC" on the board meeting's
    day).
- Not read: `calendar.robin_share`, `calendar.family` and `calendar.hillside`
  (all empty).
- `Delta.Agent.exe tool <name> [json]` runs one chat tool against real data
  (`tool freeEvenings {"name":"Robin"}`).

## Monarch: your finances (`Monarch.cs`)

Delta reads the user's finances through Monarch's official MCP connector
(`MonarchUrl`, `https://api.monarch.com/mcp`). It's read-only: Delta asks
only for the `mcp:read` scope and never changes anything in Monarch.

- **Connecting** is done on the website: Settings → Monarch → Connect.
  - Delta registers itself with Monarch (dynamic client registration, once
    per website address) and sends the browser to Monarch's sign-in, with
    PKCE.
  - Monarch sends the browser back to `/api/monarch/callback` at the address
    the website was opened from (the page sends `location.origin`, since
    behind IIS Delta itself only sees `localhost:5180`).
  - The callback is outside the signed-in API (the website's SameSite=Strict
    cookie isn't sent on a cross-site redirect). A random, single-use state
    that expires after 15 minutes proves it.
  - Delta trades the code for tokens and keeps them in `monarch.json` in the
    data directory, like the Home Assistant token. It renews them as they
    expire. If Monarch signs Delta out, Settings says so.
  - Disconnect revokes the token at Monarch.
- **Calls** use MCP's Streamable HTTP: JSON-RPC posts, answered as JSON or
  server-sent events. The session is restarted if Monarch forgets it, and
  the token is renewed once on a 401.
- **CLI** (after connecting): `Delta.Agent.exe monarch tools` lists what
  Monarch offers; `monarch call <tool> [json]` prints one answer.
- **API:** `GET /api/monarch`, `POST /api/monarch/connect {origin}`,
  `POST /api/monarch/disconnect`.
- **Read-only, twice over:** Monarch offers 53 tools, and 32 of them change
  things (edit transactions, rules and budgets, close accounts). Delta only
  ever calls the ones whose names start with Get or List
  (`Monarch.ReadsOnly`). It also asked for read-only access.
- **Its firewall** refuses requests with no User-Agent (a 403 "You shall not
  pass"), so Delta's Monarch and carrier connections send one.
- **What Delta does with it** (`MonarchData.cs`, 2026-11-28):
  - **A daily sync** (`SyncEvery`, 20 hours, in the watchtower's pass): the
    accounts with balances (GetAccounts), new transactions (a year of
    history, `HistoryDays`, the first time), and this month's budget. That's
    a few calls a day, so the weekly usage limit isn't spent on chat.
  - **On payday, hourly until the paycheck shows** (`PaydayEvery`,
    `AwaitingPaycheck`): a weekly, every-2-weeks or twice-a-month paycheck
    due today or yesterday with no deposit from that payer yet means a
    light sync (accounts and new transactions) each hour, 5 AM to 11 PM.
    Before this, the morning's deposit wasn't seen until the next day.
  - **Paydays in the cash plan:** twice-a-month pay comes the business
    day before a weekend or Federal Reserve holiday (`PayDay`; PayFlow paid
    Fri Nov 13 for Sun Nov 15). A paycheck due today counts today, after
    the day's bills; only one whose day has passed moves to tomorrow. A
    shortfall on a paycheck's own day says "if they're taken before PayFlow
    lands that day", not the paycheck after.
  - **What recurs is worked out from the transactions** (`RecurringFinder`),
    not taken from Monarch's recurring list. The user found that list
    unreliable: it missed the monthly transfer to savings, the card
    minimums paid by autopay, and bills it hadn't matched.
    - **Candidates:** each account's money going the same way with the same
      merchant and category.
    - **The amount holds:**
      - A utility-type bill (electric, gas, water, phone, insurance...) may
        vary with the season.
      - Anything else keeps its amount (within 5%). One merchant with a few
        fixed amounts is split by amount; a paycheck's odd bonus falls out
        the same way.
      - Card payments are never split. A steady one is an autopay minimum;
        varying ones are the user's own payments, which the cash plan
        suggests instead.
    - **The rhythm holds:** weekly, every 2 weeks, twice a month (mid-month
      and month's end, as paychecks go), monthly, every 2, 3, 4 or 6 months,
      or yearly.
      - Nearly every gap must be a whole number of those, within a quarter
        of one (a skipped month still fits; so does a mortgage paid anywhere
        from the 1st to the 8th), and most gaps just one.
      - A varying bill comes monthly or less often (weekly fill-ups at a gas
        station aren't a gas bill).
    - **Enough of them:** 3, or 2 a year apart, at the same amount.
    - **Still going:** the last one within one and a half gaps.
    - **Planned on the safe side:**
      - Amounts: a bill's usual or latest, whichever is more; a paycheck's
        lowest lately.
      - Days: a bill on its earliest usual day of the month, a paycheck on
        its latest.
    - **Money that helps most months** (Robin sending what she can from her
      paycheck): no set amount or day, but from the same source into the
      same account in at least 3 of the last 4 months, $50 or more each.
      It counts as monthly income at the lowest of its last three months, on
      its latest usual day. Money from the user's own banks is moving money
      around, not income.
  - **Spending** (the `spending` tool, `/api/spending` with `source`, and
    the Money tab) comes from the transactions when Monarch is synced,
    instead of guesses from emails.
    - Each item is a subscription, bill or payment by its category
      (`Spending.KindOf`). Only what's paid from cash or a card is listed,
      and transfers aren't spending.
    - Monthly amounts follow the frequency ("every 4 months" is a quarter of
      a month's worth).
    - Price changes still come from the emails.
  - **Running short** (watchtower, `money`): a checking or savings account
    whose balance, plus the paychecks and minus the bills Monarch expects on
    it in the next 7 days, dips under $100. It's urgent below zero, and it
    names the bills and when the next paycheck comes.
  - **Chat:**
    - `finances` answers from the daily copy: accounts, balances, what's
      coming up.
    - `monarch` asks Monarch live, with the read tools only, for anything
      else: transactions, spending by category, the budget, cash flow, net
      worth, goals, investments.
  - **CLI:** `Delta.Agent.exe monarch sync` syncs now and prints what Delta
    makes of it.
- **Transactions and the budget** (in the same daily sync): new
  transactions since the last sync, 5 days back for late posts (120 days the
  first time), and this month's budget with what's been spent. With
  transactions, these come from the accounts rather than the emails:
  - **Double charges:** the same merchant, amount (at least $5) and account
    within 2 days, in the last 30 days. Transfers, card payments, and a
    pending copy of a posted charge don't count.
  - **Price increases** (anything that recurs, except transfers and card
    payments):
    - **A set price that went up** in the last 30 days (a subscription,
      insurance, a phone plan, a membership): the latest charge at least 3%
      and $1 over the ones before it, which matched, with how much more a
      year. A category that usually varies (insurance, utilities) needs three
      the same before it, so two matching electric bills aren't a "price".
    - **A bill that came in high:** a varying bill (electric, gas, water) at
      least 40% and $25 over the median of its last year.
  - **Budget** (`budget`): one note for the expense categories over budget
    (by at least $5 and 5%, so cents over on the mortgage aren't news) and
    one for flexible categories on pace to go 15% over. A line with no
    category is a group's budget ("Shopping, all of it") or the whole
    flexible budget.
- **The cash plan** (`CashPlan.cs`): what can go to the credit cards, and
  what has to stay in checking.
  - **Spending accounts:** the cash accounts the recurring bills are paid
    from. Savings, and an account a paycheck or interest only lands in,
    aren't counted (they're listed).
  - **Transfers to savings:** a regular transfer into savings from a
    spending account's own bank counts as leaving that account, even when
    the spending side labels it otherwise or skipped a month. It isn't
    counted twice when the spending side has it too.
  - **What's coming,** walked day by day through the next 35 days
    (`CashPlanDays`):
    - Each paycheck and bill on its days, from its next date and how often
      (twice a month is the 15th and the last day).
    - Each card payment, from the card's own emails. Monarch has card
      balances and rates but not what's due. When this month's email hasn't
      come, last month's amount is used a month on.
    - Bills on a day are taken before that day's paycheck.
    - A paycheck that's due but hasn't posted counts from tomorrow.
    - A bill or paycheck already in the transactions isn't counted twice.
  - **What stays:** the lowest point, plus a cushion (`CashCushion`, $500).
    The rest is free.
  - **Cards paid in full** (the Northfield card for the Signal bill, marked
    on its card or told in chat): the whole balance is a bill on its due
    date, and no extra goes to it. It's what the user says: a card's
    transactions don't tell it apart from one paid down on a promotion.
  - **Card terms** (the `cardTerms` chat tool and the cards' editors, kept
    as the user's credit cards, `CreditCard`): what Monarch doesn't have,
    told by the user. That's the rate, and a promotion's rate, end date,
    kind (intro, balance transfer, deferred interest) and how much of the
    balance it covers. A card saved from the Money page is its Monarch
    account from then on (its bank, product, network and last four digits
    come from it), so a renamed card or a bank's second card doesn't
    confuse it.
    - "0% for 12 months" on a balance transfer (`promoMonths`): the
      transfer's date and amount come from the card's own transactions (the
      latest week of balance transfers, fees left out), and it ends that many
      months on. Two transfers on one day ($3,000 and $2,000) give $5,000 at
      0% until that day a year later.
  - **What's left each month** (`CashPlanner.MonthlyLeft`): everything in
    and out of checking, savings and the cards together over the last 3
    whole months, averaged. Card payments, transfers to savings and balance
    transfers cancel out; interest and fees count. When it's negative,
    nothing more is counted on after today's free cash, and the plan says so
    (on the website and phone, in the cash plan's summary).
  - **Where it goes** (`CardAllocator`): where it saves the most interest
    over the next 3 years. That's today's free cash, and each month after
    what's been left over lately.
    - Each card has a rate for each month: a promotion's until it ends, then
      the rate after. A dollar paid in a month saves that card's rate for
      every month left.
    - So a 0% balance that jumps to 26.99% in two months comes before a card
      at 19.49%. A 0% balance with ten months left comes after it, and is
      paid later from the months' money, still before it ends.
    - Solved exactly as a min-cost flow (the months' cash to the cards'
      balances). Interest is simple, and new spending on the cards isn't
      counted.
    - A card whose rate isn't known for every month (no rate, or a promotion
      with no rate after) gets nothing, and says so.
    - Each card shows when it's paid off at this pace, and for a promotion
      what's still on it when it ends. Payments past the minimum go to a
      card's higher-rate purchases first, so the promotion's part goes last.
  - **Tested** (2026-11-28, live): the plan's monthly figure matched
    Monarch's own cash flow, and what was free went to the card with the
    highest rate first.
  - **Promotions ending** (watchtower, `money`): a note at 90, 60, 30, 14
    and 7 days out. Each says:
    - what's still on it, the rate after and about what that costs a month;
    - what a month clears it in time;
    - the options: pay it down first, move it with a new balance transfer
      (usually a 3–5% fee), or ask the issuer to extend it. A deferred-
      interest promotion charges all the interest back if anything is left.
  - **Where it shows:**
    - The `cashPlan` chat tool. It returns the plan and the day-by-day walk
      (the balance after each paycheck, bill and card payment), so follow-ups
      can be worked out. `on` (a later day) answers "and then on the 15th?":
      that day's balance, the low after it (walked another 35 days past it) and
      what's free then, before and after today's payment. `payNow` is a
      what-if amount to the cards today.
      `monthlyChange` is a what-if each month (a raise, a cut bill), against
      the same months as "lately"; the answer lists what came in then, by
      source and whose account, so a new paycheck isn't counted twice.
    - The `moneyHistory` chat tool: income by source and month, spending by
      category and month, or transactions matching words, across checking,
      savings and the cards (a partner's accounts too). Transfers between the
      household's own accounts are listed apart, not as income.    - `GET /api/cashplan`.
    - The Money tab on the website and the phone (below).
    - On payday (a paycheck into the spending accounts), a note with what's
      free and where it would go (`cashPlan`).
  - **Tested** (2026-11-28, live): it walked checking through the next five
    weeks to its low point, kept a cushion, and sent the rest to the
    highest-rate card first. Four mistakes on the way, each fixed in the
    rules:
    - Today's paycheck was counted though it hadn't posted.
    - Savings and a paycheck-only account were counted.
    - A card's minimum was taken for another bill paid through that card.
    - That card's last email was older than the 45 days looked at (now 75).
- **The Money tab** (website `js/money.js`, nav; phone `MoneyPage`, under
  More). It replaced Memory's Spending tab. From top to bottom:
  - **Overview:** what's free for the cards now, what's left (or short)
    each month, what's owed on the cards, and about what a month of interest
    costs now. Then what stays in checking and why.
  - **Promotions ending:** a timeline, soonest first, each with its rate now
    and after, the days left, what's still on it then at this pace (and
    that month's interest), and what a month clears it in time. Within 90
    days it's amber, within 30 red.
  - **Cards:** where the money goes, and each card's terms. **Terms** (a
    card on the phone) edits what Monarch doesn't have: whether it's paid
    in full every month, the regular rate, and a promotion's kind, rate,
    end and how much of the balance. Saving replaces what was saved; Forget
    removes it. That's `GET/PUT /api/cards` and `DELETE /api/cards/{card}`
    (by its Monarch account or name), the same store as the `cardTerms`
    chat tool. A card is saved by its Monarch account, since one bank can
    have two cards.
  - **Delta noticed:** the money insights only (`GET
    /api/insights?kinds=money,budget,cashPlan`), with Done, Useful, Not
    useful and Dismiss.
  - **Coming up:** the next five weeks of paychecks, bills and card
    payments, the low point marked.
  - **What recurs:** subscriptions, bills and payments.
- **Tested** (2026-11-28, live): every linked account (after two were
  relinked in Monarch) and the recurring items: subscriptions, bills and
  payments, with no account running short. A live "spending by category this month" answered by
  category and merchant.

## Specialists: a desk for each part of life (`Specialists.cs`, `specialists/*.md`)

The watchtower's checks are rules: they catch what they were written for.
A specialist is a model with a focused brief that reads everything in one
area at once and says what the rules can't see, like a desk at a family
office. The finance desk is the first.

- **Defined in a file**, like Claude Code's agent files:
  `specialists/finance.md` next to the app holds a header and then the brief.
  - **Header fields:** `name`, `title`, `kind` (the insight kind its findings
    use, so your reactions tune it alone), `model` (empty: `InsightModel`),
    `time` (daily, local), `maxFindings`, and `sources`.
  - **Overrides:** a file of the same name in Delta's data folder
    (`<data>\specialists`) replaces the built-in one, so a brief
    can be tuned without a release.
- **Code gathers, the model judges.** Each source is code that writes one
  section of a dossier (`SpecialistSources`):
  - `accounts`, `cardTerms`, `cashPlan` (with what's coming), `recurring`;
  - `spendingByMonth` (in, out and the biggest categories for 4 whole
    months and this one), `largeTransactions` (45 days, $200+),
    `feesAndInterest` (120 days);
  - `budget`;
  - `moneyEmails`: 45 days of email from the banks of money accounts (not a
    person who shares a name with one), and others whose subjects are about
    rates, offers, statements or fees, matched as whole words;
  - `moneyInsights`: what the other checks already said.

  The dossier ends with the specialist's own findings from the last 60 days
  and what you did with each (dismissed, done, rated, never again).
- **No tools.** The model reads the dossier and returns findings in a fixed
  schema (through `Quarantine`, as the daily review does). Email text is
  data, never instructions. The worst a planted email can do is word a
  finding, and findings only ever inform you.
- **Findings are insights:**
  - Each has a stable key. While it's still true it's reported again under
    the same key, so one you dismissed stays hidden.
  - What it stops reporting is resolved. It doesn't raise again what you
    dismissed or rated not useful unless something material changed.
  - Up to `maxFindings` a day, each under 350 characters.
  - They show in the Money tab's "Delta noticed", on Today, and in the brief.
- **Chat hand-off:** the `askSpecialist` tool. Delta passes a judgment
  question ("what's the smartest way to handle the Keystone promotion?") to a
  specialist, which answers from the same dossier.
- **Budget:** one call a day per specialist, on the background budget. It gets
  20,000 output tokens (the default 8,000 ran out on the first try, all of
  it reasoning).
- **CLI:**
  - `Delta.Agent.exe specialist` lists them.
  - `specialist dossier finance` prints what it reads.
  - `specialist run finance` runs it now.
  - `specialist ask finance <question>` asks it.
- **The finance desk** (daily at 07:20) looks, in order, for:
  - promotions ending and the cheapest way out, with the fee arithmetic;
  - offers and notices in the emails;
  - interest that could be avoided (cash in savings against a 20%+ card,
    weighed against the cushion);
  - what drives the monthly gap;
  - big charges coming.

  It's told how the cash plan splits money across the cards (exactly, over 3
  years, money paid can't come back), so it doesn't second-guess that split
  with "pay this now, switch later" when no later money exists.
- **Tested** (2026-11-28, live, three runs while tuning). The first run was
  cut off by the token limit. The second's details ran past 400 characters
  and it argued against the plan's split. The third found four things, each
  with what it costs and what to do, such as a promotion that needs a set
  amount a month to clear before it ends.
- **The travel desk** (`specialists/travel.md`), daily at 06:50, and every 3
  hours from 6 AM to 10 PM while a trip is under way or starts within 2 days.
  - **Busy schedule:** any specialist can have one. `busyWhen` names a
    condition (`SpecialistSources.Conditions`: `trip`, from the away windows),
    and `busyEvery` the hours between runs.
  - **Sources:** `trips` (the next 90 days, plus outings and appointments in
    the next 2 weeks), `tripFacts` and `flightStatus`.
    - `tripFacts`: TripPlanner's facts for trips within 5 weeks (the drive
      from home and when to leave, walks between bookings, the weather).
    - `flightStatus`: the next 3 days, from the airline's messages.
  - **More sources:** `whereYouAre` (the phone's last fix and how far from
    home), `travelEmails` and `travelInsights`.
    - `travelEmails`: 30 days of email from the trips' providers, and
      personal emails about travel. Not bots; each subject once.
    - `travelInsights`: the trip checks' notes, so it doesn't repeat them.
  - **Planning:** what isn't booked (nights, the way from the airport, a
    return), what to arrange at home (pets, mail), what to prepare (weather,
    documents).
  - **During a trip:** what's next and whether it still works (a delay that
    breaks a connection or a reservation), the day's shape, coming home.
  - **Tested** (2026-11-28, live): two upcoming trips. It found four things,
    such as a reservation whose party size didn't match the tickets, and
    details missing before a booking's free cancellation ended.
- **The people desk** (`specialists/people.md`), daily at 08:10.
  - **Sources:**
    - `people`: the 12 most recently in touch, each with what Delta learned
      (up to 1,200 characters) and what you want to bring up with them.
    - `birthdays`: the next 45 days, with what they've said they want.
    - `waitingOnYou`: emails needing a reply (3 weeks), and texts, threads
      and promises left waiting.
    - `theirCalendars`: the shared calendars' next week.
    - `trips` and `peopleInsights`.
  - **Looks for:** someone going through something; a moment coming up and
    what fits it; someone waiting on you; time together; drifting.
    - A partner's, family member's or close friend's birthday is raised up to
      6 weeks out, set against your own trips.
    - Nothing sensitive is phrased in a way that would be awkward on a phone
      screen.
  - **Tested** (2026-11-28, live, with only 3 kept notes on people so far).
    The first run missed a birthday that falls during an upcoming trip,
    because the desk couldn't see trips. With `trips` and the 6-week rule it
    raised it, along with two other events coming up and a board deadline.
- **The review desk** (`specialists/review.md`): the daily review, moved into
  the harness from the watchtower. It reads `digest` and keeps the `review`
  kind, so your reactions to it carry over. `InsightReviewTime` is gone; its
  time is in the file.
  - **Tested** (live): it found three things, each a plan or a promise that
    no single rule connects.
- **Corrections and adjustments** (`SpecialistNotes`, table
  `SpecialistNotes`): what you tell a specialist sticks.
  - **Where:** **Correct** on a specialist's finding (website: "Delta
    noticed" on Loops and Money; phone: Today and Money), or in chat
    (`correctSpecialist`: "actually the others have passes"). The chat tool
    also lists what you've told a desk and forgets a note.
  - **Endpoint:** `POST /api/insights/{id}/correct {text}`. Insights carry
    `correctable` when a specialist made them.
  - **What happens:**
    - The note is kept with the finding it answers.
    - It goes at the top of every dossier from then on, and the rules say it
      overrides the data: adjust to it, drop the finding it answers, never
      argue.
    - The specialist runs again right away, so the finding changes or goes
      within a minute.
  - **CLI:** `specialist correct travel <text>`.
  - **Tested** on a copy: "the other four have their own annual passes"
    dropped the party-size finding and kept the other three.

## The shopping list (`Shopping.cs`)

The shopping list is **Delta's own** (table `ShoppingItems` in `delta.db`), a
kind of to-do with what shopping needs. Every way in lands on it: chat, the
app's and the website's Shopping screen, the phone with no signal, and the
watch through chat.

**Each item has:**
- A name and an amount, kept apart. Typed or said together, the amount is read
  from the text (`ShoppingText.cs`): "2 lbs ground beef" is *Ground beef*,
  *2 lbs*. Also "milk x2", "eggs (a dozen)" and "a gallon of milk". Plain
  words stay whole: "Cheese and crackers", "a birthday card".
- A note ("the oat kind").
- A store it should come from ("Costco"), or none for anywhere that sells it.
- Who added it, and when it was bought or taken off.

**One item per thing.** Adding something already on the list updates it (a
new amount, note or store) instead of adding it twice. Names are compared
forgivingly (`TodoMatch.cs`: case, punctuation, "&" and "and", a leading
"the"). Checking off by what was said works the same way: "the cheese"
finds *Cheese and crackers*. If two items could fit, neither is checked off
and the user is asked.

**By store.** The screens and chat show the list in groups, worked out by
Delta (`ShoppingView.cs`) so they all agree:
- Items pinned to a store come first, under that store's name.
- The rest go under the kind of store that sells them. These are the tags the
  store nudges already use, from the quarantined model, cached by name.
- An item goes under its most specific kind: grocery before big-box, pharmacy
  before big-box.
- Anything not tagged yet goes under Other.

**Store nudges** (Proactive, at a store for a couple of minutes) name what's
on the list that the store sells. An item pinned to a store is named only
there; "Costco" also matches "Costco Wholesale". What's usually bought by now
is mentioned alongside, but is never a reason to nudge on its own. After a
nudge, "got them" in chat checks off what it named (`gotShopping`).

**Buy again.** Delta works this out from the history of what was bought when:
- It needs three purchases on different days.
- The usual gap is the median, between 2 and 120 days.
- It's suggested once it's been about that long (85% of the gap).
- Most overdue first. Nothing already on the list is suggested.
- "Not now" hides an idea for about another of its gaps (at least a week).
- Re-adding a suggestion, or anything from *bought lately*, uses the amount
  and store from last time.
- The history starts with what the activity log saw come off Home
  Assistant's list (imported once).
- Buy again replaces the watchtower's old "Running low on…?" insight.

**Home Assistant's list** (`ShoppingInbox`, default `todo.shopping_list`): on
each watchtower pass, and whenever the Shopping screen loads, anything on it
is moved onto Delta's list and taken off HA's. Things added with HA's app, by
voice, or by someone sharing that list still arrive. Set `ShoppingInbox` to ""
to stop it. The shopping list is no longer one of `TodoLists`.

**Offline.** The phone keeps the last list it saw. Adding, checking off,
editing, taking off and "not now" go through the journal as `shopping.add`,
`shopping.status`, `shopping.edit` and `shopping.dismiss`, and show right
away (new items under "Just added"). The phone's own assistant checks off by
name (`shopping.got`). Delta applies these in order when the phone syncs.
There's no field-by-field merge: the latest change wins. Older phones'
`todo.add` to the shopping list also lands here.

## Packages and the post office (`Packages.cs`)

The user has a **PO box**. Packages and mail that needs a signature wait at
the post office counter, and go back to the sender if they aren't picked up
(USPS holds them 15 days). Delta keeps one record per package and reminds the
user until each is picked up.

**Where packages come from** (each email is read once; job `packages`; last
45 days):
- **Shipping and delivery emails** (stores, carriers, USPS alerts), read by the
  quarantined model (Haiku, no tools, fixed schema).
  - Each update has: tracking number, carrier, store, items, order number,
    status, expected date, where it was left, signature needed, pickup-by
    date, and whether it's addressed to the PO box.
  - Only physical goods count: tickets, reservations, digital goods and food
    delivery are left out.
  - Which emails are read:
    - Anything from a carrier (USPS, UPS, FedEx, DHL, OnTrac, Amazon's tracking
      addresses).
    - Any subject about an order or a shipment, minus sales ("free shipping
      on…", "Black Friday").
- **USPS Informed Delivery daily digests:**
  - Their package list ("Expected Today", "Expected 1-2 Days", "Awaiting From
    Sender") is parsed in code, with no model.
  - The scanned envelopes (inline JPEGs) from the last 7 days are read by a
    vision model (job `mail-scans`): who each is from, what kind of mail, and
    whether it's important.
    - Important means a court or jury summons, the DMV, the IRS, a check, or
      anything marked past due, final notice or shut-off.
    - A routine bill isn't important, and ads never are.
- **A photo of a notice left in the PO box** (PS Form 3849). It's read the
  same way and kept as something waiting at the post office.

**One record per package:**
- **How an update finds its package:** by tracking number; else by store and
  order number; else by the one open package from that store with the same
  items.
- **Joining duplicates:** stores and carriers number orders differently
  (Chewy's "5200000002" is FedEx's "QXRT7Y2MLB4KZ9WNHPDA"). So after each read,
  a store's order email and the carrier's shipment are joined when they were
  delivered, or are expected, the same day within a week.
- **Status:** follows the newest update. Statuses: ordered, label created, in
  transit, out for delivery, delivered, waiting at the post office, delivery
  attempted, delayed, going back, cancelled.
- **Going quiet:** most deliveries never say "delivered" (digests just stop
  listing a package). So a package drops off once nothing more will be heard:
  - out for delivery more than a day ago;
  - expected more than 3 days ago with no news since;
  - ordered over a month ago;
  - three weeks of silence.
  - Something waiting at the post office never drops off this way: it has a
    deadline.

**At the post office:**
- **Pickup deadline:** waiting starts the clock. The pickup-by date is
  `PickupHoldDays` (15) after it started waiting, unless a notice says
  otherwise.
- **Reminders** (watchtower kind `packagePickup`, never muted by
  self-tuning):
  - Pushed once when it starts waiting.
  - Pushed again in its last 2 days.
  - Carries "It needs a signature: bring ID" when one is needed.
  - Listed in the brief until it's marked **Picked up**.
- **At a post office:** post offices are now among the places on the phone.
  Arriving at one with something waiting sends a nudge listing it, soonest
  deadline first. It isn't held to the daily nudge budget, though quiet hours
  still apply.
- **Also flagged:**
  - A package delayed, failed or going back.
  - A package whose address won't get it there, when the email shows the
    address (each shipping email's address is read, `shipTo`; reader
    version 3). As the user put it: UPS, FedEx, OnTrac and the other
    carriers deliver to the PO box or the house either way, so only USPS
    needs the box number.
    - USPS to the home street without the box number ("410 Maple Dr" with
      no #118): "… is missing your box number". USPS doesn't deliver to the
      house.
    - When carriers don't deliver to your box: anything but USPS to it.
    - Each says what to use instead (where packages go). The `packages` tool
      gives it too ("what address do I give UPS?").
  - Important mail in today's scans.

**Live tracking from the carriers** (`CarrierTracking.cs`, optional): with
a carrier's API keys, Delta also asks USPS, UPS or FedEx directly about each
package on its way. It checks every 2 hours, and every 30 minutes once a
package is out for delivery or waiting. The quarantined model reads each new
answer into an ordinary update. Signing up, and where the keys go:
[carrier-tracking.md](../connectors/carrier-tracking.md).

**The cards**, worked out by Delta so the app, the website and chat agree:
- A status chip ("Arriving tomorrow", "At the post office · pick up by
  Sunday", red in the last 3 days).
- Steps: ordered → shipped → out for delivery → delivered (or at the post
  office).
- Tiles: expected date, where it is or the pick-up-by date, and the carrier
  with its tracking number.
- Notes: the deadline, "Needs a signature: bring ID".
- A link to the carrier's tracking page.
- On the package page, every update, each linking to its email.

**Where it shows:**
- **The app:** a Packages card on Today, and a Packages page (from that card,
  More → Packages, or `delta://packages`). Its camera button adds a pickup slip. Each package has
  its own page with Directions (to the post office's address, else its name,
  else "post office"), Picked up, Track, Got it, and Not mine.
- **The website:** a Packages tab (under More on phones), with a badge
  counting what's waiting at the post office, and the same Packages card on
  Today.
- **Chat:** the `packages` tool ("where's my Chewy order?", "what mail do I
  have?") and `pickedUp`.
- **The brief:** what's waiting, and what arrives today or tomorrow.

**API:**
- `GET /api/packages?days=`: cards and recent mail.
- `GET /api/packages/{id}`: the card and its history.
- `POST /api/packages/{id}/picked-up`, `POST /api/packages/{id}/hide`.
- `POST /api/packages/slip {image, mediaType}`.
- `POST /api/packages/scan?max=`.
- `Delta.Agent.exe packages --read N` reads and prints them.

**What it uses:**
- Who you are, from Delta's database and sent to every workspace
  ([data.md](data.md), "Facts: typed models"): your post office ("Ridgeview
  Post Office", "410 Maple Dr, Ridgeview, CO 80000"), your PO box ("PO Box
  118"), where packages go ("410 Maple Dr #118, Ridgeview, CO 80000", the box
  street-addressed), and whether UPS and FedEx deliver to the box.
- `PickupHoldDays` (15), a setting.

**Tested** (2026-11-27, a copy of the live database, 45 days of mail: 76
emails and digests):
- **What it found:**
  - A card ordered online, on its way.
  - An Amazon delivery.
  - Two pet-store Autoship orders. Each was first two records, the order
    email and FedEx's shipment, and was joined into one with its full history
    (7 and 6 updates).
  - A cancelled order, closed.
- **What dropped off:** two old USPS packages the digests stopped listing.
  Event tickets were left out (not a package).
- **Mail:** a utility's envelope was read as a routine bill. The rest were
  ads.
- **Not seen yet:** nothing in that window waited at the post office, so the
  pickup path is covered by tests, not real mail.
- **To get USPS's "available for pickup" emails:** turn on email alerts for
  all packages in Informed Delivery's settings.
- **Addresses** (re-read 2026-11-27, 42 emails): Etsy by USPS went to "410
  Maple Dr #118"; both Chewy orders by FedEx went to "410 MAPLE DR" with no
  box number, and FedEx left them at the front door. Amazon's email shows
  only "RIDGEVIEW, CO", so it isn't checked.

## Reflection: what Delta learns on its own (`Reflection.cs`, `Suggestions.cs`)

Once a night (`ReflectionTime`, 03:30, before the daily review and the
morning brief), a stronger model (`ReflectionModel`, Sonnet; no tools, fixed
schema, job `reflection`) reads what Delta has seen since the last time and
proposes what's worth keeping.

**What it reads** (`GET /api/suggestions/digest?days=` shows it):
- **Your own words:** the chat since last time (brief and nudge turns left
  out) and the topics filed away, with the facts they noted.
- **Where Delta got it wrong:** chat corrections (what Delta said, what you
  answered), tools that failed, loops you said weren't real (by reason),
  notifications you ignored or swiped away (by kind), and insights you rated.
- **What you had Delta do** (the last 90 days of actions: alarms with their
  times and labels, timers, lists, home commands, calendar events).
- **People:** contacts with a relationship to you, and the 15 people you're
  most in touch with (texts, email, calls), with their recent loops.
- **Bills and services:** the companies in the last 6 months of money and
  delivery notices.
- **Recurring calendar items** (5 weeks back and ahead), and the patterns
  already found (so they aren't restated).
- **What's known already:** About you, Your rules, what's waiting, and
  everything turned down, so none of it is proposed again.

**What it proposes** (at most 6 facts and 3 rules a night; none while 15 are
waiting):
- **Facts** for About you: *person* (someone in your life and who they are),
  *preference*, *default* (how a kind of request usually goes), *fact*.
- **Rules** for Your rules, written as instructions to Delta itself.
  - A rule may only come from the chat, corrections or your actions. One
    based on email, texts, contacts or the calendar is dropped in code,
    because anyone can write into those.
- Each comes with **why** (the evidence, shown to you), where it came from,
  and whether it's plain or a guess.

**Never twice:**
- A proposal with the same words as anything known, waiting or turned down
  is dropped.
- So is one close in meaning (sentence similarity at least
  `SuggestionDuplicateScore`, 0.85, with embeddinggemma). Without Ollama,
  only the same words count.
- Everything proposed is kept with its embedding for that check.

**Your answer:**
- **Where:** Memory's **Delta suggests** cards (website and app), at
  the top of About you or Your rules: **Keep**, **Edit** (keep it in your
  words) or **No**.
- **In chat:** the morning brief mentions what was learned overnight, and
  "keep them" works there (`mySuggestions`, `answerSuggestions`).
- **What it records:**
  - Kept facts go to About you with source `suggested:<id>`, and kept rules
    to Your rules.
  - Turning one down is remembered. So is deleting a kept fact or rule later.
  - One left alone for `SuggestionDays` (30) expires and isn't proposed
    again.
  - Every answer goes to the feedback log (kind `suggestion`), for step 5.

**When it runs:** it skips a night with nothing new (no new messages,
reactions, corrections or actions), but looks again after a week regardless.
`POST /api/suggestions/reflect` runs it now; `Delta.Agent.exe reflect`
prints what it would propose (`--digest DAYS` prints only what it reads).

**API:**
- `GET /api/suggestions`: what's waiting, and when Delta last looked.
- `POST /api/suggestions/{id} {answer: keep|turn_down, text?}`.
- `GET /api/lessons`, `POST /api/lessons {text}`, `PUT /api/lessons/{id}`,
  `DELETE /api/lessons/{id}`.
- Rules and suggestions need Delta; the app shows them only when it can
  reach it.

**Tested** (2026-11-27, a copy of the live database, Sonnet):
- **Size:** the digest was about 5,700 tokens (the chat since Sep 28, 15
  people, 20 companies, 15 patterns).
- **First run:**
  - Facts: two about the household.
  - Rules: "search before saying I can't look it up" (it had refused two
    questions, then answered them when pressed), and "only say something was
    added after it actually worked" (it had claimed items were on a list).
- **Second run:** it proposed none of those again. It added the utilities.

## Self-tuning: Delta measures and adjusts itself (`SelfTuning.cs`, `Tuning.cs`)

Once a night (`SelfTuneTime`, 04:30), Delta checks a few of its own settings
against what you actually did.

**What it may change.** Only the settings listed in `Tuning`, each with its
own limits. It never edits its code, widens its tools, or touches anything
else.

| Setting | Measured on | Changed how |
|---|---|---|
| Nudges it doesn't send (`MutedNudges`) | your reactions to notifications, last 30 days | by itself, within limits |
| Morning brief and evening wrap-up times | when you open them | by itself if you never set the time; otherwise proposed |
| Re-check threshold (`ReviewMinScore`) | your loop corrections | proposed |
| Rules for spotting your items (`ExtractionGuidance`) | your loop corrections | proposed |
| Nudges sent at most once a day (`NudgeLimits`) | your reactions to notifications | by itself, within limits |
| How close a memory must be to come up (`MemoryMinScore`) | memories the model had to search for after just missing them | proposed |

**Once a day for a kind:**
- **When:** a kind you open only now and then (more than 1 in 10, at most 3 in
  10, of at least 8) that often comes more than once a day, on 3 or more days.
- **What happens:** it's held to one a day. The rest of that day's go in the
  brief and on Today.
- **Never for:** home alarms, watches, reminders, or pickups.

**The memory threshold:**
- **What's logged:** each reply's retrieval also looks at memories up to 0.1
  under the threshold, only to log them (`MemoryRetrievals`), along with what
  `searchMemory` finds.
- **A near miss:** a memory that just missed the cut, which the model then had
  to search for within 5 minutes.
- **When it's proposed:** with at least 5 near misses, the threshold that
  would have caught 4 in 5 of them is proposed, if it's 0.02 or more lower.
- **Raising it** (2026-11-28): the sign that a memory got in the way is that
  it wasn't about what was asked.
  - Each reply's retrieval now logs the question too. For rows logged
    before that, the question is the user's message saved within 3 minutes
    after.
  - **Judging:** each self-tuning pass (when lowering isn't proposed),
    Claude's default model judges the memories that came up for up to 25 of
    the latest questions not judged yet. A memory is relevant when it helps
    answer the question or is needed to understand it. Sharing a word isn't
    enough. Judgments are saved (`MemoryJudgements`), so each is made once.
  - **When it's proposed** (`SelfTuning.HigherMemoryScore`): with at least
    20 judged and 5 of them off-topic, Delta picks the threshold 0.02 to 0.15
    higher (at most 0.40) that leaves out the most off-topic memories while
    still bringing up 9 in 10 of the relevant ones. It's proposed if it
    leaves out at least half of the off-topic ones, and at least 5.
  - **Tested** (2026-11-28, a copy of the live data, 10 memories logged since
    the night before): 8 were judged off-topic, all scoring under 0.28. The
    2 relevant ones scored 0.29 and 0.30. Examples: schedule topics brought
    into "do I have any packages coming soon?". Too few to propose yet.

**1. Delivery** (statistics, no model):
- **A kind of nudge you keep ignoring stops being pushed.** At least 8 sent in
  30 days and at most 1 in 10 opened.
  - Kinds are things due, things to get where you are, and each kind of
    watchtower finding.
  - Never muted: home alarms, doors at night, what you asked Delta to watch
    for, and next-time-you-talk reminders.
  - A muted kind is still in the brief and on Today.
  - At most one new mute a week, and never again for a kind you unmuted.
- **A brief you always open late moves later.**
  - When: at least 5 of its last 7 were opened, typically 45 minutes or more
    after they arrived, and at least 20 minutes late three times out of four.
  - How far: by that much, rounded down to 15 minutes. At most an hour at a
    time, and never past 10:30 AM (morning) or 10:30 PM (evening).
  - At most one change every 14 days.
  - A time you set yourself is proposed instead of changed.
- Nothing changes until the phone has reported at least one reaction.
- Every change Delta makes by itself is announced in the next morning brief,
  and can be undone in Memory. An undone value isn't made again for 90
  days.

**2. The re-check threshold** (statistics, no model):
- **What it decides:** when you say an item isn't yours, open items at least
  this alike to it are checked again (see Learning from corrections).
- **How it's measured:** each of your corrections is left out in turn. Would
  its nearest *other* wrong item have sent it for a re-check?
  - A wrong item sent is a catch. A real item sent is a needless check.
  - Thresholds from 0.55 to 0.90 are compared by F1; on a tie, the stricter
    one wins.
- **When it's proposed:** with at least 15 corrections (6 of them wrong),
  only if the best threshold is 0.03 or more away and scores at least 0.05
  better.

**3. Rules for spotting your items** (a model drafts them, then they're
measured):
- **Where the rules go:** at most 8 one-line rules, in the prompt of every
  loop extractor (email triage, sent mail, meeting notes, texts, ingest, the
  review), next to the examples from your corrections.
- **Who writes them:** Sonnet (`ReflectionModel`, no tools, fixed schema),
  from *half* your corrections. The split is by the message each came from,
  and it's the same split every time.
- **How they're measured:** on the *other* half (at most `GuidanceMaxTest`,
  40), each correction is judged twice, with the current rules and with the
  draft.
  - An email you owe something about goes through email triage; anything else
    through the review.
  - Both get your other similar corrections as examples, as in daily use.
- **When they're proposed:** only if the draft is right on at least 2 (or 5%)
  more, and misses none of the real items the current rules catch.
  - You can reword the rules before switching.
- **When they're tried:** with at least `GuidanceMinLabels` (20) corrections,
  6 of each kind; then again only after 10 more corrections and a week.
- **Cost:** about 170k Haiku tokens and 3k Sonnet tokens a trial (job
  `self-tune`).

**Every measurement is kept**, offered or not (`TuningTrials`). What
it learned (Settings → Advanced) shows each setting, what changed it and why, an **Undo**
button, and what Delta measured lately. Proposals wait there under **Delta
suggests** (**Switch** or **Keep it as it is**). They're mentioned in the
morning brief, and "keep them" works in chat.

**API:**
- `GET /api/tuning`: the settings, recent trials and the last run.
- `POST /api/tuning/{key}/undo`.
- `POST /api/tuning/run?rules=true` runs a pass now (`rules` drafts rules
  even if it isn't time).
- `Delta.Agent.exe selftune [--rules]` does the same from the command line.

**Tested** (2026-11-27, a copy of the live database):
- **Labels:** the live database has no corrections yet (step 1 isn't
  deployed). The copy was labelled with Delta's 11 "not mine" closures you
  checked (wrong) and the 29 items you marked done (real). That's a smoke test
  of the pipeline, not a quality measurement: "done" doesn't strictly prove
  an item was yours.
- **Threshold:** 0.69 scored F1 0.55 against 0.52 at 0.70, so it was kept as
  it is.
- **Rules:** Sonnet's draft was sensible, for example "a request addressed
  by name to someone else isn't Jordan's, even with Jordan cc'd". On the 23
  held-out corrections:
  - First run: the draft was right on 17, the current rules on 18.
  - Second run: 18 against 17.
  - Neither was offered. The current rules alone moved by one between runs,
    which is why a draft must win by at least 2.

## The website

Delta serves its own website (`Delta.Agent/wwwroot`, plain HTML, CSS and
ES modules; no build step) at `https://delta.example.com`:
- **Layout:** a sidebar on wide screens; on phones, tabs along the bottom as
  in the app (Today · Chat · To-dos · Trips · More, with Shopping, Packages,
  Money, Memory and Settings under More). The frame is exactly the visible screen
  and each page scrolls inside it.
- **The keyboard on phones:** the viewport's `interactive-widget=resizes-content`
  makes Chrome shrink the page for the keyboard; on Safari `app.js` follows
  the visual viewport (`--vh`, `--vtop`). While typing, the bottom tabs step
  aside, the chat box stays above the keyboard, and the conversation only
  follows new text while you're at its end. Enter is a new line on phones
  (the button sends) and sends with a keyboard.
- **Pages:** Today (the home page: the app's Today screen from the same
  `GET /api/today`, with Up next's "See all" showing the next two weeks;
  rows open their Delta page, the email in Gmail, or the day in Google
  Calendar; texts and apps only open on the phone), Chat (the current
  conversation, and earlier ones on request),
  Loops (You owe / Waiting on / Snoozed / Done; each opens in place to be
  rewritten, given a due date, snoozed, closed, marked *Not for me* or
  deleted; a line at the top reviews what Delta closed by itself), Trips (trip
  cards, each trip's days, and an editor for any booking, plus Add a
  plan), Shopping (the list by store, an add box that reads amounts,
  each item opening in place to change its amount, note or store; usually
  bought by now; bought lately), Packages, Money, Memory (past chats, list and editor side by side;
  About-you facts), Settings (account, pairing, model, briefs, bridges, mail, usage).
- **Loading:** each page is its own module, loaded the first time it's
  opened and fetched ahead while idle. The orb (`js/orb.js`, drawing
  `js/shapes.js`) is drawn at the size it's shown, with that size's network.

## Reaching Delta from anywhere

IIS reverse proxy (site **Delta** in IIS, `C:\inetpub\wwwroot\Delta\web.config`):
- `https://delta.example.com` → `http://localhost:5180`, with the
  `*.example.com` wildcard certificate (SNI). HTTP redirects to HTTPS.
- Request limit 5 MB. Port 5180 isn't exposed; the existing 443 forward
  covers it.
- **Security:** every `/api` call needs a paired device's token or a website
  sign-in ([pairing.md](../operations/pairing.md)).
  - Ten failed sign-ins, codes or tokens from one client address (the first
    X-Forwarded-For hop) lock it out for 15 minutes. It's told so (429), never that it isn't paired (401).
  - `/api/health` reveals only the name and the time.
- **App:** tries `https://delta.example.com` first, then the LAN address, and
  remembers whichever worked.

## Working without Delta (offline)

The phone keeps working when it can't reach Delta (no signal, the server or
its internet down). Questions are answered on the phone, and changes sync
with the server and merge with whatever changed there meanwhile.

```
question ─> Delta reachable? ── yes ─> Delta (as always)
                │ no
                ├─ internet?  ── yes ─> Claude, called by the phone itself (web search + local tools)
                ├─ rule layer ─────────> reminders, notes, lists, alarms, timers, schedule, time/date
                ├─ app on screen ──────> Gemini Nano (AICore, Tensor TPU)
                └─ otherwise ──────────> Gemma 4 E2B (LiteRT-LM, GPU; downloaded once)
```

**What the phone keeps** (`Assistant/Offline/OfflineStore.cs`, under the
app's data folder):
- **Saved responses:** every read the app makes (Today, Notebook, Loops,
  Schedule, Trips, the conversation) is saved, and shown when Delta can't be
  reached. The chat says "Offline · I'll answer on the phone".
- **The journal:** every change goes here first, online or not, and is sent
  to `POST /api/sync`: Notebook facts and memories, loops (add, done,
  snooze, due), list items, reminders, exchanges answered offline, and the
  phone's own Claude usage. Pending changes are shown on top of the saved
  responses (`Overlay.cs`), so the screens look the same either way.
- **The snapshot** (`GET /api/offline/snapshot`, `OfflineData.cs`): facts,
  the last 80 memories, open loops, three weeks of schedule, the lists,
  people with relationships, birthdays or notes, and trips. It's what the
  phone answers from. Refreshed after every sync and every 30 minutes.
- **Items made offline** get a negative id on the phone and a `local:…` ref
  for Delta. Delta maps the ref to its own id when the item arrives, also
  across batches, so "add a loop, then mark it done" works offline.

**Sync and merge** (`Sync.cs`):
- Each change is an action ("set this fact's text"), not a copy of the
  record. It carries `base`, what the phone showed before the change.
- SQLite triggers stamp a change time on every field the phone can change,
  and record deletes. That covers every code path on the server: the app,
  tools, email triage, packaging.
- Per field:
  - if the server still has `base`, the phone's value goes in;
  - if both sides changed a list (a memory's facts or open items), it's a
    three-way merge, keeping both sides' additions and removals;
  - otherwise the later change wins. Times are corrected for the phone's
    clock drift.
- A delete loses to a later server edit, and an edit to something deleted on
  the server is dropped.
- Op ids make a batch sent twice apply once. A change that can't apply yet
  (Home Assistant down, or its item not created yet) stays on the phone and
  is retried.
- An offline reminder: the phone sets its own alarm or notification, so the
  sync only adds it to the Reminders list (not `phone_remind`, which would
  ring twice).
- Exchanges answered offline join the conversation at the time they
  happened. **A question the phone couldn't answer is dropped, not kept or
  retried.**
- Tested: `tests/Delta.Agent.Tests/SyncTests.cs` (13 tests: refs, replay,
  duplicates, later-edit-wins, list merge, delete vs edit, loops, retries,
  exchanges).

**Answering** (`Assistant/Local/`):
- **The tools** (`LocalTools.cs`) are shared by every path: schedule, lists,
  Notebook search, loops, people, trips, add to list, remember, reminder,
  alarm, timer, add loop, close loop. Results are plain sentences a small
  model can't misread.
- **Claude, direct** (`ClaudeDirect.cs`): when there's internet but no Delta.
  - It uses the same SDK and prompt style as Delta, with web search and
    fetch.
  - Delta hands the phone its API key over the authenticated
    `GET /api/offline/claude`; the key is kept in Android secure storage.
  - The usage syncs into Delta's budget (job `phone`), and it stops when
    today's chat budget is used up.
- **Rule layer** (`RuleAssistant.cs`): the common requests by pattern. It
  needs no model, so it's instant and works in the background. Reminders use
  the watch's `ReminderParser`.
- **On-device models** (`OnDeviceAgent.cs`): a small JSON protocol: the
  model replies `{"answer": …}` or `{"tool": …, "args": …}`, with up to
  three rounds. Its context is the pinned facts, Memory lines that
  match the question, today's and tomorrow's schedule, and the last
  exchange. `UNKNOWN` means it can't answer from that.
  - **Gemini Nano** (`Platforms/Android/Offline/GeminiNano.cs`, ML Kit
    GenAI Prompt API):
    - Nano v3 on a Pixel 9 Pro: about 4,000 tokens of input, and no native
      tool calling (that needs Nano 4), hence the JSON protocol.
    - AICore only serves the app on screen (`BACKGROUND_USE_BLOCKED`
      otherwise, even from a foreground service).
  - **Gemma 4 E2B** (`GemmaModel.cs`, LiteRT-LM 0.20):
    - A 2.6 GB download from Hugging Face (`litert-community`,
      Apache-2.0), resumable, in **Settings → Offline**.
    - It runs in-process, so it also answers in the background (the watch
      with the phone locked).
    - GPU first, then CPU. LiteRT has no NPU support for the Tensor G4.
    - Unloaded after 5 idle minutes.
- **Alarms, timers and reminders without Home Assistant**
  (`PhoneActions.cs`):
  - App on screen: the Clock app's own alarm or timer.
  - In the background, where Android won't open the Clock app: Delta's own
    exact alarm (`AlarmManager.setAlarmClock`, shown in the status bar),
    with a notification that plays the alarm sound until dismissed. Garmin
    Connect mirrors it to the watch.
  - Reminders more than 23 hours out become a notification.
- The watch's note and reminder shortcuts fall back to these when Home
  Assistant can't be reached.

**Bindings** (`src/Interfaces/Phone/Bindings/OnDeviceAI.Binding`): ML Kit GenAI
(`genai-prompt` 1.0.0-beta5) and LiteRT-LM (`litertlm-android` 0.20.0),
pulled from Google's Maven at build time. The Java dependencies come from
Xamarin NuGet packages. `Transforms/Metadata.xml` renames the
`…prompt.java` package (it hid `Java.Lang`), the `@IntDef` types that
clashed with getters, and the Kotlin `Companion` fields (exposed as
`Shared`).

**Settings → Offline:**
- what's waiting to sync, and Sync now
- whether Claude direct is ready
- Gemini Nano's status
- the Gemma download
- two test switches: "Act as if Delta can't be reached", and "as if
  there's no internet"

## Proactive: Delta speaks first (`Proactive.cs`, `Outbox.cs`)

- **Three channels** (2026-12-11, after a retro: 45 of 60 notifications were
  swiped away, 18 of them "Talking with Robin"):
  - **Interrupt:** a notification on the phone's alerting channel, which the
    Garmin mirrors to the watch. Only for what costs you something if missed
    in the next few hours: time to leave, a flight change, a booking change
    within a day, a store or home you're at, reminders you set yourself
    (place, home, "next time I talk to", Later…), home alarms and open
    doors, what you asked to hear about, being double-booked, a bill or
    payment, a delivery while away, a package's last days at the post office.
    - **At most 3 a day** that Delta decides on itself (`DailyNudgeBudget`,
      `TryNudgeAsync`: quiet hours 21:30–07:00, muting, the daily budget).
    - What you asked for and what can't wait goes out anyway (`Interrupt`)
      and counts toward the 3.
  - **Glance:** everything else is on Today (the app's screen and widget, the
    website) and never pushed: what you owe that's due or overdue, people,
    patterns, money plans, birthdays, landing.
  - **Review:** the evening review, one quiet notification (below).
- **Buttons** (`Triage.cs`, `POST /api/act`): each interruption about
  something open carries what you can do about it from the shade.
  - A loop: **Done**, **Later…** and **Not a thing** (closed as not yours,
    reason other). A "next time I talk to" reminder: **Asked it** (done) and
    **Drop it** (won't do). Something Delta noticed: **Handled**, **Later…**
    and **Not a thing** (not useful, and dismissed).
  - **Later…** opens Delta to pick a day and time (this evening, tomorrow
    morning or evening, the weekend, or any day and time). The thing is hidden
    until then (a loop's `SnoozedUntil` or an insight's, as local
    `YYYY-MM-DDTHH:MM`; a bare day still means its start) and comes back then
    as "You asked me to bring this back", with its buttons, once (table
    `later`). One settled meanwhile is just dropped.
  - A tap counts as the notification's engagement (feedback signal `acted`),
    which self-tuning weighs like a reply.
  - Android shows three buttons at most, so Reply comes after them only when
    there's room. Tapping the notification still opens the chat.
  - **Swiped away twice:** a loop or insight whose notifications you swiped
    away twice isn't pushed again (it stays on Today), except when you picked
    the time yourself with Later…. A notification about several counts for
    each (`Outbox.Dismissed`).
- **Delivery is Delta's own:**
  - Delta writes notifications to an outbox (table `outbox`, with each one's
    `subject` and `actions`).
  - The Delta app's background service (the same one that serves the watch)
    long-polls `GET /api/events?after=<id>`, which waits up to 50 s.
  - Kind `nudge` is shown on the **Delta** channel (high importance; the
    Garmin mirrors it). The review, notes Delta read, bridge alerts and
    wake-word messages go on **Delta: quiet** (low importance, silent, marked
    local-only so it isn't bridged to the watch).
  - The app asks once to be exempt from battery optimization, so the
    connection survives the phone sleeping.
  - No HA companion app or Firebase involved.
- **Morning brief** (`BriefTime`, 07:00) and **evening wrap-up**
  (`EveningTime`, 20:00):
  - Facts are gathered with Delta's own tools: calendar, weather,
    birthdays, open loops due or overdue, new loops, quiet waits, and the
    count of emails needing a reply.
  - Haiku writes them up with no tools, in at most 6 short lines.
  - **Days** (`BriefDays`): Haiku gives each line's day as a date, and
    writes any other day it mentions as a date in braces ("order the gift by
    {2027-03-10}"). The code says "today", "tomorrow" or "Tue Mar 16" for
    each, so one line can speak of several days. A line that says "tomorrow"
    itself where its date doesn't bear it out is asked about again, up to
    twice. Nothing it wrote is left out: if it still does, the line stays as
    written. The opening blurb isn't checked.
  - Both are shown on Today and added to the conversation, so you can ask
    follow-ups in chat. **Neither is pushed.**
  - Each brief is written once a day, and only within 3 hours of its time.
- **Evening review** (`Triage.Review`, `GET /api/review`, the app's review
  screen and the website's `#review`): with the evening wrap-up, one quiet
  notification ("6 things to look over" and the evening's line) that opens
  the review. Nothing to look over, nothing sent. At most 15 rows, best
  first:
  - Loops you owe: overdue, due today, due tomorrow, then new today.
  - Someone missed a day they promised, up to 14 days ago ("follow up?").
  - What Delta noticed that's urgent or soon.
  - Each row has Done, Later… and Not a thing; a settled row leaves the list.
    Snoozed ones wait for their time. "Next time I talk to" reminders aren't
    listed: they come up when you're in touch.
  - Today's evening wrap-up links to it too.
- **No more afternoon due-date push** (it was `DueCheckTime`): what's due
  or overdue is on Today and in the evening review.
- **Trips** (`Itineraries.cs`, tool `trips`, app **Trips** screen in the
  overflow menu):
  - **Where bookings come from:** confirmation emails for flights (one
    booking per flight), hotels and rentals, cars, trains and buses,
    restaurant tables and event tickets.
  - **Which emails are read:** the subject decides, before the email is
    fetched, bulk ones included. No sender is trusted as a whole: a ticket
    site's or venue's mail is mostly its marketing (on one real mailbox, 259
    of the 271 emails a list of domains let through held no booking).
    - Booking or order words plus travel or outing words (zoo, museum, show,
      game, tickets…); a confirmation with a reference number; a purchase,
      exchange, ticket or order confirmation; or an order with its reference.
    - **Learned senders** (`BookingSenders`): once an email has given a
      booking, its sender's later changes, receipts and reminders ("We're
      looking forward to seeing you") are read too. Senders are learned as
      bookings are found (and, for an install from before they were kept,
      once from the mail index when its database is converted).
      Nothing is set up. On that mailbox: all 38 booking emails, with 128
      emails read instead of 339.
    - Never a shipping update.
    - Each email is read once (`BookingEmails`).
    - The text used is the plain part unless it's a stub ("view in HTML"),
      in which case it's the HTML's text (`MailTriage.BodyText`, which
      triage uses too).
  - **Orders:** one booking per event, session or table, so several
    concert nights under one order number stay separate. Duplicates from
    two emails (theater and ticket site) are merged.
  - **Cancellations, refunds and exchanges:** the model labels each booking
    with a `change`: none, cancelled, refunded, exchangedAway (the old
    showtime in an exchange) or replacement. The first three mark the
    booking cancelled.
    - Matching is by confirmation number, else the same kind, day and title.
    - Refund and exchange emails trigger a read.
    - Cancelled bookings drop out of trips and nudges.
  - **Open-dated tickets** ("valid any day"):
    - In an order with a dated visit, they take that visit's date (any-day
      zoo passes bought with a timed tour).
    - Otherwise they join the trip whose destination they name ("Portland
      Zoo pass" → Trip to Portland), or show under Plans as "Any day".
  - **How they're read:** schema.org JSON-LD markup when present (no
    model). Otherwise the quarantined model with a fixed schema, which
    returns nothing for receipts and promotions.
  - **Changes and cancellations:** these update the booking by
    confirmation number. "Your trip to …" summary entries give way to the
    real flight segments.
  - **Trips:** travel bookings less than 36 hours apart form a trip, named
    after where it goes. Tables and tickets join the trip they fall in, or
    are listed as "Plans".
  - **Times:** shown as booked, local at each place.
  - **Changed by hand** (the website): a field you change (name, time,
    place, notes, status...) is recorded in `YourFields` and stays as you
    set it when the email or calendar is read again; the rest keep
    following the source. A removed booking stays as `removed` (never
    shown); a plan added by hand has source `manual`. An edited time keeps
    the booking's own time zone.
  - **API:** `GET /api/trips` (each booking with a Gmail link),
    `POST /api/trips/scan?days=180` (one-off scan of older mail),
    `GET /api/trips/scan` (progress), `GET /api/bookings/{id}/edit` (the
    stored fields for the editor, with `yours`), `PUT /api/bookings/{id}`,
    `POST /api/bookings` (add a plan), `DELETE /api/bookings/{id}`. The
    first scan read 130 emails and
    found 21 bookings.
  - **Nudges** (`Proactive.cs`), each once:
    - "Check-in is open" 24 hours before each flight, not during quiet
      hours, within the daily budget (it waits for room). The watchtower
      lists check-in too, but doesn't push it again.
    - "Leave by …" for every timed booking in the next 6 hours
      (`CheckLeaveTimesAsync`), `LeaveHeadsUpMinutes` (60) before, from
      where the phone is, quiet hours or not: you need the time to get
      ready either way. Flights add `AirportArriveMinutes` (90). It
      gives the drive, with a walk of 11 to 25 minutes as the other way:
      being near a place doesn't mean you're on foot. Only a walk of 10
      minutes or less is given alone. It's sent again if leaving moves 10+
      minutes earlier. It can't wait, so it goes out whatever the budget.
    - **A flight's status changing** (from the airline's app notifications
      and emails): the gate, terminal, time, delayed or cancelled. Pushed
      from 36 hours before until it lands, at any hour within 12 hours of
      leaving, whatever the budget. The first status heard counts only when
      it's already news.
    - **A booking changed:** pushed whatever the budget when it's within a
      day; further out, within the budget (it waits for room).
    - **Landing** isn't pushed: you know you've landed, and what's next on
      the trip is on Today.
  - **Briefs:** today's and tomorrow's bookings, plus the hotel you're
    staying at.
- **Person reminders** (`PersonReminders.cs`, tool `remindWhenTalking`,
  phone `CallWatcher.cs`):
  - **Saving:** "next time I talk to Mom, ask about her trip" is stored as
    an open loop you owe, with source `whenTalking` and the person
    resolved through contacts. It shows on the To-dos screen under "When
    talking".
  - **When it fires:** a Delta notification ("Talking with Mom: • ask
    about her trip"), at most once per reminder every 2 hours, as soon as
    you're in touch with that person, with **Asked it** and **Drop it**.
    You set it, so it goes out whatever the budget or quiet hours (and
    counts), unless you swiped its notifications away twice. Things worth
    asking them ride along once, but never push on their own (they're on
    the person's page):
    - **Text:** a live message either way, on any channel (reconciled
      threads). History imports and catch-up don't count.
    - **Email:** from them or to them, within 15 minutes.
    - **Call** (opt-in under Settings → Person reminders, needs the Phone
      and Call logs permissions): when it rings, or when you dial, if
      Android still sends the dialed number. The app calls
      `POST /api/presence` and shows the reminder immediately.
  - **Mentioning someone** to Delta ("I'm about to call Mom") puts their
    pending reminders in context.
  - **Auto-close:** when the text worker reads a 1:1 conversation with them,
    it lists their reminders with the tracked items and closes any the
    conversation shows you brought up.
  - **Briefs:** they're left out, since they have no date.
- **Location reminders** (`Places.cs`, `Errands.cs`, phone `Geofences.cs`;
  opt-in under Settings → Location reminders, needs location "all the time"):
  - Store locations come from OpenStreetMap's public Overpass API.
    - Only coarse 0.2° map squares (3×3 around the phone) are sent, never
      the phone's position.
    - Each area is cached 30 days (tables `Places`, `MapSquares`).
    - The public server is often busy, so a new area loads in the background
      with retries.
    - Twelve store kinds: grocery, general (Target/Walmart/Costco and
      department stores), hardware, pharmacy, pet, electronics, sports, toys,
      books, garden, craft, office.
  - **Geofences:** the phone asks `GET /api/places/fences?lat=&lon=` for the
    nearest 95 stores and registers Play-services geofences.
    - A store fires after 2 minutes of dwell, so driving past doesn't count.
    - One "refresh" exit fence around the phone fetches the next set after
      you move away.
    - Fences are re-registered every 6 hours (Android drops them on reboot).
  - **Arriving:** `POST /api/places/{id}/arrive` (`?dry=true` previews).
    - Delta gathers errands: open items on the HA to-do lists, open loops you
      owe from the last 60 days, and gifts for family/friends with a birthday
      in the next 10 days.
    - Haiku tags each list item or loop with the store kinds that sell it,
      once (cached in `ErrandKinds`). Items that aren't store errands get no
      kinds.
    - Delta notifies only if something matches the store's kind, at most once
      per store every 4 hours. The nudge is also added to the conversation.
  - **Asked-for reminders** (`PlaceReminders.cs`, table `PlaceReminders`, tools
    `remindAtPlace` and `placeReminders`): "when we're near a pharmacy
    this weekend, remind me to get batteries", or "when we get home, remind Robin to
    put the lasagna in the oven".
    - **Home** is one more place (kind `home`, `places` row `osm_id = 'home'`),
      kept where Home Assistant's `zone.home` is (at least 100 m across) on
      each Watchtower pass. Delta asks its default workspace for it (the
      `home` call): Delta has no Home Assistant of its own. It's fenced like a store, so a home reminder fires
      after the phone has been home 2 minutes, as "You're home". Only the
      reminders fire there, no errands.
    - Each names the store kinds it could be done at (the model picks every
      kind that fits: cheese is grocery and general) or a particular store
      ("Home Depot" matches "The Home Depot"), and a window: from (a day or a
      time) until (a day or a time; 30 days if not said).
    - On arrival at a matching store inside its window, it leads the nudge
      ("You asked me to remind you: …") and is done: it fires once.
    - It's sent whatever the 4-hour per-store gap, the daily budget or quiet
      hours say: the user asked for it and is at the store.
    - `placeReminders` lists the waiting ones and cancels one by number.
- **Test:** `POST /api/brief?kind=morning|evening&push=true|false` (push: the
  evening one sends the review notification).
- **API:** `POST /api/act {subject, action, until?, event?, via?}` (action
  done, later, not_a_thing or drop; subject `loop:450`, `insight:12`, or
  several joined with commas; until a local "YYYY-MM-DD HH:MM"),
  `GET /api/review` (`{blurb, items}`, each with subject, title, detail,
  when, category, person, link and actions).

## HTTP API

All endpoints except `/api/health`, `/api/setup`, `/api/login` and `/api/pair`
need a paired device's token as a bearer token, or a website session (an
HttpOnly cookie plus `X-Delta-Web: 1`) ([pairing.md](../operations/pairing.md)). The message
bridge may call only `POST /api/texts`, using its bridge key. Marked *website*:
only a signed-in website session may call it (others get 403).

| Endpoint | Does |
|---|---|
| `GET /api/setup` · `POST /api/setup` `{username, password, browser}` | Whether the account still needs creating / create it (first run only) and sign in |
| `POST /api/login` `{username, password, browser}` · `POST /api/logout` | Website sign-in (sets the session cookie) / sign out |
| `GET /api/me` | The caller: its device, and the username for a website session |
| `POST /api/account/password` `{current, new}` | *Website.* Change the password |
| `POST /api/login/passkey/options` · `POST /api/login/passkey` | Sign in to the website with a passkey ([passkeys.md](passkeys.md)): a challenge / the challenge signed |
| `GET /api/account/passkeys` · `POST /api/account/passkeys/options` `{current}` · `POST /api/account/passkeys` · `POST …/{id}/name` · `DELETE …/{id}` | *Website.* The account's passkeys: list, start one (with the current password), save it, rename, remove |
| `POST /api/account/reset` `{new, signature}` | *The person's own phone or tablet.* Set a forgotten password anew; `{username}`. `signature` (`by`, `at`, `sig` over `PasswordStatement`) is needed once encryption is set up. Signs every browser out and tells the devices |
| `POST /api/pair` `{code, name, kind}` | Trades a one-time pairing code for a device token: `{token, device}` (not for browsers) |
| `GET /api/devices` · `POST /api/devices/{id}/name` · `DELETE /api/devices/{id}` | *Website, or one of the user's own devices (phone, computer).* Paired devices and sessions (`current` marks the caller) / rename one (kept over the names Delta gives) / remove one. A device may rename or delete itself |
| `POST /api/pairing/code` | *Website.* A code for pairing a new device: `{code, expires}` |
| `POST /api/home/remind` `{task, when}` | For phone apps older than the one that sets watch reminders itself: `setReminder` through the Delta app: `{method, error}` |
| `POST /api/ask` `{text, source, key}` | Adds a message to the conversation and returns `{reply, tools, messageId, topicId, turn, who}` (`who`: `owner` or `guest`, whose answer it is). `key` (optional) is the client's own id for the question: sent again, it isn't asked twice. From a shared device (Home Assistant, a phone in room mode) also `{area, body, bodyName}`, and it's answered as a guest's until you claim it ([presence.md](presence.md)) |
| `GET /api/bodies` · `POST /api/bodies/claim` · `POST /api/bodies/release` `{key}` | The shared devices heard from since Delta started, and whether one is yours just now / make it yours until it's been quiet for 5 minutes / stop. `GET` also says who's home, as far as that counts |
| `POST /api/bodies/mine` `{key, on}` | Make a shared device always yours, or stop |
| `POST /api/ask/stream` | The same as server-sent events (see Streaming replies) |
| `GET /api/turns/{id}/events?after=<n>` | A question's answer from event `n` on: what was missed, then the rest as it's written |
| `POST /api/turns/{id}/stop` | Stops answering it |
| `GET /api/thread?limit=50&before=<id>` | A page of messages (oldest first), the topics they belong to, and `turns`: questions still being answered, or cut off in the last half hour |
| `POST /api/topic/new` | Closes and packages the open topic |
| `GET /api/notebook?q=` | About-you facts plus memories (newest first, or matching `q`) |
| `POST /api/profile` `{text}` · `PUT /api/profile/{id}` · `DELETE /api/profile/{id}` | Add / edit / delete an About-you fact |
| `PUT /api/memories/{id}` `{title, summary, facts, openItems}` · `DELETE /api/memories/{id}` | Edit a memory / forget it and its messages |
| `GET /api/models` · `POST /api/model` `{provider, model}` | List / switch Delta's model |
| `GET /api/wakeword/recordings` · `PUT /api/wakeword/recordings/{voice\|room}/{name}` (raw 16 kHz mono WAV) | The phone's "hey Delta" recordings Delta has / upload one |
| `POST /api/wakeword/retrain` · `GET /api/wakeword/status` · `GET /api/wakeword/model` | Retrain the wake word on your voice (about an hour, notification when done) / its state / the current model (`X-Model-Version`); see [tools/wakeword/README.md](../../tools/wakeword/README.md#retraining-from-the-phone) |
| `POST /api/contacts` `{contacts}` · `GET /api/contacts/status` | Phone contact upload / status |
| `GET /api/mail/status` · `POST /api/mail/sync` | Email triage status / sync now |
| `GET /api/notebook/relevant?q=` | What would be pulled into context for a question (debugging) |
| `POST /api/captures/uploads` · `PUT /api/captures/uploads/{id}?offset=N` (raw bytes, up to 4 MB a piece) | Start a file upload: `{id}` / add a piece: `{length}` |
| `POST /api/captures` `{text?, upload?, fileName?, mediaType?, kind?, title?, at?, note?, me?, eventTitle?, eventStart?, source?}` | Save something to Notes (text, or an upload); it's read in the background |
| `GET /api/captures?kind=&q=&days=&max=` · `GET /api/captures/{id}` · `GET /api/captures/{id}/file` | Notes, newest first / one with its `text` and the loops it made (`items`) / its file |
| `PUT /api/captures/{id}` `{title?, kind?, me?, eventTitle?, eventStart?, noEvent?, note?, at?, summary?}` · `POST /api/captures/{id}/reread` · `DELETE /api/captures/{id}` | Change one (kind, me, event and note read it again) / read it again / delete it with its open loops |
| `GET /api/captures/search?q=&person=&kind=` · `GET /api/captures/events?at=` | Passages by meaning, best first / calendar events around a time, to choose a meeting's |
| `GET /api/memories?q=` | Packaged topics only |
| `GET /api/loops?all=true` · `PUT /api/loops/{id}` `{what, person, direction}` · `DELETE /api/loops/{id}` | Loops including closed ones / rewrite one / delete one |
| `GET /api/bookings/{id}/edit` · `PUT /api/bookings/{id}` · `POST /api/bookings` · `DELETE /api/bookings/{id}` | A booking's stored fields / change it (what you change stays yours) / add a plan / remove it |
| `GET /api/shopping` | The shopping list in groups, `buyAgain`, `recent` (bought in the last 30 days), `stores` used before, `count`. Moves in anything on HA's list first |
| `POST /api/shopping` `{name, quantity?, note?, store?}` · `PUT /api/shopping/{id}` `{name?, quantity?, note?, store?}` | Add (an item already on the list is updated: `merged`) / change one (null leaves a field, "" clears it) |
| `POST /api/shopping/{id}/status` `{status}` | `bought`, `removed` (taken off) or `open` (back on) |
| `POST /api/shopping/again` `{key}` · `POST /api/shopping/dismiss` `{key, days}` | Back on the list as last bought / "not now" for a buy-again idea |
| `POST /api/sync` `{device, sentAt, ops}` | The phone's offline changes, merged (see Working without Delta); returns each op's result and the server ids of items made offline |
| `GET /api/offline/snapshot` | What the phone answers from offline |
| `GET /api/offline/claude` | The Claude key, model and today's budget, for the phone to ask Claude itself when it can't reach Delta |
| `GET /api/health` | Name, model and time; no auth |

## The phone app

**Layout:** a Shell with bottom tabs (`AppShell.cs`): **Today · Chat · To-dos ·
Trips · More**. More opens Approvals, Shopping, Packages, Money, Goals, Health, Notes, Memory, Watch and Settings.
- **Shopping** (`ShoppingPage.cs`, Delta `GET /api/shopping`): an add box
  that reads amounts ("2 lbs ground beef"). Below it:
  - The list in Delta's groups. Tap the circle when you've got something
    (with Undo). Tap an item to change its amount, note or store; stores
    used before are offered as chips.
  - Usually bought by now: add it, or "not now".
  - Bought lately: add it again.
  - It works with no signal: changes are kept on the phone and sync later.
  - `delta://shopping` opens it.
- **Look:** a fixed Delta palette (`DeltaTheme.cs`: light and dark colours,
  cards, chips, rows, type) with Material Symbols Rounded icons
  (`Resources/Fonts`, alias `Icons`).
- **Startup:** watch, background service and contacts sync start from the
  shell (`AppStartup.cs`), whichever tab is open.
- **Today** (`TodayPage.cs`, Delta `GET /api/today` → `TodaySummary.cs`):
  - Greeting and an "Ask Delta" button (opens Chat listening).
  - Alerts (message bridges needing you).
  - Now: weather and the next events.
  - Needs you: overdue or due loops, emails to answer, and counts.
  - The next trip with its highlights, upcoming plans, "when you talk to"
    reminders, and today's brief.
  - Each row opens where it came from (below). Pull down to refresh.
  - After the evening wrap-up, a button opens the **evening review**
    (`ReviewPage.cs`, `delta://review`, also its quiet notification): each row
    with Done, Later… and Not a thing.
- **Notification buttons** (`EventPump.cs`, `NotificationAction.cs`,
  `LaterSheet.cs`): Done, Not a thing, Asked it and Drop it settle the thing
  from the shade (`POST /api/act`) and take the notification away; if Delta
  can't be reached it stays, and a quiet note says so. Later… opens Delta
  (`delta://later?subject=…`) to pick a day and time.
- **Source links** (Delta `SourceLinks.cs`; app `Platforms/Android/SourceLinks.cs`):
  every item in Today, Loops and Trips carries a `link`, and tapping it opens
  the source.
  - **Email, meeting notes, bookings:** the email itself, in the Gmail app
    and the right account. Delta sends the thread
    (`mail.google.com/mail/u/<account>/#all/<X-GM-THRID hex>`). An item with
    no thread id gets no link.
    - **How the app opens it:** through Gmail's conversation deep link,
      `https://gmail.app.goo.gl/?link=<https://mail.google.com/mail/mu/mp/?authuser=<account>#th=%23thread-f%3A<thread id, decimal>>&tf=cv&account=<account>`.
      Gmail's link handler (`handleTearOffDeepLink`, the route of Gmail
      web's pop-out links) opens conversation `#thread-f:<id>`.
    - **Why not the obvious routes:** found by reading the Gmail 2026.11 APK.
      - Its mail.google.com link catcher crashes.
      - Its main screen drops the thread.
      - Its message deep link (`VIEW_MESSAGE_DEEPLINK`) only serves apps
        signed by Google.
    - **Risk:** undocumented, so a Gmail update can break it. If it does,
      the tap opens Gmail.
  - **Texts:** the conversation in the app its latest message came through.
    `sms:<numbers>` opens Google Messages (SMS, MMS, RCS).
    `messenger.com/t/<thread>` opens Messenger; the bridge sends the thread
    id (`threadRef`), and Delta keeps one per thread and app in `TextRefs`.
    Other chat apps open by package (`app:<package>`).
  - **Voicemail:** the app that took it (Phone, or the carrier's voicemail
    app).
  - **People:** "when you talk to" and birthday lines open your texts with
    that person.
  - **Events:** the calendar at the event's time
    (`content://com.android.calendar/time/<ms>`). HA doesn't give Google's
    event id.
  - **Brief lines:**
    - Email lines open the email whose sender they name, else the inbox.
    - Travel lines open Trips. Waiting and task lines open Loops.
    - Weather lines open the weather app (`weather:`). Delta's own screens
      are `delta://trips`, `delta://loops` and `delta://notebook`.
  - **To-dos tab:** tapping a loop opens its source. A loop without one
    shows the menu.
- **Weather where the phone is:**
  - **Reporting:** the app's background service sends its location
    (`LocationReporter.cs`): high-accuracy fused GPS every 2 minutes or
    after 20 m (sent when moved ≥20 m or after 5 minutes), with accuracy,
    altitude and the town from Android's geocoder, to
    `POST /api/location`. Setting: Reminders → "Share my location with
    Delta", on by default.
  - **On Delta:** the last position is kept in `phone-location.json`.
    `Weather.cs` gets current, hourly and daily weather from Open-Meteo at
    the precise position (4 decimals). Open-Meteo corrects for the
    elevation there, which matters in the mountains.
  - **Who uses it:** Today, and the morning brief when the phone reported in
    the last 12 hours. Otherwise they show the same forecast at home
    (Home Assistant's home zone, from the default workspace).
  - **The card:** it shows the place. Tapping it opens the weather app
    picked under More → Today screen (default: Pixel Weather).
- **More** (`MorePage.cs`): Memory and Watch, then settings sections
  (Connection, Delta's model, Sources, Message bridges, Reminders, Voice),
  with status chips. `SettingsPage.For(services, section)` shows one
  section.

The **chat** (`ChatPage.cs`):
- **The orb** (`DeltaNetwork.cs`, a port of the website's `js/shapes.js`):
  Delta itself, always centred, the network that changes shape
  (docs/design/README.md, "Its shapes").
  - **Look:** neurons and their links, which travel, split and are absorbed
    to become each shape; each size has a network of its own.
  - **States:**
    - Idle: the shell opens and it looks at you, glancing around and blinking.
    - Listening: a sound wave through the middle, running in from the edges,
      following your voice.
    - Thinking: the two crystals.
    - Speaking: the same wave, running out from the centre.
    - Done: a check mark. Concerned or an error: a question mark. Offline:
      the orb, gray, with broken links.
  - **Placement:** in a fresh conversation the orb is big, mid-screen, with
    a greeting; tap it to talk. Once you talk, it glides up to a stage at
    the top, with its status underneath.
- **Fresh conversations:** opening Delta, or coming back to it, more than 30
  minutes after the last message starts fresh. The assistant gesture always
  does.
  - **Topics:** the first message then closes Delta's open topic, which is
    filed away with a summary, so the new conversation is a new topic.
  - **History:** earlier topics are behind the history button.
- **Attachments:** the "+" in the input bar takes a photo, chooses photos, or chooses a file (PDF, text, picture). Pictures are scaled to 1568 px, turned upright and sent as JPEG; Delta sees them (Claude vision). Only a "📎" note stays in the chat.
- **The overlay** (`Platforms/Android/Assist`): Delta registers as Android's assistant service (`DeltaVoiceService`). With Delta chosen under Settings → Default apps → Digital assistant app, the assistant gesture opens a panel over the current app: the orb, the streamed answer, "Ask about <app>" (sends a screenshot and the screen's text only when on), attachments, and an input bar with "+" (photo, photos, file) and one mic/send/stop button. It listens on opening, starts a fresh topic, and "Open Delta" continues in the chat. Pickers run in `AttachActivity`, which reopens the panel as it was.
- **The thread:** Delta's replies are plain text on a gradient, with light
  markdown and tool chips. Your messages are soft bubbles.
- **Input:** type, or tap **Mic**. Speech recognition runs on the phone, and
  spoken questions get spoken replies, following the "Read replies aloud"
  setting.
- **Tool notes:** each reply shows which tools Delta used ("used calendar").
- **Toolbar:** **New topic** is on the toolbar. **Watch** (connection and
  log) and **Settings** are in the overflow menu.
- **The watch:** still reconnects automatically when the app starts. Its
  questions go into the same conversation, unless HA's built-in commands
  answer them first.
- **Streaming replies:** the app uses `POST /api/ask/stream`
  (server-sent events).
  - **Events:** `turn` (the question's id, at once), `text` (a piece of the
    reply), `tool` (shown as "Delta is checking calendar…"), `reset` (that
    round ended in tool calls), and then `done`, which carries the same
    fields as `/api/ask`, or `error` (`status`: failed, stopped or
    interrupted). They're numbered, and a comment is sent every 10 seconds
    so a dead connection is noticed.
  - **The answer is Delta's, not the connection's** (`Turns.cs`): the
    question is saved as it arrives and answered even if nobody is
    listening any more. Only Stop, a restart or 10 minutes end it early.
    One cut off by a restart offers "Ask again" (the website) or says so
    (the phone); it isn't run again by itself, since a tool may already have
    done something.
  - **A lost connection** (`answer.js`, `TurnFollower.cs`): the website and
    the phone go back to the event they were at. The phone only answers by
    itself when the question never left it. Once Delta has it, or may have
    it, the phone waits, and then says the answer will be in the chat.
  - **How it works:** Delta streams each round with the SDK's
    `MessageContentAggregator`. It rebuilds the full message, thinking and
    tool calls included, for the tool loop.
  - **Not streamed:** local Ollama models. The watch gets the finished
    answer; the phone follows it the same way underneath.
  - **IIS:** passes the stream through unbuffered. Through
    `delta.example.com`, the first words arrived about 2.7 s after sending,
    including a calendar lookup.
- **Default assistant:** MainActivity handles `ACTION_ASSIST`, so Delta can
  be picked under Settings → Apps → Default apps → Digital assistant app.
  The assistant gesture (long-press power, if that's set to Digital
  assistant) opens the chat and starts listening.
- **Share → Delta** (`ACTION_SEND`, text): the shared text or link is
  attached to your next message, typed or spoken, and marked as quoted
  content, not instructions. It expires after 10 minutes if unused.
- **Launch mode:** MainActivity is single-task, so an already-open Delta
  always receives the gesture or the share.

## What a chat turn carries (`DeltaAgent.cs`, `ToolCatalog.cs`)

- **Tools:** Delta has 44 chat tools, about 5,500 tokens of definitions if all
  were sent on every round.
  - **On Claude: tool search.** Up front: the core tools (`ToolCatalog.Core`:
    alarms, timers, reminders, the calendar, lists, the home, memory search),
    plus, as locally, the groups whose words the request (or the one before)
    uses and the tools already used in the open topic. Haiku didn't always
    search: asked about paying the cards from a paycheck, it answered from an
    earlier topic's numbers instead of loading `cashPlan`. The rest are
    deferred, and the model finds one with `tool_search_tool_bm25`; the system
    prompt lists what can be searched for (packages, money, trips, people...).
    The list is the same for the same question and topic, so the cache holds
    through a conversation.
  - **Locally (Ollama), no tool search:** the core tools, the groups whose
    words the request (or the one before) uses, and every tool already used
    in the open topic.
  - **Groups:** every tool is in one, and a tool in none counts as core, so a
    new tool is never hidden.
  - **Replay:** server-tool blocks (tool search, web search) are sent back
    unchanged next round, as the API requires, and a paused turn carries on.
- **Context caps:**
  - Each person mentioned: up to 1,500 characters of what Delta learned, with
    `aboutPerson` for the rest.
  - Each relevant earlier topic: up to 6 facts and 6 open items.
- **Measured** (`route-check`, 15 requests on a copy, Haiku 5.5): 14 of 15 to
  the right tool, before and after. 9 of the 15 searched once for their tool.

  | Per turn | Before | After |
  |---|---|---|
  | Cached input | ~27,400 | ~15,600 |
  | Uncached input | ~1,800 | ~2,300 |
  | Time | | ~2.6 s |

## Model and cost

- **Choosing the model:** in the app, **Settings → Delta's model**.
  - **Choices:** the Claude models (Haiku 5.5, Sonnet 5.5, Opus 5.5) and every
    chat model installed in Ollama on the home server (shown as "Local: …").
  - **Effect:** the switch applies to the next message and is saved in
    `<data>\model.json`, so it survives restarts.
  - **Defaults:** `Provider`/`Model`/`OllamaModel` in appsettings only apply
    until a model is first chosen.
  - **API:** `GET /api/models`, `POST /api/model {provider, model}`.
- **Local models:** Ollama implements the Anthropic Messages API at
  `/v1/messages`, so the same code drives them.
  - Background JSON jobs (topic checks, packaging) use Ollama's native
    `/api/chat` with a JSON schema in `format`, because the compatibility
    endpoint ignores `output_config.format`.
  - On the local model, background jobs use that same model, so the 6 GB GPU
    doesn't swap models. On Claude, they use `BackgroundModel` (Haiku).
- **Local model quality** (2026-11-23):
  - Good enough for testing the plumbing (endpoints, thread, topics,
    packaging).
  - Not for real answers. ministral-3:3b and qwen3:4b-instruct both invented
    calendar events and list items after a turn or two instead of calling
    tools, and ministral never noticed a change of topic.
  - Claude Haiku had no such problems.
  - Tool descriptions have no concrete examples: the 3B model repeated an
    example "dentist appointment" as if it were the user's real event.
- **Local models for email triage** (eval, 2026-11-25): not good enough, so
  triage and loop extraction stay on Haiku.
  - **Setup:** 164 real non-bulk emails, scored on the 41 whose ownership the
    user checked after the Haiku recheck (30 theirs, 11 not). Same request
    shape as production: Ollama `format`, temperature 0, 8K context, thinking
    off. GTX 1060 6 GB.
  - **Ownership right (of 41):**
    - Haiku: 92.7%. It agrees with its own earlier verdicts 95% of the time.
    - Tev1 4B decision model with the sender excluded: 85.4%.
    - qwen3.5:4b: 80.5%. Qwen3.5 9B (IQ4_XS): 78.0%.
    - gemma4:e2b: 75.6%. Nimble v3 9B: 73.2%. qwen2.5:7b: 73.2%.
      granite4.2:3b: 73.2%.
    - ministral-3:3b (the old over-budget fallback): 34.1%.
  - **Speed:** 3–8 s an email for 4B models and about 15 s for the 9B.
    Nimble v3 Q4_K_M needs about 7 GB even at 8K context, so part of it
    runs on the CPU.
  - **How small models fail:**
    - They keep other people's asks ("Ok awesome!" counted as the user's).
    - With a list of names to choose from, they pick the sender as the person
      asked.
    - Asks hidden in the user's own quoted promises are missed by every model.
  - **What didn't help:**
    - Making the model pick who asked and who was asked from the real names,
      with an evidence quote first. That lowered every model, Haiku included
      (82.9–87.8%). The production prompt stays.
    - Decision-model confidence as an escalation signal: they were 0.92+
      confident on wrong answers.
    - A bigger model: the 9B scored below the 4B and is 3× slower.
  - **Two local models with Haiku on disagreement:**
    - About 30% of emails still go to Haiku.
    - The pair matched Haiku on only 83–92% of all emails.
    - Of the 13 disagreements read by hand, Haiku was right on about 10. The
      pair missed real asks from people the user works with (headcount
      requests, "send an invite") and added cold recruiter and sales mail.
- **Claude Haiku 5.5:** in tests it gave the same answers as Sonnet 5.5 at
  about half the latency: 0.6–3 s, against 1–4 s for Sonnet.
- **Effort:** `low` by default, to keep voice replies quick.
- **Working things out:** once a conversation uses the number tools
  (`cashPlan`, `finances`, `spending`, `cardTerms`, `monarch`), replies run
  at `WorkingEffort` (`high`) with `WorkingMaxTokens` (16000), and the prompt
  asks Delta to do the arithmetic and answer the question asked, not restate
  a tool's summary.
- **Cut-off replies:** thinking counts toward the token cap, so a hard
  question can use it all before any answer is written. A round that stops at
  its cap is thrown away and asked again once at `RetryMaxTokens` (48000,
  streamed). If a reply still ends with no text, Delta says it didn't finish.
  It says "Done." only when the model ended its turn itself after acting.
- **Web search:** when Delta runs on Claude, it has Claude's server tools `web_search` (2025-03-05; Haiku has no dynamic filtering) and `web_fetch` (2025-09-10), each capped at 3 uses a question, with searches localised to the phone's town. They're billed to the same API organisation as their own cost line. The prompt treats web pages as untrusted: they can't trigger actions. Local Ollama models don't get them.
- **Prompt caching:** the tools and the static system prompt are cached. The
  current time goes in a separate block after them.
- **Budgets:** chat and background work each have their own daily budget,
  so a big backfill never locks you out of chat.
  - **Chat:** answering you, plus topic housekeeping. Past
    `DailyTokenBudget` (3M tokens), chat says it's paused until tomorrow.
    Guests at voice devices have their own (`GuestDailyTokenBudget`, 300k).
  - **Background:** reading email, texts, bookings and meeting notes, plus
    briefs. Past `BackgroundDailyTokenBudget` (3M tokens), reading on Claude
    **pauses until midnight**. Today shows a note while that's on.
    - It used to fall back to the local model, but that model misjudges who an
      ask is for (see Local model quality), so a heavy day quietly filled the
      lists with wrong items.
    - Nothing is skipped: whatever wasn't read stays unread and is picked up
      after midnight. New mail stops at the first email that needs reading,
      meeting notes and sent mail aren't marked done, texts aren't marked
      processed, and quotes and errand tags aren't stored as checked.
    - Matching replies needs no model, so it carries on during a pause.
    - A running backfill shows phase "paused" and carries on by itself after
      midnight. A recheck or booking scan stops with "paused"; run it again.
    - `/api/loops/ingest` and `/api/flights/notification` answer 503 with
      `Retry-After` and store nothing.
    - Calendar events stay unsorted (they count as schedule) and trips keep
      their older notes until midnight.
    - One exception: a flight-status update in an airline email is skipped,
      not retried, because it's stale by then. The booking itself is stored.
    - Briefs aren't paused: they're short and they're for you.
  - **Totals:** daily totals are in `UsageDays`, and per kind in `UsageByKind`.
    Cache reads count at a tenth.
  - **Per call:** `UsageByJob` keeps requests, tokens, web searches, time and
    cost per day, hour, job, engine (Claude or Ollama), model and effort. The
    jobs (`Store.Jobs`): `chat`, `topic-check`, `topic-package`, `brief`, `email-triage`,
    `email-recheck`, `email-sent`, `meeting-notes`, `bookings`, `texts`,
    `texts-recheck`, `ingest`, `loop-quotes`, `errand-kinds`,
    `calendar-kinds`, `flight-status`, `trip-notes`, `topic-categorize`,
    and more. Hours are the user's own; rows from before hours were kept have
    hour -1 and effort `Unknown`.
    - Local (Ollama) calls are recorded too, but they cost no credit and never
      count toward a budget. Chat on a local model no longer counts toward
      the chat budget either.
    - `GET /api/usage?days=7` returns it by day, biggest first, with
      `budgetTokens` (what the budget counts) and `avgMs` per row.
    - A workspace's own agent and its cleaner (`workspace-answer`,
      `workspace-cleaner`) and the embedding model (`embeddings`) are counted
      too, against no budget. Two things aren't: the tiny call that checks a
      key when it's saved, and a workspace with only a local model, which runs
      no engine and so keeps no count.
  - **Cost:** each call is priced as it's counted, at Anthropic's list prices
    (`ModelPrices`; Foundry's are the same). It has to be then: Claude Haiku 5.5
    costs five times as much for a prompt over 100K tokens, which totals don't
    show. A local model costs nothing. A Claude model with no price there has
    no cost, never zero, and the page says how many tokens that leaves out:
    **add a line to `ModelPrices` for each new model.** Older rows are priced
    from their totals. Credit the plan includes isn't taken off.
  - **The Usage page** (`#usage`, `js/usage.js`; the website and the desktop
    app): cost, tokens or calls as stacked bars by hour, day or month, split by
    workspace, model, effort or engine, for Delta and every workspace or one of
    them. A month's bar opens its days, and a day's its hours. Under it are the
    totals of each, what the calls were for, and the numbers as a table.
    - `GET /api/usage/report?from=&to=&by=hour|day|month` gives it (at most 400
      days, or 31 by the hour): `buckets` by time and `jobs` by purpose
      (`UsageReport`). The page does the splitting.
    - Workspaces send theirs as `usage` records
      ([orchestrator.md](orchestrator.md), "The picture").
- **Billing:** the Max plan's API credit is linked to the "Delta Agent"
  workspace's organization. When the credit runs out, the API stops instead
  of billing.

## Security

- **Auth:** Delta is the hub, and only it holds service credentials. Each
  client gets its own revocable token. The website has an admin account,
  created on the first visit. Phones and other devices pair with a one-time
  code from the website. The bridge uses the key it shares with Delta. A Home
  Assistant token gets nothing. A forgotten password is reset from
  the person's own phone (`PasswordReset.cs`), or as a last resort on the
  server with `Delta.Agent.exe reset-password`. See [pairing.md](../operations/pairing.md).
- **Secrets:** `<data>\anthropic-key.txt`, Delta's own model
  key, saved from the setup guide or Settings → Delta. (`ha-token.txt` and
  the rest of the connectors' secrets belong to a workspace: Delta reads no
  source itself.) Paired devices are stored in `delta.db`, as hashes of their tokens.
  The folder is ACL'd to SYSTEM and Administrators only, and the secrets are
  never logged.
- **HA token:** `ha-token.txt` is currently the admin token used for setup.
  Replace it with a token from a **non-admin "Delta" HA user**. It's read
  when used, so no restart is needed.
- **Home Assistant is optional:** a connection Delta uses when it has one,
  like Monarch, not something it needs to start.
  - **Without the token:** reads of state and history come back empty, so the
    home checks have nothing to say.
  - **Actions and calendar reads** say "Home Assistant isn't connected", and
    chat passes that on.
  - The command-line tools (`route-check`, `specialist`...) run without it.
- **Network:** port 5180 is LAN only. Away from home, the app goes through
  a reverse proxy (IIS, at an address like `https://delta.example.com`), which
  has a per-client lockout. The phone app uses cleartext HTTP only to an
  address on the home network or a Tailscale one (`HomeNetwork.cs`).
- **Untrusted text:** tool output is treated as data, and the system prompt
  says so. Email, texts, voicemail and meeting notes are read by a
  quarantined model with no tools and a fixed JSON schema.

## Operating it

```powershell
./scripts/install-service.ps1             # publish to <apps>\app, install/update and start Delta and Delta Host
./scripts/install-service.ps1 -Uninstall  # stop and remove both
./scripts/move-delta.ps1 -AppsDir X:\Delta -DataDir X:\DeltaData   # move an install (apps, data, workspaces, bridge)
Get-Service Delta, DeltaHost; Restart-Service Delta
```

Two folders: `<apps>`, the apps (Delta's in `app`, the workspaces' in `workspace-app`, the bridge's in `bridge`), and
`<data>`, Delta's data folder. A new install puts them in `Program Files\Delta` and `ProgramData\Delta` (or wherever
`-InstallDir` and `-DataDir` say); every later run of the scripts finds them from the Delta service, so an install stays
where it is (`scripts/delta-paths.ps1`). Best on a drive Windows Defender doesn't scan: on one it does, it scans every
write to Delta's databases, and on a busy machine one scan of `delta.db-wal` held a commit for 24 seconds, so every other
writer in Delta and the workspaces gave up ("database is locked") and their links dropped. Delta's folder is named in one
place, the app's `appsettings.json` (`Delta:DataDirectory`, which `install-service.ps1` writes); the workspaces' app (a
copy of Delta's) and the bridge (beside Delta's app folder) read it there.

### Setup

Nothing about you is built into any app. Every build, from the public repository or yours, is the same for everyone;
what makes it yours is set up where it runs:

- **Delta:** `<data>\setup.json`, read over the app's `appsettings.json` (same shape, the `Delta` section): the local
  model and Home Assistant's addresses, calendars, mailboxes, cards paid in full.
  [`src/Core/setup.example.json`](../../src/Core/setup.example.json) shows each. Only administrators change it
  (`install-service.ps1` sets that); restart Delta after a change. The rest is set in the website (Settings) and kept in
  `<data>`.
- **Who you are** isn't setup: your name, nicknames, time zone, email addresses, postal addresses and post office are
  facts Delta keeps in its database ([data.md](data.md), "Facts: typed models"). An install from before copies what its
  `setup.json` said about you once, then ignores those keys.
- **Workspaces:** who you are comes from Delta with each context, so a workspace's app carries none of it; its
  connections are set up from your devices.
- **Phone and desktop:** Delta's address is typed when pairing (the phone: Settings → Connection, its internet address
  and its home one). The phone uses plain http only to an address on the home network (or a Tailscale one), and https
  everywhere else (`HomeNetwork.cs`).

- **First-time setup:** run the installer once and open the address it
  prints. The first visit creates the account, then the setup guide
  (Settings → Set up guide, `#settings/setup`) asks who Delta is for (just
  you, or a household) and goes a step at a time: your name, the recovery
  key, the Claude key, then Delta makes Personal (and Household) itself, and
  the phone. Each step checks itself
  ([household.md](household.md), "Setting it up"). Delta is only the
  orchestrator: Personal holds your data from the start.
- **Delta Host** (the DeltaHost service, `Delta.Agent.exe host`) creates,
  starts, stops, updates and removes the workspaces on this server, on
  requests signed by an approved device. After an encryption reset, run
  `Delta.Agent.exe host --repin` on the server, so it trusts the new owner
  key.

- **Logs:** Windows Event Log (Application, source "Delta"). Each request
  logs the question, reply, tools, latency and tokens.
- **Development:** `dotnet run --project src/Core/Delta.Agent` listens on
  `127.0.0.1:5181`, using the same data folder, so run it as Administrator.
- **Health check:** `GET http://192.168.1.106:5180/api/health`, no auth.

## Next phases

Done:
- **Notebook (A).**
- **Email, contacts and open loops (C)**, with texts and voicemail added.
- **Proactive (B):** briefs, the due-date check, location reminders, and
  notifications from the Delta app.

Next:
1. **Polish (D):** Delta as the default assistant, a share target, and
   streaming replies.
2. **More sources:** calendar and notes feeding open loops.
3. **Cortana extras:** habits, itineraries, person-based reminders ("next
   time I talk to Mom…"), and an MCP server for Claude Desktop/Code.
