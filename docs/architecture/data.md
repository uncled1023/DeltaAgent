# Delta's data on EF Core, with typed facts

Status: **being built, from 2026-12-18** (branch `ef-core`).

Decided:
- All of Delta's data moves to EF Core: every table in every database. When
  the move is done, no code talks to SQLite except through EF Core, and a test
  keeps it that way. Nothing is moved halfway or left in the old style.
- Anything Delta remembers is a fact in the database: learned from your data
  where it can be, and editable in the website. Setup holds only what Delta
  can't learn (where the model and Home Assistant are, credentials) and your
  choices about what it may read.
- Facts get real types (`PostalAddress`, `CreditCard`, ...), with a table per
  model. Not one generic store.
- Every name Delta defines follows its layer's standard: EF Core's names in
  the databases (the same as the C# classes and properties), camelCase in JSON.
  No snake_case of ours is left anywhere. Only other systems' names keep
  theirs, at the boundary with each.
- Delta never runs an engine of its own (decided 2026-12-18). The mode from
  before Personal moved out, and the one-time tools that moved data out of it
  (`EngineMove`, `WorkspaceImport`, `import-delta`, `hold`/`release`), are
  removed. Delta's process opens only `DeltaDb`; a workspace's only `EngineDb`.

## Why

Today about 60 classes each open their own SQLite connection, create their own
tables with hand-written SQL (`CREATE TABLE IF NOT EXISTS`, then `ALTER TABLE`
for each later column), and read rows by column number. That has four costs:

- **No types.** An address is one line of text, a card is a name matched by
  substring, a date is whatever string its writer chose. Each reader parses
  them again in its own way.
- **No migrations.** A schema change is an `ALTER` that runs at every start and
  ignores "already there". Nothing records which version a database is at.
- **Lists kept by hand.** Every new table had to be added to the engine move,
  phone sync and sealing lists. Missing one is a bug only a test catches, and
  the lists were wrong anyway: the real databases showed workspaces writing
  "Delta's" usage and outbox, and Delta writing engine tables.
- **Facts in setup.** Values like the PO box or the cards paid in full sit in
  `setup.json`, which workspace engines can't read, and which nothing can
  learn or correct.

## What moves

| Database | Where | Tables | Context |
|---|---|---|---|
| `delta.db` (Delta's) | Delta's folder | 38 Delta's + 4 shared + 9 split | `DeltaDb` |
| `delta.db` (a workspace's) | `workspaces\<name>` | 51 the engine's + 4 shared + 9 split | `EngineDb` |
| `picture.db` | Delta's folder | 11 | `PictureDb` |
| `publish.db` | Delta's and each workspace's | 3 to 4 | `PublishDb` |
| `workspace.db` | each workspace's | 4 | `WorkspaceDb` |

Not part of this: the bridge's `messenger-e2ee.db`, which belongs to its
WhatsApp library (Go, its own schema). The phone and desktop apps keep no
SQLite database.

Versions: EF Core 10 (`Microsoft.EntityFrameworkCore.Sqlite` 10.0.x), matching
.NET 10, which Delta is on. EF Core 11 needs .NET 11.

## The shape

### A context per database

Each database file has one `DbContext`, made by a factory
(`IDbContextFactory<T>`) for each piece of work and disposed after it, as
today's code opens a connection per call. The context decides what a process
can reach: Delta's process has no `EngineDb`, so code in Delta can't read a
workspace's data by mistake. That boundary is enforced by types, not by care.

Each process opens only its own context on its `delta.db`: Delta's process
`DeltaDb`, a workspace's `EngineDb` (each `Open` refuses the other process).
Tables every process keeps its own rows of (the geocache, route cache, mail
rules, insight state, routines, activity, insights, usage, the outbox, ...)
are sets on `LocalDb`, the base both derive from; `LocalDb.Open` gives the
process's own. Where a table lives comes from what each process really
writes, checked against the real databases, not from the old lists.

### Each table declares its policy

Which context a table is in is EF Core's own way of saying it: the context's
`DbSet` properties. What phone sync, labels and sealing need to know about a
table moves from hand-kept lists onto the entity, and an entity that needs
more than data annotations names its configuration with EF's
`[EntityTypeConfiguration]`:

```csharp
[Labelled]
[Syncs(SyncEntity.Loop, nameof(What), nameof(Status), nameof(Due))]
public sealed class Loop { ... }
```

`Sync`, `ThreadStore` and sealing read the model
(`context.Model.GetEntityTypes()`) instead of their lists. A test checks that
Delta's and an engine's databases share exactly `LocalDb`'s tables.

### Names, everywhere

Delta defines its names in one place, its C# types, and every layer takes
them in that layer's standard form. No name is written by hand twice.

| Layer | Standard | Example |
|---|---|---|
| C# | .NET's | `StoredBooking.StartsAt`, `NoticeKind.BillDue` |
| Databases | EF Core's defaults: a table for its `DbSet`, a column for its property, `IX_<Table>_<Columns>` | `Bookings.StartsAt` |
| Enum values stored | their C# names (EF's string conversion) | `BillDue` |
| JSON: the website, the apps, the watch, workspaces, phone sync | ASP.NET Core's web defaults: camelCase from the types (`JsonSerializerDefaults.Web`, enums as camelCase strings) | `{"startUtc": ..., "kind": "billDue"}` |
| The model's tools and structured outputs | camelCase, like the JSON: tool names, their parameters, every field of an answer's schema | `setAlarm`, `{"needsReply": true}` |
| The phone's settings and secrets | camelCase, like its JSON; one per item is `name:item` | `wakeWordSensitivity`, `readApp:com.whatsapp` |
| A specialist's file (its header and sources) | camelCase | `maxFindings: 4`, `sources: moneyEmails` |
| Files, folders, ids made from words, notification channels, Keystore keys, cookies | kebab-case | `anthropic-key.txt`, `named-hazel-ellis`, `delta-alarms`, `delta-session` |

Every name Delta chooses follows this, and two tests keep it so: every tool and
parameter, on Delta, a guest's agent and the phone, and every field of an answer
the model gives in a schema, is camelCase (`NamesTests`).

**Names from before** are read once and moved, never kept alongside:
- The databases' kinds, statuses, reasons and tool names, by the conversion
  below (a tool's old name in a thread or the activity log, a notification's
  buttons, the reason on a loop's feedback, the people the user joined). A
  Sealed workspace's person keeps the opaque id Delta knows it by: the
  workspace moves what that id stands for to the respelled one, since Delta
  never sees it.
- Delta's and a workspace's files (`anthropic_key.txt` is
  `anthropic-key.txt`), when Delta or the workspace starts (`OldFileNames`);
  the bridge's, when it starts (`oldnames.go`). Delta reads the bridge's key
  under its old name until the bridge has moved it.
- The phone's settings and secrets, each with its value, and its old
  notification channels, when the app starts (`OldSettings`, `OldChannels`).
- What an app not yet updated sends (`turn_down`, `not_a_thing`, a bridge's
  `needs_pairing`, a workspace's state) is read however it's written
  (`EnumText.Parse`, `EnumText.Camel`); a notification shown before the update
  still reports and replies; the website's old session cookie is read and moved,
  so no one is signed out.
- One stays: a phone whose sealing keys were made as `delta_seal_agree` and
  `delta_seal_sign` keeps using them. A key can't leave the Keystore or be
  renamed, and new ones would have to be approved again on every workspace; a
  phone that makes its keys now makes them as `delta-seal-agree` and
  `delta-seal-sign`.

**Other systems' names stay theirs**, used only where Delta talks to that
system:
- Home Assistant: `entity_id`, `friendly_name`, its services' fields
  (`due_date`), entity ids (`todo.shopping_list`), the user's scripts
  (`script.phone_remind`)
- OAuth (RFC 6749): `client_id`, `grant_type`, `refresh_token`
- Anthropic's API: `input_schema`, `max_tokens`, its own tools (`web_search`, `web_fetch`)
- Monarch's, Open-Meteo's, Ollama's and the carriers' APIs, OpenStreetMap's tags (`post_office`)
- Android: resource names (`wrap_content`, a layout's ids), the contacts'
  columns (`display_name`), the icon font (`directions_car`)
- Languages' own: Python's (PEP 8) in the wake-word training and the icon
  script, with the model and recordings it reads (`hey_delta.onnx`,
  `hey_delta_normal_01.wav`, `not_*.wav`); Go's `_test.go`; .NET's `s_` for a
  static field

### Types

| Stored today | Becomes | Stored as |
|---|---|---|
| An instant: `2026-12-14T22:11:16.0000000-08:00` (109 columns), with a `Z` (16), unix ms (3) | `DateTimeOffset` | UTC, one format, for all of them |
| A date: `2026-12-14` (28 columns) | `DateOnly` | `yyyy-MM-dd`, as now |
| A time of day: `07:00` | `TimeOnly` | `HH:mm` |
| A venue's local time with no offset (bookings' start and end) | `WallTime` (a day, or a day and a time; no offset: the instant is stored beside it) | `yyyy-MM-dd` or `yyyy-MM-ddTHH:mm` |
| A kind or status string (`"flight"`, `"bill_due"`) | an `enum` | its C# name (`Flight`, `BillDue`) |
| A list in a text column | `List<T>` | JSON (EF's primitive collections) |
| An embedding blob | `float[]` | the same bytes |
| A value with parts (an address) | a complex type | prefixed columns (`Mailing_Street`) |

EF Core writes a `DateTimeOffset` as `2026-12-14 22:11:16-08:00` by default,
not the `"o"` format most columns hold now (checked in a spike). Two formats
in one column would break every comparison, so one converter is set for the
whole model (UTC, ISO 8601), and the conversion (below) rewrites the existing values
into it once. UTC also makes text comparisons correct, which mixed offsets
today don't guarantee.

### Key-value state tables become typed

`mail_rules`, `monarch_state`, `people_state`, `text_state`, `insight_state`,
`shopping_meta` and the like hold unrelated values in one `value` column (a
date in one row, a timestamp in the next). Each becomes a typed record of its
area (`MonarchState { Synced, HistoryFrom, ... }`), one row with real columns. The
conversion moves each key into its column.

### Writing

- **A transaction per operation** that writes more than one row. EF Core's
  SQLite transactions take the write lock at once (`BEGIN IMMEDIATE`,
  checked in the spike), so another process can't change a row between this
  one's read and its write.
- **Insert-or-update** (about 120 statements today: `INSERT OR REPLACE`,
  `INSERT OR IGNORE`, `ON CONFLICT`) becomes find, then add or change, inside
  that transaction. Where a whole set changes at once, `ExecuteUpdate` and
  `ExecuteDelete` do it without loading rows.
- **Busy waits**: one busy timeout for every connection, set where
  connections open (below), not per class.

### What EF Core doesn't model, done its way

A few SQLite features have no place in an EF model. Each is handled with the
extension point EF Core provides for it, in one place:

| Feature | Today | With EF Core |
|---|---|---|
| Topic search (FTS5 `TopicSearch`, ranked by `bm25`) | created and filled by hand | created in each context's migration (`migrationBuilder.Sql`) with the triggers that keep it in step with `Topics`, so a bulk update (`ExecuteUpdate`, `ExecuteDelete`) keeps it too; queried in one method with `FromSql` (parameters, never string joins) |
| WAL, busy timeout, secure delete | `PRAGMA`s in several classes | one connection interceptor, on every open |
| WAL checkpoint after a purge | `PRAGMA` in two classes | `Database.ExecuteSql` in the one purge method |
| Phone sync's change log | 15 triggers made at start | made by each context's migration from the entities marked `[Syncs]` (`SyncTriggers`): a bulk `ExecuteUpdate` or `ExecuteDelete` changes those fields too, and no `SaveChanges` code sees it, so the stamp stays in the database |
| Moving data between databases | `ATTACH DATABASE` and cross-database SQL | read with one context, write with the other, in a transaction |

That's the whole list. Outside these, no SQL text exists. The guard test (see
the build order) allows exactly these places and fails on any other.

## The change log

What the user or Delta decides or edits is kept in `Changes`, one table in each
`delta.db` (Delta's, and each workspace's): when, which item, the old and new
values, who and why. The History page shows them and puts them back.

- **`[Logged]` on a row's class** says it's logged: its kind, what it's called,
  its parent, which columns don't count as a change on their own (`Quiet`) or
  are never kept (`Omit`: a device's token), and why it can't be put back
  (`Fixed`: a message that's been sent). Copies of what's elsewhere (email,
  bank transactions, what a watch sends) aren't logged; a day or workout typed
  in by hand is. A new list the user can
  edit needs the attribute.
- **Triggers write it** (`ChangeTriggers`), because a bulk `ExecuteUpdate` or a
  cascade never reaches `SaveChanges`. They're made from the model each time a
  process readies its database, not by a migration, so a new column is logged
  from its first day; they're taken away while a migration runs.
- **Who and why is the `ChangeScope`** around the code: a request (the user,
  on which device), a chat turn (asked for), or a background job, which has its
  class's name because it derives from `Job`. The triggers ask for it through
  `change_scope()`, a function each connection gets as it opens
  (`SqlitePragmas`). **A connection opened any other way can't write a logged
  table**: open the context, in tests too.
- **One request is one group**, with the same id in every database it changed:
  the scope goes along on a page call, a tool call and a command (`by`), never
  with why. What was asked in chat isn't copied: `ChangeReasons` has the
  message's id, and only Delta looks it up.
- **Putting back** writes the old values and is a change itself, so it can be
  put back too. When the item changed since, nothing is done until the user
  says so. What the user puts back of Delta's own changes is feedback that
  Reflection learns from.
- **Kept for good.** Erase for good takes an item's history (and the item)
  away and leaves only that something was erased. What a sealed workspace's
  label withholds is taken out of the log too (`ThreadStore.Withhold`). An
  item that's deleted stays in the log until it's erased.
- Settings, the chat model and a desk's brief aren't rows: they're logged by
  hand and put back by their `IChangeReverter`.

## Migrations

One migration chain per context, in `Data/Migrations/<Context>`. The first
migration of each creates the new schema (EF's names, the types above); there
is no migration that describes today's schema.

### Converting each existing database, once

A database from before the move has Delta's tables but no
`__EFMigrationsHistory`. On start, it is rebuilt, not altered in place:

1. **A new file** is created next to it from the migrations: exactly what a
   fresh install gets.
2. **Every row is copied across**, table by table, through one mapping per
   table: old names to new, and old formats to new types (dates into UTC, the
   key-value state into typed rows, strings into enums). The phone sync's
   triggers aren't copied: the new file's migration makes them.
3. **Counts are checked** for every table. Any row that can't be converted
   (a date that doesn't parse, an unknown kind, an old table nobody maps)
   stops it before the swap: the old file is left exactly as it was, the
   process doesn't start, and the problem is written to its error output
   (the build before this one still runs on the old file).
4. **The files are swapped**, and the old one is kept in `database-backups\`, with what
   the conversion did (every table's rows read and written) beside it.

Each process does its own files (`Databases`), first thing: Delta its
`delta.db`, `picture.db` and `publish.db`; a workspace its `workspace.db`
and, when it has run an engine, the engine's `delta.db` and `publish.db`.

Delta's own `delta.db` still holds the engine's tables from before the engine
moved into Personal. Delta has no engine now, so nothing would read them, and
they're left out. Those that only say how far the engine's work got (when it
last ran, which rules it's on) go whatever they hold: the workspace doing the
work keeps its own. Any of the others holding a row stops the conversion,
because that row (a loop, an email, a person) would be lost: it belongs in a
workspace first. On the real data they were all empty.

Tables of features that are gone are carried as nothing: Home Assistant's
shopping list's first-seen times (`list_seen`), the record of the one-time
import into each workspace (`workspace_import`), the waiting-on items from
before loops, and Monarch's own recurring list.

Each install converts once, and every install ends at the same schema: no
drift from `ALTER`s that ran on one and not another. The conversion is tested
against databases made with today's schema (kept as test fixtures), including
the odd values found in real ones (dates with `Z`, mixed state values), and it
was run end to end against copies of every real database.

### Every start

Each process makes its own databases ready before anything else runs: Delta
its own, each workspace its own. A database that has data and is about to
take a migration is copied whole into `database-backups\` first
(`delta.db.before-<migration>`), so one that goes wrong can be undone.

## Facts: typed models

This is why the move is worth it. The first models:

- **`You`** (Delta's `delta.db`): name, full name, nicknames, time zone, email
  addresses, and addresses by role (home, mailing, shipping). It travels to
  every workspace in the `you` context, so the engines get the PO box and the
  shipping address, which they can't today.
- **`PostalAddress`** (a complex type): street, unit, PO box, city, state, ZIP,
  country, and its kind (street, PO box, or a street-addressed box such as
  "410 Maple Dr #118"). An address used by several roles is a row of its own
  that the roles point to. Contacts get the same type.
- **`PostOffice`**: its name and `PostalAddress`. The PO box points at it.
- **`CreditCard`** (a workspace's `delta.db`): issuer, product name, network,
  last 4 digits, the Monarch account it is, rate, promotion, statement and due
  days, paid in full. It replaces `card_terms` and `PayInFullCards`. Never the
  full number or the security code. (Built: all but the statement and due
  days, which come with learning from the cards' emails.)
- **`EmailAddress`**: the address, whose it is, and how Delta knows. (Built
  as `YourEmail`: only your own are kept here, with where Delta learned each;
  someone else's address is on their contact.)

Every fact row carries where it came from (`Source`: "you", "your contact
card", "a USPS pickup notice of Dec 3"), when, whether you confirmed it, and
which fields you set by hand. Learning never overwrites a field you set, as
bookings already work with `YourFields`.

How each is learned:

| Fact | Learned from |
|---|---|
| Nicknames | your contact card; how people address you in mail ("Hi Jay"), asked before it's kept |
| Other addresses | the From address of your sent mail; the To address of mail you get |
| Post office | USPS pickup notices ("available for pickup at ...") |
| PO box, shipping address | where your orders ship |
| Carriers deliver to the box | a UPS or FedEx package to the box that is delivered or returned |
| Paid in full | asked, never guessed (a trail of interest and payments was tested and misled) |
| A card's due day | its bank's emails: bills, autopay, and the automatic or minimum payments the bank schedules (they fall on the due date; payments you schedule don't count); the day two or more months, and at least half, agree on. Kept as learned, not asked: the bank states it. On the card that's that account, else a new card for it; never on a name that's two cards ("Harbor"). Yours, once you set it. On the real data: five of seven cards, each on the card already kept |

### In the website, the apps and the model

- **Cards.** Each type has a card to show, edit and add it, in the website
  first. The apps get the same JSON shape.
- **Asking.** A fact Delta isn't sure of comes as a question card ("Is PO Box
  123 yours?") with Yes, Edit and No. It's a glance, never a push: the card
  waits at the top of About you (and in the Notebook's suggestions) until
  you answer it.
- **The model.** Its tools read and propose facts in the same shapes. A
  proposal is checked against its type and is never stored as confirmed.

### Setup afterwards

On the first start after the move, Delta copies what `setup.json` still holds
(your name, aliases, addresses, post office, PO box, cards) into these models
once, marked "from setup", and ignores those keys from then on. `setup.json`
keeps only where the model and Home Assistant are and the wake-word folder.
Mailboxes, calendars and lists are already chosen per workspace in the
website.

### Built so far

- **`You`, its addresses, the post office and your email addresses**
  (`StoredYou`, `StoredAddress`, `StoredPostOffice`, `YourEmail` in Delta's
  `delta.db`; `YouStore`). Read as one `You` record, which is
  `DeltaOptions.You` in Delta's process and what every workspace is sent
  (`you` in its context, kept in its config): the engines now get the box,
  where packages go and the post office. `PostalAddress` is a complex type
  (`Address_Street`, `Address_City`...), read from one line by
  `PostalAddress.Parse`. A street address whose number after it is your PO
  box's, in its town, or that is at the post office's street, is the box
  street-addressed. Every row carries `Source`, `Learned`, `Confirmed` and
  `YourFields`.
- **Setup, once:** on the first start, what `setup.json` said (`UserName`,
  `UserFullName`, `UserAliases`, `TimeZone`, the mailboxes' and
  `OwnAddresses`' addresses, `PostOffice`, `PostOfficeAddress`, `PoBox`,
  `ShippingAddress`, `PoBoxAcceptsCarriers`) is copied in, marked `setup`
  and confirmed, with the fields it set as yours. `DeltaOptions` has none of
  those keys now, so setup can't set them again.
- **Settings → About you** (`you.js`; `Facts/YouApi.cs`): four cards (who
  you are, your home, mailing and shipping addresses, your post office and
  whether UPS and FedEx deliver to the box, your email addresses), each
  saying where it came from ("From your setup", "Set by you Dec 18") and
  marking what you changed. An address can be pasted on one line and filled
  in. What you save is confirmed and yours (`YourFields`), so learning
  leaves it alone; saving reads `You` again at once, so this process and
  every workspace's next context have it. The settings check suggests About
  you while Delta doesn't know your name.
  - `GET /api/you`: `{ you, sources }`, `you` in the shape workspaces get;
    `sources` by part (`you`, `home`, `mailing`, `shipping`, `postOffice`,
    each email address): `{ source, learned, confirmed, yourFields }`.
  - `PUT /api/you {name, fullName, nicknames, timeZone}`.
  - `PUT /api/you/addresses/{home|mailing|shipping}` with a `PostalAddress`;
    `DELETE` clears it. One address in two roles is one row until one of
    them changes; an address nothing uses is gone.
  - `PUT /api/you/post-office {name, address, carriersDeliver}`.
  - `POST /api/you/emails {address}`, `DELETE /api/you/emails/{address}`.
  - `POST /api/you/addresses/parse {text}`: the parts, nothing kept.
- **`CreditCard`** (`Facts/CreditCards.cs`, the engine's `CreditCards`
  table), from `card_terms` (what the user said is theirs and confirmed).
  Saved from a Money page or the phone, a card is its Monarch account
  (`MonarchAccountId`, matched before any name) and takes its bank,
  product, network and last four digits from it. `PaidInFull` is the
  user's to say, on the card's editor or in chat (`paidInFull`). Tested
  on the real data: a trail of no interest and payments covering the
  charges called a card paid in full that wasn't listed as one, and missed
  the one that was, so it isn't guessed; learning may ask instead.
  `PayInFullCards` is gone from setup: in a workspace's engine it had been
  read from nowhere since the move to workspaces, so the cash plan treated
  no card as paid in full until a card is marked.
- **Asking** (`DetailProposal`, a `Detail` suggestion in Delta's
  `Suggestions`): one of your details Delta isn't sure of, typed by its kind
  (a nickname, an email address, your home, mailing or shipping address,
  your post office, whether UPS and FedEx deliver to your box), checked
  against that type before it's asked, and kept only on your yes
  (`YouStore.Apply`). It isn't asked when Delta knows it already, when the
  part it would change is one you set by hand, when the same is waiting,
  or when you ever said no to it. A yes keeps it confirmed, from
  `suggested:<id>`, but not as set by hand, so what Delta learns later may
  still ask about it; an answer you changed before keeping it is yours.
  Only Delta's process keeps who you are, so an engine's proposals have to
  come through Delta (below).
  - The card "Delta asks" at the top of About you: Yes, Edit (an address in
    its parts, anything else on one line), No. In the Notebook and the
    phone they're "Your details" among Delta's suggestions.
  - `GET /api/you` adds `asking`: `[{ id, text, why, source, created,
    detail, line }]`, `detail` being `{ kind, text, address, flag }`.
  - `POST /api/you/asking/{id} {answer: keep|turn_down, text?, detail?}`:
    About you again, or the error when the changed answer isn't that kind.
    `POST /api/suggestions/{id}` takes the same `detail`.
  - The model's tools: `yourDetails` reads them all, with where each came
    from and what's waiting; `proposeDetail {kind, value, why}` asks one,
    which the model then confirms with you and keeps with
    `answerSuggestions`. `remember` points the model there for them.
- **A workspace's questions** (`DetailIntake`, `DetailQuestions`): an
  engine learns a detail where it reads it and proposes it in its own
  `Suggestions` (screened against the `You` it was sent and its own
  answers: once asked, never again). It goes out as a `suggestion` record
  with `detailKind` in its structure and the proposed answer, on one line,
  as `value` in its content. Every two minutes Delta takes in what it can
  read: it asks it as its own (why: what the workspace said, and which
  one), or, when it knows it, the user said yes or no to it, set that part
  by hand, or it can't apply, tells the workspace `keep` or `turn-down` (a
  command with one id per answer, sent once). The workspace records it and
  stops publishing it. A Sealed workspace's stays sealed: the Notebook and
  the phone show it from its card (the answer is the card's `Value`), and
  Yes or a changed answer keeps it in who you are through
  `POST /api/suggestions/share`, from the device; never in the workspace
  alone.
- **Learning them** (`DetailLearner`, in every workspace's engine, hourly,
  over the last year): each is proposed, once, and only kept on your yes.
  - Nicknames: your own contact card; a name two people you know greet you
    by ("Hi Jay,") in mail sent to you alone (`MailTriage.Greeting`, the
    first line; kept on the email as `Greeting`).
  - Email addresses: the From of mail you sent (`SentMessage.From`); the
    one address people you know wrote to you at, alone, twice or more
    (`StoredEmail.To`); your own contact card.
  - Shipping address: where two or more orders shipped (a PO box is also
    your mailing address when Delta has none). One place however each
    email writes it (`PostalAddress.SamePlace`), asked in its fullest form.
  - Post office: where USPS says a package waits to be picked up (the
    package reader's `pickupAt`, kept as `PickupAt`).
  - Whether UPS and FedEx deliver to the box: the latest such package to
    it, delivered (yes) or sent back (no).
  - Checked on a copy of the real data: the personal workspace proposed one
    shipping address (five orders went there), which Delta answers itself:
    your shipping address came from setup, so it's yours and isn't asked.

## The other lists, under the same rule

From the 2026-12-18 audit of identifiers kept in settings instead of worked out:

- **Meeting notes** are found by subject and by senders learned from notes
  already read (as bookings now are with `BookingSenders`), not by a list of
  10 note-taker domains. On one mailbox, the subject rule alone found 2 of the
  emails the domain list let in.
- **The phone's flight updates** come from any app whose notification names a
  flight in your bookings, filtered on the phone, not from a list of 27
  airline apps.
- **Home Assistant lists and calendars** have no built-in entity IDs
  (`todo.notes`, `calendar.birthdays`). The workspace form suggests a role for
  each, from its name and from your addresses and contacts.

## Build order

One branch, merged when every step is done; the order is only for safety, and
every step ends with all tests passing.

1. **The ground.** Packages, the five contexts, an entity for every table,
   the type converters, the interceptors, the first migrations, and the
   schema test.
2. **The stores, area by area.** Each area's classes move to their context and
   its hand-written SQL is deleted: bookings, packages and mail; money;
   people, contacts and texts; loops, captures and notes; threads, memory and
   topic search; the picture, publishing and commands; workspaces, sealing,
   keys and pairing; the rest. The tests' own SQL moves with its area.
3. **The conversion** of existing databases (names, dates, typed state,
   triggers, Delta's leftover tables), run once against copies of real ones.
4. **Typed facts**: `You`, `PostalAddress`, `PostOffice`, `CreditCard`,
   `EmailAddress`, the import from setup, the cards, the question cards and
   the model's tools.
5. **Learning them**, and the other lists above.
6. **The guard.** Two tests. One fails if any code outside the places listed
   in "What EF Core doesn't model" uses `SqliteConnection`, `SqliteCommand` or
   SQL text. The other fails on a snake_case name of Delta's own: in JSON it
   sends, in a stored value, or in a string in its code, outside the typed
   clients for other systems. Then merge.

### Progress

Each area is moved whole: its entities, its store on EF, its SQL deleted
(the tests' too), its conversion mapping (`Data/Conversion/OldTables.cs`) and
a test of that mapping against its old schema (`tests/Delta.Agent.Tests/OldSchemas.cs`).

- [x] The ground: packages, `DataContext`, `LocalDb`, `DeltaDb`, `EngineDb`,
  the pragmas, the conventions, migrations, the conversion's runner
- [x] Watches
- [x] Geo's caches (places and routes, every process's own)
- [x] Local models that are down (every process's own)
- [x] Routines and their runs (every process's own), with kind, days and
  time typed
- [x] Card terms, and the rule for kinds: every enum goes out as its camelCase
  name (`CamelCaseEnum<T>` on the type, checked by a test), and is read from
  words in any form (`EnumText.Parse`)
- [x] Insights (every process's own), with kind, severity, status, reaction
  and the user's actions typed; `insight_state` became typed rows: each
  desk's last run (`SpecialistRun`) and the watchtower's day the calendar's
  history was read (`WatchtowerState`). A desk's kind must be one Delta knows
  (a desk file that isn't is logged, not run)
- [x] Bookings and travel (an engine's; trip takes every process's own):
  `Itineraries`, `FlightStatus`, `TravelNotices`, `TripPlanner`,
  `CalendarPlans`. Kind, status, source and the fields you changed by hand
  typed (`BookingFields`); a booked time is a `WallTime` with its instant
  beside it (`StartsAt`), none for an open-dated ticket (was 0). A flight's
  status heard and the one last told are one row (`TrackedFlight`), so
  `travel_notices` is gone; a trip's take keeps typed notes. Senders that gave
  bookings are learned from the mail index once, by the conversion, for an
  install that kept none. Delta's process reads no bookings of its own
  (every workspace's come through the picture)
- [x] Mail (an engine's): `MailTriage` (with meetings and waiting),
  `MailNotices`, mail rules. Urgency, who an email was addressed to, the
  folder and a notice's kind typed (`EmailUrgency`, `Addressee`, `MailFolder`,
  `NoticeKind`); due days and deadlines are dates. `mail_rules` became one
  typed row (`MailState`). The backfills for rows from before a column existed
  (message ids, persons, meeting notes) are gone: the conversion works those
  columns out once. Whether a loop settled an email is read from the loops,
  not joined in SQL. Delta's process keeps no mail (every workspace's comes
  through the picture). Pattern and activity kinds read from notices are
  camelCase now (`paymentReceived`, `money|cpl|paymentReceived|lag`): the
  rows already in `activity` and `patterns` are renamed by their area's
  conversion
- [x] Loops (an engine's): `Loops`, `LoopLinks`, `LoopMerge`, `Corrections`.
  Direction, source, status, who closed it, why, a judgement's verdict and who
  judged a merge typed; due days and deadlines are dates, a snooze a
  `WallTime` (a day, or a day and time). The words go out camelCase
  (`notMine`, `wontDo`, `emailSent`, `whenTalking`, `someoneElse`); the app,
  the website and other workspaces may still send the old spellings, which are
  read as the same values. A label, its evidence and a re-check go with their
  loop (foreign keys): the evidence of a loop already deleted is left behind
  by the conversion. A re-check's example is a typed JSON column. The old
  `waiting_migrated` table (moved into loops long ago) carries nothing.
  The picture's records may hold either spelling, so they're read through
  `LoopRecords`. Delta's process keeps no loops (every workspace's come
  through the picture). The conversion also carries each old AUTOINCREMENT
  table's counter, so an id once given (and deleted since) isn't given again
- [x] Packages (an engine's): `Packages`, `CarrierTracking`. Status, carrier,
  what the user did, where a step came from, how an email was read and a
  scanned piece's kind typed; expected, held-since and pickup-by days and a
  scan's day are dates. A carrier not known yet is `Other` (was ""). A step's
  `pickedUp` is history only: a package itself says so by its state.
  `package_state` became one typed row (`PackageBuild`). A package's history
  and carrier check go with it (foreign keys): the conversion leaves behind
  those of a package already gone. The conversion's orphan rule is general
  (`OldChildRows`, a parent table named), used by loops too. Delta's process
  keeps no packages (every workspace's come through the picture); another
  workspace's from before camelCase are read in either spelling
- [x] Money (an engine's): `MonarchData`. The accounts, transactions and this
  month's budget as the last sync left them; transaction days and the budget's
  month are dates, and the budget's words are values (`BudgetLineType`,
  `BudgetVariability`): one Monarch says that Delta doesn't know is no value,
  the same whether a sync or the conversion reads it. `monarch_state` became
  one typed row (`MonarchState`: when it synced, the accounts chosen, how far
  back the history was read, the day transactions were read through). Monarch's
  own recurring list (`monarch_recurring`) is no longer kept: what recurs is
  worked out from the transactions, so it isn't carried
- [x] People and texts (an engine's): `People`, `Texts`, one move (what Delta
  learns about people is read from the texts). A note's kind, topic, status and
  source are values (`PersonNoteKind`, `PersonTopic`, `PersonNoteStatus`,
  `PersonNoteSource`); one from something the user saved says which
  (`SourceRef`, `capture:12`) instead of folding it into the source, and the
  days it happens and stops mattering are dates. `people_state` became one
  typed row (`PeopleState`: when the nightly read and the weekly look for needs
  last ran) and a row per person read (`PersonRead`); which question already
  went out in a notification is on its note (`AskNotified`). A text's kind is
  a value (`TextKind`) and its time is the time (the old `ts` copy is gone);
  one from before threads were reconciled gets the thread key it would have
  had. `text_state` became one typed row (`TextRules`). Delta's process keeps
  neither: its leftover `people_state` and `text_state` are dropped at wiring
- [x] People's contacts (every process's): `Contacts`. The phone's contacts and
  the directory Delta sends are one table (`StoredContact`, keyed by where it
  came from and its id there); each card, JSON in one column before, is a row
  with its own columns: names, numbers and addresses as lists, what the people
  it names are to them as `ContactRelation`s
- [x] Notes (an engine's): `Captures`. A capture's kind, status and where it
  came in are values (`CaptureKind`, `CaptureStatus`, `CaptureSource`; none
  when the client didn't say), and its decisions, questions, people and
  speakers are lists. Its passages for search are its children
  (`CapturePassage`): they go with it, and the conversion leaves behind one
  whose capture is gone. A people note from before each note kept which
  capture made it (source `notes`) finds the capture read just after it
- [x] Shopping and errands: `Shopping` (an engine's), `Errands` (every
  process's). An item's status and who put it there are values
  (`ShoppingStatus`, `ShoppingSource`); a buy-again idea said not now to is a
  `ShoppingDismissal`, and the kinds of store an errand can be done at a list
  (`ErrandKind`; none: not done at a store). What the activity log saw bought
  off Home Assistant's list, read once into the history when the list started,
  is read by the conversion now, where the list never had (`shopping_meta`
  without `history_imported`); the marker itself isn't kept
- [x] Usage and episodes (every process's own): `Store`. Each exchange
  (`Episode`) keeps the tools it used as a list; the day's usage, all kinds
  (`UsageDay`), by budget (`UsageByKind`, with `UsageKind`) and by hour, job,
  engine, model and effort (`UsageByJob`), is keyed by the day as a date
- [x] Notifications and the outcome log (every process's own): `Outbox`,
  `Feedback`. A notification's kind is a value (`NotificationKind`), its
  items, buttons and what it's about are lists (`StoredNotification`); a
  reaction's kind and signal are values (`FeedbackKind`, `FeedbackSignal`),
  in one spelling: older insight reactions `not_useful`, loop signals
  `wont_do` and `not_mine`, a suggestion `turned_down` and the phone's
  `thumbs_up` read as `notUseful`, `wontDo`, `notMine`, `turnedDown` and
  `thumbsUp`. What became of a notification is a `NotificationReaction`
- [x] The activity log and its patterns (every process's own): `Activity`,
  `Patterns`. A stream and a pattern's type are values (`ActivityStream`,
  `PatternType`), a bill's due day a date, the user's "is this right?" yes or
  no (`StoredPattern.Right`); a pattern's numbers are one typed column. Every
  kind is spelled as Delta writes it now, in the patterns' keys too
  (`bill_due` and `all_day` read as `billDue` and `allDay`), so a pattern
  found again is the one the user answered for; one kept under both spellings
  is one, with what the user said of either. Times are compared as instants,
  whatever offset a source wrote. A tool's name in the `action` stream moves
  with the tools. A file from before the shopping list (no `shopping_meta`)
  has its shopping history read with the activity log
- [x] What Delta proposes to learn (every process's own): `Suggestions`. A
  suggestion's kind, source, confidence and status are values
  (`SuggestionKind`, `SuggestionSource`, `SuggestionConfidence`,
  `SuggestionStatus`: `turned_down` reads as `turnedDown`); the model's schema
  is made from them. A lesson says which suggestion it was kept from, or which
  workspace suggestion (its global id), instead of a `source` text; none: the
  user added it. The reflection's runs are `ReflectionRun`s
- [x] What the user told the specialists, and Delta's own settings (every
  process's own): `SpecialistNotes`, `Tuning`. The user's own words for a note
  saved before they were kept are worked out once by the conversion, from the
  chat in the same file (the start-up backfill is gone); "" (looked for, none
  found) becomes nothing. Who changed a setting, what the change did and what
  came of a measurement are values (`TuningBy`, `TuningAction`,
  `TrialOutcome`); `too_few` was documented but never written, so it's gone
- [x] The conversations, "About you" and memory retrieval (every process's
  own): `ThreadStore`, `MemoryIndex`. A message's role, a question's status, a
  topic's category and a retrieval's phase and kind are values (`MessageRole`,
  `TurnStatus`, `TopicCategory`, `RetrievalPhase`, `MemoryKind`); the tools a
  reply used are a list (clients get an array). A fact says which memory,
  suggestion or workspace it was kept from instead of a `source` text; none:
  the user added it (deleting one kept from a suggestion turns that down, by
  its id). A topic's messages go with it (a foreign key). The topic search is
  made again from the topics by its triggers, and a withheld topic leaves it
- [x] Devices, accounts, keys and sealing (Delta's own): `Devices`,
  `Accounts`, `KeyDirectory`, `SealedStore`. Whose a device is is a value
  (`Who`); its kind stays open text, since a client pairs as what it is. An
  approval or revocation is a `KeySignature` kept in its own columns exactly as
  it was signed, time included. A sealed item's times are instants read from its
  envelope (none: it never expires), and the envelope is kept as it came. What
  `Devices` fixed up on every start (computers named "Delta on" their name, whose
  each device is, browsers that paired with a code removed) is done once by the
  conversion.
- [x] Sync with devices (every process's own): `Sync`. The fields the phone
  can change are declared on their entities (`[Syncs(SyncEntity.Loop,
  nameof(Status), ...)]`); each one's change time is kept under its property's
  name, stamped by triggers each migration makes from those declarations, so a
  bulk update is stamped too. The clock refuses a field its entity doesn't
  declare. How a change went is a value (`SyncStatus`); what it changed, an
  entity (`SyncEntity`). The record of deletes is not carried: it was written on
  every delete and never read.
- [x] Places (Delta's own): `Places`, `PlaceReminders`. A place's kind is a
  value (`PlaceKind`: the kinds of store, the post office, home), and so is
  every kind that names one: a reminder's, an errand's, the store kinds the
  shopping list is grouped by. A map square is its row and column. A
  reminder's window is on the user's clock (`WallTime`); a day with no time is
  the whole day. The old code made these tables in every file; in an engine's
  they're carried as nothing, and only while empty.
- [x] The rest of Delta's: `Proactive`, `Triage`, `WorkspaceHub`. What
  Proactive kept as text by key is a table for each thing it kept: the briefs
  (a value, `BriefKind`, and their items and parts as written), each day's
  sending of them, their times when the user set them, the birthday wished,
  the day's interruptions and nudges by kind, the stores nudged at, flight
  check-ins and statuses told, and the time-to-leave checks. The due checks'
  keys, no longer written or read, are left; so is an old brief's list of local
  ids, unread once global ids were kept. Later is every process's own; the
  workspaces' links, the notes waiting for them and what went wrong with them
  are Delta's. Signed settings are kept as the text that was signed.
- [x] The picture (`PictureDb`, Delta's own): `PictureStore`, `Commands`,
  `Attention`, `CrossRechecks`, `LoopGroups`, `PeopleIndex`, `WorkspaceJobs`.
  A record is one entity for every kind: its structure and content are the
  JSON its workspace sent (the projection's, whose shape is its kind's), kept
  as `JsonObject` columns, and whose its content is is a `Label` (its parts, in
  order). A command waiting for a workspace is kept as the `ItemCommand` it
  is. How a workspace's notification was handled is a value (`AttentionHow`,
  and what it was posted as); who judged two loops one task is `JudgedBy`,
  with `Workspace` for one a workspace linked itself (the workspace named
  beside it, not in place of it). A skipped record says whether its kind was
  known instead of marking it with a "?". The picture's key for skipped
  records is carried, so those it skipped still clear. The commands a process
  applied to its own items are every process's own (`LocalDb`).
- [x] Publishing (`PublishDb`, every process's own): `Publisher`,
  `OpaqueIds`. What was kept as numbers by key is one row of progress: the
  last batch Delta took, how ids were made (`IdScheme`, none until something
  is sent) and whether everything goes again. The batch on its way is a batch
  (its number, whether it's everything again) and its records in order, as
  they went; an empty one is a batch with no records, not a placeholder row.
- [x] A workspace's link (`WorkspaceDb`, each workspace's own): `WorkspaceStore`
  (`WorkspaceNames` keeps nothing). How an answer crossed is a value
  (`AuditOutcome`) whose words are the log's, so a day's sealed card reads the
  same and isn't sealed again; why the gate held one is a list; something that
  came in has no question id. A sealed day is a date. An answer on its way is
  kept as the `SpokeAnswer` it is (signed: exactly). The audit keeps its ids
  and its counter.
- [x] The conversion wired in at start (`Databases`, in Delta's start and a
  workspace's, before anything opens a file), and run against copies of every
  real database: all of them converted, and every row reads back. A database
  is backed up before it takes a migration.
- [x] Typed facts: `You`, `PostalAddress`, the post office, your email
  addresses and `CreditCard`, imported from setup once, with their cards,
  the question cards and the model's tools
- [ ] Learning them, the other lists
- [ ] The guard tests, then merge

## Open questions

- Whether this is built in the new public repository (after it's created) or
  here first and carried over.
