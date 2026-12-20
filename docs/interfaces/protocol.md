# Watch ↔ phone message protocol

Messages travel over the Connect IQ Communications API on the watch and the
Connect IQ Mobile SDK on the phone. Each message is a small dictionary/map
with string keys and string or integer values. The phone splits long replies
into parts of at most 280 characters (`ReplyChunker`), so every message stays
small.

## Watch → phone

| Message | Meaning |
|---|---|
| `{"type":"ping","id":N}` | Connection test |
| `{"type":"listen","mode":"ask"\|"note"\|"remind"}` | Record on the phone, transcribe, then handle. START uses `ask`, which also recognises "remind me ..." and "take a note ...". A second `listen` while recording acts as `stop`. |
| `{"type":"stop"}` | START while listening: finish recording now and use what was said |
| `{"type":"cancel"}` | BACK while listening: abort; also stops any speech output |
| `{"type":"ask","text":"..."}` | Ask the assistant (the quick questions in the menu) |
| `{"type":"more","id":"r7","part":2}` | "Tell me more": send part 2 of reply `r7` |
| `{"type":"save","id":"r7"}` | "Save as note": question as the item, answer as its description, on the Notes list (through Delta) |

## Phone → watch

| Message | Meaning |
|---|---|
| `{"type":"pong","id":N,"text":"..."}` | Reply to ping N |
| `{"type":"state","state":"listening","text":"Listening..."}` | The mic is open (sent when the recognizer is ready); the watch vibrates briefly |
| `{"type":"state","state":"heard","text":"<transcript>"}` | What the phone understood (at most 200 chars) |
| `{"type":"state","state":"thinking","text":"Thinking..."}` | Asking Delta |
| `{"type":"reply","id":"r7","part":1,"parts":3,"title":"...","text":"..."}` | One part of a reply. `title` is the question, or "Note saved" / "Reminder set". The watch vibrates and stores part 1 in its history. |
| `{"type":"reply",...,"confirm":1,"title":"Note saved","text":"..."}` | Confirmation of a note or reminder: the watch shows a toast with the title, returns home and records it in History |
| `{"type":"toast","text":"Saved to Notes"}` | A short message over the current screen |
| `{"type":"error","text":"..."}` | Something failed (Delta unreachable, timeout, expired reply...) |

`state` messages are progress only. The watch restarts its 90 s timeout on
each one and keeps waiting for `reply` or `error`. The phone keeps the parts
of the last 10 replies so it can answer `more`. It also reads the whole reply
aloud with text-to-speech. By default it does that only when headphones are
connected; Settings can set it to never or always.

## Pairing

A watch has to be paired with the phone first (how: [pairing.md](../operations/pairing.md#watch--phone)).
These are the only unsigned messages:

| Message | Meaning |
|---|---|
| watch → `{"type":"pair","code":"123456"}` | Asks to pair, showing that code. The phone answers only while Settings → Watch → Pair a watch is open, and the user compares the codes |
| phone → `{"type":"paired","code":"123456","key":"<64 hex>"}` | The key. The watch keeps it only while it's showing that same code |
| phone → `{"type":"pairError","text":"..."}` | Not paired (turned down, or the pairing window isn't open). The watch only shows it while pairing |
| phone → `{"type":"unpaired"}` | The phone doesn't know this watch, or the signature was wrong. The watch says so and keeps its key until it pairs again |

### Signing

Every other message, in both directions, carries two extra fields:
- `seq`: one more than the sender's previous message.
- `mac`: lowercase hex HMAC-SHA256, keyed with the pairing key, over every
  field in this order: `type, id, mode, text, part, parts, title, confirm,
  state, code, key, seq`. Each field present is written as
  `name=<UTF-8 byte length>:<value>\n`. Null fields are left out. Numbers are
  written in decimal.

The receiver drops a message if the MAC is wrong, if `seq` isn't greater than
the last one it accepted, or if the message has any field not in that list.
Both implementations live in `WatchSignature.cs` (phone) and `Pairing.mc`
(watch). Each has a test for the same vectors: `WatchSignatureTests` and
`./src/Interfaces/Watch/build.ps1 -Test`. Add a new field at the end of the list, on both sides.

## Phone → Delta

The phone talks only to Delta, with its device token. It has no Home Assistant
credentials or settings ([pairing.md](../operations/pairing.md)). Questions go to `/api/ask`
with source `watch`. For those, Delta first tries HA's built-in intent agent,
which answers device commands and "what's the weather like" instantly. Delta
thinks only when HA doesn't understand (`HomeCommandsFirst` in appsettings).

Notes go through the sync journal (`todo.add`, list `notes`). Reminders go to
`POST /api/home/remind`. When Delta can't be reached, the phone answers and
sets reminders itself, and syncs afterwards.

## Planned (later phases)

Nothing at the moment.
