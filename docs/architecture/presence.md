# Presence: one Delta, wherever you are

Status: **P1 and P2 built 2026-12-16; the rest is design.** The build order
below says what's done. It builds on the orchestrator
([orchestrator.md](orchestrator.md)): labels, the gate and "Speak aloud" are
used here as they are.

## The idea

Delta is one thing that is always running. Screens don't each have a Delta;
Delta **shows up** on them.

- **It's with you.** It shows on the device you're using: the PC when you're
  at the PC, the phone when you've picked that up, the handheld when that's in
  your hand. The others dim.
- **You can summon it** anywhere: by voice, a key, a tap, or a button.
- **It can be in several places at once.** Two people can call it in two
  rooms. Each gets their own Delta to talk to, and neither waits for, hears or
  sees the other's.
- **It's honest.** What the orb shows is what Delta is really doing. No
  invented moods.

## Words

| Word | Meaning |
| --- | --- |
| **Delta** | The one mind: memory, workspaces, desks, attention. One process on the server. |
| **Person** | Who Delta is talking to. You; later, others in the house; or nobody known (a guest). |
| **Body** | A device Delta can show up on: phone, website tab, PC app, handheld, watch, a Home Assistant voice device. |
| **Appearance** | Delta being somewhere, for someone: a person, a body and a conversation. "An instance." |
| **Turn** | One question and its answer. |

An appearance is light: a row and some live state, not another process. What
makes it Delta (what it knows, its rules, its voice) is shared.

## Where this starts from

Read in the code on 2026-12-16, before P1 (which changed the second, third
and fourth rows) and P2 (the fifth and sixth):

| Today | Why it's in the way |
| --- | --- |
| The phone and the website each work out their own orb's state | A question on one doesn't show on the other |
| A streamed answer runs on the connection that asked (`/api/ask/stream` passes the request's cancellation to `AskAsync`), and both messages are saved only when it's finished | A dropped connection can lose the question and the answer |
| One lock for every question (`ThreadLock`) | Two people would wait for each other |
| One open topic (`OpenTopicId`: the latest that hasn't ended) | Two conversations would mix into one |
| A paired device has no person; the prompt says it's talking to `You.Name`, and 39 files use that name | Everyone is you |
| **Nothing on the server treats a Home Assistant voice device (`source: assist`) differently** | **Whoever speaks to one is answered as you, with your data** |
| Notifications go to every device that polls the outbox | Delta can't choose where to tell you |

What helps:
- What a turn collects (cards, labels, the words heard, attachments) is
  already kept per turn (`AsyncLocal`), so turns side by side are within reach.
- A notice's chat is already a conversation of its own (`SideThread`).
- A voice device's request already says which room it's in (`area`).
- WebSockets already work through IIS, for the workspaces.

## Who's asking

This comes before several places at once. Otherwise "two people" means two
people reading your mail.

**How Delta knows:**

| Body | Whose it is |
| --- | --- |
| Phone, watch, PC app, website | The person it's paired with or signed in as |
| A shared body (the handheld on a table, a voice device in a room) | Nobody's, until someone says who they are |

On a shared body you become known by:
- **Claiming it from your own device.** Your phone asks "Use the kitchen
  screen?" and you tap once. It ends when the conversation does.
- **Picking up a body that's yours.** The handheld can be set as yours, and
  then counts as your own device.
- **Your voice**, later. It's a hint, since a recording can pass for you. So
  it gets you your name, your lists and your calendar's busy times, and never
  mail, messages, money, or anything that sends or pays.

**Three levels:**

| | Guest (not known) | Household | You |
| --- | --- | --- | --- |
| Home control, timers, weather, general questions | yes | yes | yes |
| The shopping list | add only | yes | yes |
| Other shared lists, the house's calendar | no | yes | yes |
| A conversation and memory of their own | forgotten afterwards | kept, theirs | kept |
| Your workspaces, About you, Your rules, desks | no | no | yes |
| Locks, doors, the alarm | no | if you allow it | yes |

**What may be shown or said** is the narrowest of three things: what the
person may have, what the body may show, and who might be around. An unlocked
phone shows everything. A desk screen shows titles only if you allow it.
Speaking follows each workspace's "Speak aloud", so Work is never spoken.

This is enforced with labels, not the prompt. A guest's turn is built without
your facts, topics and tools, and the gate refuses a prompt that has them.

Guests and household members get a daily token budget of their own, so they
can't use up yours.

### As built (P2)

- **Whose a device is** comes from its kind when it pairs (`Devices.WhoseKind`):
  a phone, tablet or signed-in browser is yours. Anything else, Home Assistant
  included, is shared. The request never says who's asking.
- **Guest is the default** (`Who.cs`). A question nobody vouched for is a
  guest's.
- **A guest has an agent of their own** (`GuestAgent.cs`), with no way to your
  facts, conversations, workspaces or tools. `DeltaAgent` refuses a guest's
  question. The gate checks each call for a guest against a list of two
  things: the house, and what the guest said.
- **What a guest can use:** lights, plugs, fans, TVs and music, the
  thermostat, the weather, web search. `GuestHouse.cs` holds that list, and
  whoever has Home Assistant (your default workspace) applies it. Each command
  tells Home Assistant which kinds of device it may touch, so "turn on the
  front door" can't reach a lock. A script you expose to Assist is yours only.
- **A guest can add to the shopping list, not hear it.** Delta says the same
  whether or not the thing was there. It keeps the amount, note and store you
  wrote, and puts a different amount in the note. History says a guest added it.
- **What a guest says isn't kept:** in memory for 5 minutes, then gone. It's
  not in your conversation, the database, your habits or the log. What they add
  to the shopping list stays on it.
- **Claiming** (`Bodies.cs`): when a guest asks for something of yours, your
  phone gets a quiet notification with "It's me". It isn't one of the 3 a day,
  comes at most every 10 minutes per device and 10 times a day. Or use
  Settings → Devices and security → Shared devices on the website. Tap, then ask again.
- **A claim is for that one device** and ends after 5 quiet minutes, or when
  Delta restarts. Until then, anyone in that room is you.
- **Always mine** (Settings → Devices and security → Shared devices): a voice device in a
  private room can be yours for good. Kept in `settings.json`; anyone who
  talks to it there is you.
- **Only you are home** (`AtHome.cs`): then a voice device is yours without a
  tap. Home Assistant must be sure: you're home, and everyone else it has as a
  person isn't. If it can't say, or can't be reached, it's a guest. Who's home
  is asked again after 20 seconds.
  - It counts only for a voice device that has a room in Home Assistant.
    Home Assistant's app may be used from anywhere, so it doesn't count.
  - It can't see visitors. **Guests are over** turns it off: the switch on that
    page, or tell Delta "guests are over" (the `guestsOver` tool).
  - On by default. A second person may rarely be recorded leaving, so it may
    rarely apply.
- **While it's yours**, an answer with something from a workspace that has
  "Speak aloud" off isn't read out. It says the answer is in the app.
- **A shared device's token can only ask.** Until P2, Home Assistant's token
  could read everything in Delta.
- **Home Assistant's app** is a body per Home Assistant user, so your own
  user there can be made always yours.
- **Timers** set by voice are kept by the voice device (Home Assistant does
  them before Delta is asked).
- **When others at home have a Delta of their own**, any of them can claim a
  shared device: [household.md](household.md), "Room devices".
- Topics have no person yet: only yours are kept, so there's nobody else's to
  tell apart until P6.

### Room mode (an old phone or tablet that stays in a room)

Built, not yet tried on a device. The phone app turns an old Android phone or
tablet (Android 8 or newer) into a room's device: "hey Delta", an answer
aloud, Delta on the screen.

**Setting it up:** install the app, then Settings → Use it in a room instead.
Give the room's name as Home Assistant has it ("Kitchen"), so "the lights"
means the ones there, and a code from the website. Keep it plugged in.

- **It's the room's, not yours.** It pairs as its own kind (`room`), so
  whoever asks is a guest until you claim it, as with any shared device.
  "Always mine" and "only you are home" work too. The second counts only when
  the question comes straight from the home network, not through the public
  address.
- **Its token can only ask**, fetch the wake word model, and unpair itself.
- **To the rest of the app it isn't paired** (`AssistantSettings.IsPaired` is
  false, `IsRoom` is true). So messages, calls, location, notifications,
  contacts, the widget and the offline copies never start. The assistant
  gesture only starts a question, and sharing into the app does nothing.
- **A phone that was ever yours is cleared first.** The setup page only offers
  "Clear Delta from this device" until that's done. It's Android's own "clear
  storage": files, keys, settings and permissions all go.
- **Nothing is kept on it.** What was said leaves the screen after a quiet
  minute, and the wake word listener saves no recordings there.
- **It listens again when the answer is a question**, at most 4 times in a row
  (`RoomTalk.cs`), so a TV can't keep it talking.
- **Timers are its own** (`RoomTimers.cs`): set, cancel, "how long is left".
  They work with Delta out of reach. A tap or "hey Delta" stops the ringing.
- **After a quiet minute** it dims to a clock that moves every minute, so
  nothing burns into the screen. The first tap only lights it.

**What it can't do:**
- After a restart of the phone, Delta has to be opened once. Android doesn't
  let an app start the microphone by itself.
- You can't talk over it while it speaks. Tap to stop it.
- Below Android 12, the words are recognized by the phone's own speech
  service, which may send the sound to its maker (usually Google).
- A phone's microphone is made for a near voice. How well it hears across a
  room is the first thing to try.
- Answers come from the phone's own speaker, not a Google speaker in the room.

### Your voice: plan and first checks (2026-12-16)

Not built. The order is: test the model on real recordings of you, and go on
only if it tells you apart well enough.

**How it would go:**
1. The `delta` integration becomes Home Assistant's speech to text as well, so
   a voice device's audio goes to Delta. Home Assistant gives the assistant
   only the words otherwise.
2. Delta turns it into text with Whisper, and compares the sound with your
   voiceprint. Both on this server. The audio isn't kept.
3. It answers with the text and a one-time ticket. The ticket comes back with
   the question, and only Delta knows what it stands for. Home Assistant runs
   both steps in one task (read in `assist_pipeline/default_pipeline.py`, 2026.12.2),
   so a `ContextVar` carries the ticket to its own question, even with two
   rooms talking at once.
4. A match makes the question **recognized**: a level between guest and you.

**Recognized gets** your name, lists, reminders and calendar. Not mail,
messages, money, notes, About you, locks, or anything that sends: a recording
or a cloned voice can pass for you. Asking for those still needs a tap, a
device that's always yours, or being the only one home. It's a clearance of
its own at the gate, like a guest's.

**Teaching it** is done on the voice device itself, since the microphone and
the room change how you sound: claim it, then read out a few sentences.

**Checked:**

| Question | Found |
| --- | --- |
| Can the sound be tied to its question? | Yes, as above |
| Is speech to text here fast enough? | Yes: on the GTX 1060, kept loaded, commands of 2 to 6 seconds took 0.4 to 0.7 s with `small.en` and 0.8 to 1.0 s with `turbo`. All four came out right, but they were a clean computer voice |
| Are there recordings of you to test with? | 25 of "hey Delta" from the wake-word work. Short, so a hard test |
| Does it tell you apart? | **Promising, not proven** (below). The model is WeSpeaker's ResNet34-LM (ONNX, 26.5 MB, CC BY 4.0), which can run inside Delta without Python |

**The test** (`a scratch folder`): a voiceprint from 8 of your 20 "hey Delta"
takes, against your other takes and 500 real people talking (AudioSet). With
the limit set so that 1 in 100 of the others would pass as you:

| Speech | You missed, as recorded | You missed, with a room's echo and noise added |
| --- | --- | --- |
| 1 second | 0% | 5% |
| 2 seconds | 0% | 2% |
| 3 seconds | 0% | 0% |

It's kinder than real life: one phrase, one phone, one evening, and nobody who
lives with you among the others. Next is a test on a real voice device with
ordinary commands, yours and Robin's (if she agrees), before it unlocks
anything.

**To watch for:** a long recording being transcribed holds the GPU. A voice
command can't wait behind it.

## Summoning

| How | Where |
| --- | --- |
| "Hey Delta" | Where you said it |
| The assistant gesture | Phone (built) |
| A global hotkey, or a click on the dimmed orb | PC |
| Picking it up, or its button | Handheld |
| START | Watch (answers on the watch, spoken by the phone, as now) |
| "Show me on the PC", "send this to my phone" | The body you name (a tool, `appearOn`) |

**A summons always wins** over where Delta thinks you are.

**What it brings along:**
- Mid-conversation (the last turn was under 30 minutes ago, the app's rule
  today), it carries on with the same conversation.
- The assistant gesture still starts fresh, as it does now, with a chip to
  continue the earlier one.
- If an answer is still being written, it goes on in the new place.

**Sending it away:** "that's all", Esc, or putting the handheld down. The
conversation stays; only the appearance ends.

### Several at once

- **Two people:** two appearances, two conversations, at the same time.
- **One person, two questions:** allowed. A long one can keep running on the
  PC while you ask the phone something quick. The quick one is a side
  conversation, filed when it ends.
- **Two bodies hear the same "hey Delta":** each sends a claim with its score
  and loudness. Delta waits about 250 ms and gives it to the best one,
  preferring where you already are.
- **Two people say it at once in different rooms:** the claims look the same
  as one person heard twice. If both are strong, both listen, and Delta
  compares the words. Same words: one is dropped. Different words: both are
  answered.

Each person's live state goes only to their own bodies. Someone else's orb
never says "Reading your mail" about you.

## Smart presence: where it shows up by itself

Each body reports a few facts, and only when they change:

| Body | Reports |
| --- | --- |
| PC app | Keyboard or mouse used lately, locked or not |
| Website | The tab is visible and in use |
| Phone | Screen on, unlocked, in use; headphones; driving |
| Handheld | Picked up, touched, set down |
| Watch | Only when it's used (it has no open link) |
| Home Assistant | You're home or away; which room a voice device is in |

**Never reported:** which app or window is open, what's on the screen, or
what's typed. Presence needs "in use", not "doing what". It's kept in memory
and not logged.

**The rules, in order.** The first that applies decides:
1. **Summoned:** there, until that conversation goes quiet (2 minutes).
2. **Busy:** while it listens, speaks or writes an answer, it doesn't move by
   itself.
3. **In your hand:** the handheld, when picked up.
4. **In use:** the body you used last. A quick look at the phone while at the
   PC doesn't move it; 10 seconds of use does.
5. **Nothing in use:** it stays where it was, dimmed. After 5 minutes it's
   nowhere, and interruptions go to the phone and watch as today.

They're plain rules so that "why did it show up there?" has an answer, shown
under Settings → Presence. The times are starting points to adjust.

**Each body can be set to:** follow me (default), only when summoned, or
never.

### Interruptions follow you

- An interruption shows where you are. The phone keeps a silent copy, and
  alerts after 60 seconds if you haven't seen it.
- What can't wait (time to leave, a home alarm) goes to both at once.
- Acting on it in one place clears it everywhere.
- It still counts once toward the 3 a day, and the channels stay as they are.
- If no body confirms it was shown, the phone alerts. A mistake about where
  you are may cost a minute, never the notification.

## How it works

```
 phone ─┐                    ┌───────────── Delta ─────────────┐
 web  ──┤  /api/live         │ Presence   who is where         │
 PC   ──┼── (WebSocket) ────▶│ Appearances  person+body+thread │──▶ workspaces
 hand ──┘  here / summon     │ Turns      run and saved here   │
 watch ──▶ phone             └─────────────────────────────────┘
 HA voice ──▶ /api/ask (area, no person)
```

### Turns belong to Delta

- A question is saved the moment it arrives, as a `turns` row: conversation,
  body, status and person. A guest's row has no words in it.
- The answer runs on the service's lifetime, not the connection's. Only Stop
  cancels it.
- Its events (`text`, `tool`, `reset`, `done`, `error`) are numbered. A body
  that joins late or reconnects asks for "after 41".
- `/api/ask` and `/api/ask/stream` stay as they are for the clients that use
  them, and read from the turn.
- **Delta restarts mid-answer:** the turn is marked interrupted and offers
  "Ask again". It isn't run again by itself, since a tool may already have
  done something.
- **A body loses Delta mid-answer:** it waits for that answer and never gives
  one of its own. The phone answers by itself only when the question never
  left it.
- A question carries the body's own key for it, so one sent again after a lost
  connection is the same question.

### Conversations

- A topic belongs to a conversation, and its messages with it. What's there
  now is the main one, yours; other people's come with P6.
- One open topic per conversation, and the lock becomes one per conversation.
- Briefs, reviews and what the phone syncs go to your main conversation.

### The live link

`/api/live` is one WebSocket per body, with its device token:

| Body → Delta | Delta → body |
| --- | --- |
| `hello`: what it has (mic, speaker, touch, size), shared or whose | `appear`: here, dimmed or gone, and the conversation |
| `here`: in use, locked, held | `state`: idle, listening, thinking, speaking, and the status line |
| `summon`: how, score, loudness | `turn`: the numbered events |
| `seen`, `dismiss`, `stop` | `notice`: an interruption or a glance item |

- The phone opens it only while Delta is on screen or in use, to save battery.
  Otherwise it keeps today's long poll.
- With no link, each body works as it does today.

### What the orb can say about itself

Only from real work: "Reading mail", "Looking over your money", "Holding 2
things for tonight". Nothing going on means idle.

## Bodies

| Body | What it takes |
| --- | --- |
| **Phone, website** | Take their orb's state from the live link. Offline, the phone decides for itself, as now |
| **PC app** | [desktop.md](../interfaces/desktop.md): Delta floating in a corner, a hotkey, a panel to type or talk. It pairs like a phone, as `pc` |
| **Handheld** (new) | The round Waveshare ESP32-S3 board. Wi-Fi at home; your phone's connection when you're out. Starts with hold-to-talk. Needs speech to text that doesn't wait behind a long recording, and a voice made on the server |
| **Home Assistant voice devices** | Shared bodies: guests until claimed |
| **Old phones and tablets** | Shared bodies, with the app in room mode |
| **Watch** | As now, through the phone |

## Build order

Each stage works by itself and ends with its tests passing. Deploys only
after asking.

- [x] **P1. Turns belong to Delta.** Saved on arrival, kept running,
  reconnectable. One lock and one open topic per conversation. *Try: ask on
  the phone, turn on airplane mode, read the answer on the website.*
- [x] **P2. Who's asking.** A person on every device and turn; guests on
  shared bodies; the gate refuses your data in a guest's prompt. *Try: ask a
  voice device "what's in my email?"*
- [ ] **P3. The live link.** The phone and the website show the same state
  and the same answer as it's written.
- [ ] **P4. Presence and summoning.** The rules above, between the phone and
  the website. Interruptions follow you.
- [x] **P5. The PC app.** The real test of whether this feels right, before
  buying anything. Built ([desktop.md](../interfaces/desktop.md)) and working on the home PC.
  Next: the work laptop ([workspaces.md](workspaces.md), "Work on the laptop").
- [ ] **P6. The household.** People of their own, with their own
  conversations and memory, and shared lists. Now a design of its own, with
  its own stages: [household.md](household.md).
- [ ] **P7. The handheld.** First a speed test with the PC's mic: from the
  end of speech to the first spoken word. Then the board.

P2 is early because it closes a gap there is today, not only for what comes
later.

**Someone else with mail, money and desks of their own** was not planned here,
because too much is written for one user. [household.md](household.md) now
plans it: a Delta for each person in one install, sharing the house.

## To decide

1. **Household:** who gets to be more than a guest, and may they control
   locks and the thermostat?
2. **The work laptop:** decided 2026-12-17: yes, after the app on the home PC.
   It's the same Delta there, with the same look and behavior. What it can see
   depends on where the question runs: a personal question goes to your own
   Delta, a work one stays on the laptop, and one about both runs on the laptop
   with the personal parts it needs. Your calendar, to-dos and trips may go to
   the work model for that; money, health and private messages may not.
   Work questions are answered by the company's Claude, through its Microsoft
   Foundry (about $10 to $25 a month, estimated from Delta's use in December).
   A model on the laptop can be added later if the cost matters.
   **Still to check:** that the company is fine with this app on the laptop and
   its Claude used this way.
3. **Guests and voice devices:** your own questions to a voice device get
   guest answers until you claim it. Built that way, as suggested.
4. **Guests and the thermostat:** a guest may change it. To stop that, take
   `homeThermostatSet` and `homeThermostatPreset` out of the list in
   `GuestHouse.cs`.
