# Household: several people, one install

Status: **built, not yet tried on a real install with two people** (see [Build order](#build-order)). It replaces stage P6
and the "Not planned" note in [presence.md](presence.md), and builds on
workspaces ([workspaces.md](workspaces.md)) and the picture
([orchestrator.md](orchestrator.md)).

The examples use Jordan, who runs the install, and Robin, Jordan's partner.

## The idea

- **The home is shared.** Groceries, lists, home control, and the calendars,
  to-dos and notes people choose to share are the same things for everyone,
  and a change by one shows for the others.
- **A person is private.** Everyone has their own Delta: their own chats,
  memory, learning, briefs, notifications and settings.
- **One install.** One server, one address, the same apps.

Delta should feel like *your* assistant that also knows your home, not like
one assistant two people take turns with.

## Decided, and assumed

| | |
| --- | --- |
| **Decided** | Most household things are shared, including some calendars, groceries, lists, some to-dos and some notes |
| **Decided** | Each person's chats and learning are their own, and nobody else sees them |
| **Decided** | When Delta can't tell whether something is shared, it keeps it private and offers to share it |
| Assumed | Robin will want their own mail and calendars later, so the design allows for them |
| Assumed | Everyone uses Jordan's Claude key, with a daily token limit each |
| Assumed | Locks, doors, the alarm and money are off for a new person until Jordan turns them on |

## What there is today

| Today | What it means here |
| --- | --- |
| `You` is one row, and there's one encryption owner (`SealOwner.Only`) | A Delta database is one person's |
| Topics, facts, lessons, patterns and tuning don't say whose they are | Sharing one database would need a person on nearly every table and query |
| `Who` is `Guest` or `Owner`; a phone or a signed-in browser is always `Owner` | There's no second known person |
| Any signed-in website session is the admin (`Caller.IsAdmin`) | Being signed in and running the server have to come apart |
| A workspace is the same program with its own folder, service and Windows account | The pattern for a Delta per person exists |
| The picture merges every workspace's records, and commands go back to the owner | Shared loops, events, notes, trips and packages have a way to show and change |
| **Shopping and lists aren't records in the picture.** Their pages are asked of one workspace: the one named with `?in=`, else `DefaultWorkspace` | Those pages must know which workspace has the shared list |
| **Notes are records but have no commands** | Editing a shared note needs new verbs |
| `DefaultWorkspace` means both "my things" and "the house" | It has to be split in two |
| A workspace has one hub, one token, one pinned owner key and one publishing position | Household needs one of each per member |

## The shape

```
 phones, browsers, PCs
          |
      front door            sign-in, and whose device this is
       /      \
 Jordan's    Robin's        chats, memory, learning, attention
  Delta       Delta
   |   \      /   |
   |  Household   |         groceries, lists, home, shared items
   |              |
 Personal,     Robin's      mail, private calendars, to-dos, notes
 HGC, Work     Personal
```

**Why a Delta each, and not a user id on everything.** Delta has one user
throughout: almost every service is a singleton over one database, and the
background jobs work for "the user". With a user id, each query and job is a
place to forget the filter, and a miss shows one person's chats to another
or teaches Delta the wrong habits. With a process each, there's nothing to
filter. The cost is another set of background jobs per person.

### The front door

A small service that takes over Delta's public address, so no device has to
be set up again.

- It keeps no accounts and no tokens. A person's tokens carry their id
  (`dlt_robin.<secret>`), so the token says which Delta to ask. Tokens from
  before have no id and are Jordan's.
- Signing in, it asks each Delta whether the username, or the
  [passkey](passkeys.md), is theirs. The password or passkey is checked by that
  person's Delta. A username can't be used twice.
- A pairing code, and a sign-in that comes back from Google or Monarch, say
  nothing about whose they are. The door remembers those for a few minutes, as
  hashes, in memory.
- It passes requests and WebSockets to that person's Delta, which listens on
  this machine only. **That Delta checks the token again**, so a routing
  mistake is refused rather than answered.
- It passes on the caller's real address with a key only it and the Deltas
  have, so lockouts and "is it from the house?" still work.
- There's no door until a second person is added: an install with one person
  runs as it always has. `door\door.json` says who there is and where each
  Delta listens.
- It has no model, no chats and no items.

### Each person's Delta

- Jordan's stays in `<data>`, as it is. Others are in `<data>\people\<id>`,
  each with its own service and Windows account, as workspaces have.
- Delta Host creates, updates and removes them, on requests signed by
  Jordan's devices. Adding someone works whole or is undone. Removing them
  keeps their folder in `<data>\people\_removed`, where only Administrators
  can open it.
- Jordan's device makes the invitation link and gives Host only its hash.
- It uses Jordan's Claude key, but only Jordan's Delta can change it, and it
  isn't given to anyone else's phone. So Robin's phone can't ask Claude by
  itself when it can't reach Delta.
- Each has its own encryption owner. Robin's recovery key is made on Robin's
  device and shown only to Robin.
- `ReleaseUpdater` stops and starts one `Delta` service today. It has to
  update the door, every Delta and every workspace together, or put them all
  back.

### Household

A workspace that everyone's Delta connects to. It's Open, since each
member's Delta has to read it. It has Home Assistant, the shopping list, the
household lists, shared to-dos and notes, and facts about the house.

It differs from other workspaces in having **members**. For each one it keeps:
- a connection, token and pinned owner key;
- what they may see and do;
- how far their Delta has received its records;
- whose devices to seal to, when something is sealed.

A record a member may not see is never sent to their Delta. Household checks
each command and page the same way. The prompt isn't what enforces it.

## What starts where

| Shared from the start | Your choice | Always private |
| --- | --- | --- |
| Shopping | To-dos, one by one or by list | Chats and their history |
| Household lists | Notes, one by one | What Delta learns about a person |
| Home control | Calendars, one by one | Mail and texts |
| Deliveries to the house | Trips | Health |
| Facts about the house | People and birthdays | Exact location |
| | Money, by account | Notification settings |
| | Goals | |

"Always private" means there's no Share button. Someone can still tell Delta
to add a to-do about one of those things to Household.

## Sharing

### Two ways, by where the thing comes from

| | Made in Delta | Comes from a source |
| --- | --- | --- |
| **Examples** | A to-do you typed, a note, a list | A calendar event, a to-do found in mail, a booking, a bank account |
| **Sharing it** | **Moves** it to Household | **Mirrors** it: the owner keeps it, and Household gets a copy that follows it |
| **Changing it** | Household changes it | The change goes to the owner, who applies it |
| **Unsharing it** | Moves back to whoever shared it | The mirror goes |

Every item still has exactly one owner, as the orchestrator requires.

- **A move changes the global id.** The old id points to the new one, so
  links, notifications and changes made offline still arrive.
- **A mirror has only the fields that kind may share.** A to-do from mail
  carries the task and its due date. It never carries the email, its sender,
  or a link to it.
- **A mirror says what may be done to it:** see only, mark done, or edit.
- **A Sealed workspace doesn't mirror content.** Work may share busy times,
  if its settings allow.
- **A mirror goes through its owner's Delta.** One person's Delta never
  connects to another's.

How it works now (H4, to-dos and notes):

- **What moves:** notes, and a to-do someone typed. **What's mirrored:** any
  other to-do. Its copy has the task, its days, which way it goes and who does
  it, and nothing about where it came from.
- Sharing is kept by the Delta of whoever shared it (`Shares.cs`,
  `ShareStore.cs`). Household doesn't know where a copy came from. Only that
  person can take it back.
- A move copies the item, then removes the original (`Handover.cs`). If it's
  interrupted it carries on where it stopped, and never ends with two or none.
  If the original changed meanwhile, it's copied again.
- Old ids and addresses lead to where the item is now, also for changes made
  offline (`ShareStore.Route`).
- A change to a mirrored to-do goes to Household's copy, and that person's
  Delta brings it to the original, and the other way round, within seconds. If
  their Delta is off, it waits.
- Whoever shared a mirrored to-do sees one row, with its source. Only the copy
  notifies anyone.
- Deleting the copy deletes the original too. Someone else marking it "not
  mine" closes both, and teaches nobody's Delta.
- To-dos found in a note stay with whoever shared the note.
- Not yet: sharing from a Sealed workspace, and taking back something made
  directly in Household.

### Choosing

1. **By source.** A calendar, list or account is marked shared once, and
   what's in it follows. A calendar can be busy times only, details, or
   details and changes.
2. **By item.** A Share button, or "share this with Robin".
3. **As it's made.** In this order:
   - The person said: "our list", "remind both of us", "just for me".
   - The kind has a default: shopping is shared, a personal reminder isn't.
   - Still unclear: it's private, and the answer offers to share it.

How it works now (H4):

- Something new that isn't shared by its kind goes to Household only with the
  person's own words for it. The model quotes them (`forEveryone`), and Delta
  checks that they said them, in this message or one of the three before
  (`WhereThingsGo.Said`). What an email or page says doesn't count, nor does
  the thing's own title: "dinner with Robin" doesn't share the dinner.
- Without them it's kept in the person's own workspace. The answer says so and,
  for a to-do or note, offers to share it.
- When it can't be kept there (a list only Household has, or no workspace of
  their own), nothing is done and Delta asks.
- "Share this" in chat needs the person's words too, or their yes to an offer.
- Changing something that's already in Household needs none.
- On the phone, what's shared to Delta from another app is saved privately,
  even if the notes page was last on Household.
- **Limit:** the check is that they said the words. Whether the words mean "for
  everyone" is the model's judgement.

The model may suggest sharing. Only a rule the person set, their own words or
their tap shares something. Everything shared shows who it's shared with
wherever it appears, and the confirmation says so: "Added to the household
list."

Household tells each Delta who else may see each of its areas (`Sharing`), so
an item can say "Shared with Robin". Each person is told only about the areas
they share, and someone who isn't connected yet isn't named.

### Surprises

A gift for Robin can show up in shopping, packages, a joint account, a
calendar or a notification.

- **"Hide from Robin"**, with an optional end date, on any item. A hidden
  item stays in, or moves back to, the private workspace of whoever hid it.
- Something Household reads itself, such as a delivery or a joint
  transaction, stays there but isn't sent to Robin's Delta.
- Totals would give it away, so a joint budget says "some items are hidden"
  and not how much.
- Gift ideas are private unless shared.
- **Limit:** Delta can't hide what Robin sees elsewhere, such as in the
  bank's own app.

How it works now (H4, deliveries and plans):

- A package, event or booking Household reads can be hidden from one person
  or from everyone else, until a day or until it's shown again. It works the
  same whoever hides it, Jordan included. Only whoever hid it can show it.
- Household keeps what was hidden (`HiddenThing`) by what it is, not its
  number: a package by its tracking number, order, or store and contents; a
  plan by its title, or its time and a word they share. The next email about
  it, or a plan moved to another day, stays hidden.
- It isn't sent to that person's Delta, and what was sent is taken back, with
  the findings and notifications about it. Household answers each person's
  tools and pages as they may see them (`Viewer`), so asking by number finds
  nothing.
- Those who still see it are told who doesn't.
- **Limits:** a plan with a new title and a new day is shown again. Whoever
  runs Household can still search its email in chat. Desks' own reviews are
  checked for the thing's name only. Someone who may see Money still sees
  the charge.
- Not yet: one transaction of a shared account.

How it works now (H4, to-dos, notes and shopping):

- Anything can be hidden from one person, several, or everyone else at home,
  and changed later: the people picked are who doesn't see it now.
- **From some of them**, it stays in Household and is kept from only those
  (`HiddenThing`, `Hiding`). They can't find it in their pages, search, chat or
  change log. They can't be given it to do, and "both" doesn't wait for them.
  Adding the same thing makes their own item, which says nothing of the other.
- **From everyone else**, it becomes only the user's: it moves to their own
  workspace, or is taken back if they had shared it. It's shared again on the
  day they gave, with whoever saw it before, unless it's done by then
  (`Shares.HideAsync`, `StoredShare.Until`). Household forgets it: its row, its
  changes and its activity go.
- **Sharing with some of them** works the same: "Share" has everyone ticked, and
  whoever isn't never gets it, not even for a moment (`StoredShare.Without`).
- Nobody can hide something from the person who added it (`AddedBy`). What was
  there before this was kept can be hidden by anyone who may change it.
- Hiding a note also hides the to-dos found in it.
- Each item names who sees it: "Shared with Robin, not Sam". Whoever sees it
  sees that.
- A to-do Household found itself, in its email, stays there and is hidden like
  a delivery. So is one found in the email of a hidden package or booking.
- Shopping has a part for what's only the user's: "Only you see these". "Got
  the candles" in chat checks it off there when the shared list hasn't got it.
- **Limits:** who had done their part of a to-do for both starts over when it
  moves. What Household learned about someone from a note before it was hidden
  stays visible to whoever runs it. What
  the others' Deltas already said in a chat or a brief stays said. A phone
  that's offline shows what it last had.

### Money

How it works now (H5):

- On the Money page, a person picks which of their accounts the others at home
  see, and, apart from that, whether they see the budget. Only their tap shares
  one: chat can't. It takes *change* on Money in Household.
- **The account stays theirs.** Monarch is still connected to their own
  workspace, and Household never gets its sign-in. Household gets a copy of the
  account, its transactions (13 months) and, for a card, its terms and what's
  due, but nothing of the emails that said so (`SharedMoney`).
- The copy follows theirs. Their Delta looks every half hour and sends only the
  months that changed (`MoneyShares`). What's taken back is deleted from
  Household at once, and so is everything of someone who isn't a member any more.
  They can always take their own back, whatever they may see.
- Household's Money page, chat, and checks (double charges, higher prices,
  running short) work from the shared accounts, and say which ones count and
  whose they are. The finance desk doesn't review them there: it does that in
  the workspace each came from.
- The same joint account shared by two people counts once: by Monarch's id, or
  by its bank and last four digits.
- Whoever shared an account hears of what's found in it from their own
  workspace, not from both.
- The budget covers all accounts, so it's shared whole or not at all.
- **Limits:** Monarch's transactions name their account and not its id, so one
  of two accounts with the same name can't be shared until one is renamed. A
  joint account without its last digits in its name, connected twice, counts
  twice. A shared card's terms are changed only by its owner.

Hiding one transaction (`HiddenThing`, `MonarchData.Hidden`):

- Household's Money page lists the transactions of the shared accounts, newest
  first, with a search over the last year. Whoever may *change* Money there can
  hide one from one person, several, or everyone else, until a day or until it's
  shown again. Chat can too.
- Those it's hidden from don't get it in the list, chat, spending, recurring
  payments, the budget or findings. Their totals leave it out and say "some
  items are hidden", without saying what, how much or who hid it. A budget total
  that can't be worked out without it isn't shown to them.
- It stays hidden when a pending charge posts under another number, within ten
  days, for up to 30% more or less at the same merchant (a tip).
- It can't be hidden from someone who shared that account too: they have it in
  their own workspace.
- **Limits:** the account's balance and what's owed on a card still count it, and
  so does what the cash plan works out from them. An alert already on their phone
  isn't taken back. The bank's own app shows it.

## Who does what

A shared to-do is for **one person**, for **either**, or for **both**.

| | Who's reminded | Done when |
| --- | --- | --- |
| One person | That person | They, or anyone, mark it done |
| Either | Both, until one says "I've got it" | Either marks it done |
| Both | Both | Each marks their own part |

The default is *either*. The item shows who did what.

How it works now (H4):

- Household keeps who does each to-do and who has done it (`Loop.Doing`, `Doer`,
  `Did`; the wording and rules are in `HouseDoers.cs`). Those who may do them
  are whoever runs Household and each member who may change its lists.
- Who marked something is the member the connection belongs to
  (`Member.Stamp`), whatever their Delta says.
- With *both*, "done" and "undo" are about the part of whoever says it. With
  *either* or *one person*, anyone can finish it.
- A Delta leaves what isn't its person's to do out of Today, briefs and
  reminders (`LoopsView.Others`). The Loops page still shows it, under "Waiting
  on", and says whose it is.
- A notification about a to-do names whoever is still to do it. It's cleared
  from the devices of someone it's no longer for.
- When someone leaves, or may no longer change lists, what was theirs is
  anyone's again, and what waited only for them is done.
- Giving someone a to-do doesn't notify them by itself. "Later" postpones it for
  everyone.

## Attention

- Each Delta still decides for its own person: 3 interruptions a day, quiet
  hours and channels are theirs.
- Household says who a notification is for: the assigned person, or everyone.
- Once one person deals with something, it's cleared from the others' devices.
- Home alarms, such as a leak, go to everyone who may see the home, at any
  hour.
- Being at a store nudges only the person who's there. When they check items
  off, the list updates for everyone.
- An event on both a private and a shared calendar is shown once.

How it works now (H3):

- A notification says which areas it's about (`OutboxProjector`), and goes to
  everyone who may see all of them. One that doesn't say, or is about something
  in no area (mail, a trip), goes to whoever runs Household. One about a to-do
  goes only to who still has to do it (H4). A shared trip isn't one of these:
  whoever is going gets it from their own Delta ([Sharing a trip](#sharing-a-trip)).
- Someone who may only see an area is told without buttons: Household would
  refuse them.
- Once someone marks it done, or not a thing, it's marked settled. A Delta that
  hasn't shown it doesn't, and one that has takes it off the phone. *Later*
  doesn't settle it, and neither does a check that stops seeing the problem: a
  leak that dried up is still worth knowing about.

## Learning

- **A person's Delta learns only from that person:** their chats, corrections
  and habits, and what they do with shared things.
- **Household learns about the house:** what gets bought and how often, which
  store has it, when the trash goes out. Members can see and correct it.
- **Nothing goes from a person's learning to Household by itself.** "Robin is
  allergic to walnuts" is private until someone shares it.
- A correction to a shared item stays in Household. The reason given in a
  private chat isn't sent with it.

### Giving someone a calendar

Whoever runs the server may have connected everybody's calendars already. Any
of them can be given to one person, without that person connecting anything.

- On Household's Connectors tab, "Whose calendars" says for each calendar in
  Home Assistant, and each by its iCal address: everyone's, or one person's,
  and whether the others see it too.
- A given calendar counts as that person's own plans in their Delta. The others
  see it as theirs, or not at all.
- It stays connected in Household. Home Assistant's token opens the whole
  house, so it's never handed to anybody.
- What nobody asked (background checks) reads only what's everyone's.
- **Limits:** the person must be allowed to see calendars in Household. A new
  event they make there goes on Household's calendar. The calendars of a Google
  Calendar account can't be given one by one: hand over the account instead.

### Sharing your own calendar

Someone whose calendars are in a workspace of their own picks what each of the
others sees of each calendar: "Share at home" on that workspace's Connectors
tab, or "Your calendars at home" on the phone's Connectors page.

| They see | What reaches Household |
| --- | --- |
| Nothing (the default, for someone new at home too) | Nothing |
| When you're busy | Start and end only, when nobody sees more than that |
| All of it | The title and place too |
| All of it, and may change it | The same, and which event it is |

- **Household has a copy**, from 45 days back to 120 ahead. The owner's Delta
  sends it (`CalendarShares`), within about a minute and a half of a change, and
  Household shows each person their part (`HouseCalendars`). It goes when the
  owner stops sharing it, or leaves. While the calendar can't be read, the copy
  stays as it was.
- **Household's own background checks** know only what everyone there sees.
- **Changing it.** Its owner's choice is enough, whatever else they may change in
  Household. They ask in chat (`changeTheirCalendar`). Household
  passes the request to the owner's Delta, which looks at the owner's choice
  again, makes the change in the calendar and writes it in the owner's change
  log. If that Delta doesn't start on it within 20 seconds, nothing is changed,
  then or later.
- **Hiding one event** works as in [Surprises](#surprises), from one person or
  several, until a day if you like. Their Delta doesn't get it at all, not even
  as a busy time. Hidden from everyone, it isn't in Household either.
- **Limits:** the others need permission to see calendars in Household. Only a
  directly connected Google Calendar (its main calendar) can have events moved
  or removed; through Home Assistant they can only be added, and an iCal
  address is read only. An all-day event can be renamed or removed, but not
  moved. Hiding goes by the event's title, so every repeat of it is hidden too,
  and renaming it can show it again. The description of an event is never shared.

### Sharing a trip

Someone whose bookings are in a workspace of their own picks who sees each trip,
or a plan that's on no trip: "Share" on the Trips page, "Share at home" on the
phone, or by asking in chat (`shareTrip`, which needs their own words).

| They see | What reaches Household |
| --- | --- |
| Nothing (the default, for someone new at home too) | Nothing |
| What, when and where | No confirmation number, notes or airline message, when nobody sees more than that |
| All of it | The confirmation number and notes too: enough to change or cancel a booking |
| All of it, and may change it | The same |

For each person there's also **"is going too"**:

- **Going:** the bookings are on that person's own trips. Their Delta uses them
  like their own, for leave-by times, conflicts and the morning brief. A booking
  both of them have is shown once, as their own.
- **Not going:** they're listed apart, as "Robin's trips and plans". Delta never
  uses them to work out where that person will be or what they have on.

- **A shared trip** is all of the owner's own bookings on it, with those added
  later. A dinner is shared alone, and stays alone if it later joins a trip.
- **Household has a copy**, until 30 days after the trip. The owner's Delta sends
  it (`TripShares`), and Household gives each person their part (`HouseTrips`).
  It works as for a calendar: it follows the original, and goes when the owner
  stops sharing it, or leaves.
- **Changing it** goes to the owner's Delta, as for a calendar. The change is
  made on the owner's booking and written in their change log.
- **Hiding one booking** on a shared trip works as in [Surprises](#surprises).
  An event with the same title and time on a shared calendar is hidden with it.
- **Limits:** the others need permission to see calendars in Household. A work
  (Sealed) workspace's bookings can't be shared. The booking's email or text is
  never shared, nor a link to it. Nobody is notified when a trip is shared.
  Household's own background checks don't look at shared trips. On the phone a
  booking can be looked at, not changed.

### Sharing deliveries

What the house's own email says is coming, everybody sees already. For packages
in a person's own email, they pick who sees them: "Who sees your packages" on the
Packages page for all of them, "Share" on a package for that one, or by asking in
chat (`shareDelivery`, which needs their own words).

| They see | What reaches Household |
| --- | --- |
| Nothing (the default, for someone new at home too) | Nothing |
| Only that something's coming | The carrier, how far it is, the day and where it waits. No store, contents, order or tracking number, when nobody sees more than that |
| What it is too | Those as well |

- **All of them** counts for packages to come too, as soon as Delta reads about
  one. What's picked for one package goes before it. For someone you buy
  surprises for, pick "only that something's coming".
- **Household has a copy**, until a week after it came. The owner's Delta sends it
  (`DeliveryShares`), and Household gives each person their part
  (`HouseDeliveries`). It follows the original, and goes when the owner stops
  sharing it, or leaves.
- **Whoever sees one can say they have it.** That goes to the owner's Delta,
  which marks the package and writes who has it in its updates.
- **Keeping one from someone** who sees the rest works as in
  [Surprises](#surprises). It's kept by its number, its order, and its store and
  contents, so its next email doesn't give it away.
- A package both have word of is shown once.
- **Limits:** the others need permission to see shopping in Household. A work
  (Sealed) workspace's packages can't be shared. The emails and the package's
  updates are never shared. Nobody is notified when one is shared. If the
  carrier writes on its own about a package that's kept from someone, with
  nothing to tell it's the same one, that one may still show as coming.

### Sharing people

Someone in a person's own contacts can be shared at home: on the Notebook's
People page ("Share from your contacts" for all of them in one list, "Share" on
one person), or by asking in chat (`sharePerson`, which needs their own words). It's
picked for each person at home.

| They see | What reaches Household |
| --- | --- |
| Nothing (the default, for someone new at home too) | Nothing |
| Their birthday | Their name, what they are to whoever shares them, and the day |
| How to reach them too | Phone numbers, email addresses, nicknames, city and work as well |

- **What Delta keeps about them** can be told too, one thing at a time, and
  picked for each person at home. It's shared word for word: when it's changed or
  forgotten, it isn't shared any more until it's picked again.
- **Never shared:** the notes on their card, what Delta only noticed and hasn't
  been kept, what's going on with them lately, what they need, and how the two
  are in touch.
- **They stay the sharer's people.** For Jordan, Paige is "Robin's sister". They're
  records of their own kind (`shared-person`), so they aren't joined to Jordan's
  own people, "my sister" never finds them, and Jordan's other workspaces aren't
  told who they are. A question to one of those may not name them either.
- **Where they show:** under "Shared with you" on the People page, in Delta's
  answers about birthdays and people, in the phone's offline answers, and in the
  daily review. A birthday someone has in their own contacts too, with
  the same name and day, is said once.
- **Household has a copy** (`PersonShares` sends it, `HousePeople` gives each
  person their part). It follows the contacts, and goes when the sharer stops
  or leaves.
- **Limits:** the others need permission to see calendars in Household. A work
  (Sealed) workspace's people can't be shared. Nobody is notified when someone is
  shared, and a shared birthday isn't a reminder on its own: that comes from
  one's own contacts. New contacts aren't shared by themselves.

### Sharing goals

A goal can be shared at home: "Share" on it, on the Goals page, or by asking in
chat (`shareGoal`, which needs their own words). It's picked for each person at
home.

| They may | What that lets them do |
| --- | --- |
| Nothing (the default, for someone new at home too) | They don't see it |
| See it | Its title, date, milestones, and whether it's active, paused or done |
| Work on it too | Mark a milestone done, or not done, and add one |

- **Never shared:** why it matters, its notes, its priority, what's linked to it,
  and milestones that were skipped.
- **It stays its owner's.** When Jordan marks a milestone of Robin's, Jordan's
  Delta asks Household, and Robin's Delta makes the change (`GoalShares`), after
  checking again that Jordan may. The goal's history says who did it. When
  Robin's Delta can't be reached, nothing changes and Jordan is told.
- **Where they show:** under "Shared with you" on the Goals page, and in Delta's
  answers about goals. Those someone works on too are also in "Goals this week"
  on Today, and in the morning brief.
- **Household has a copy** (`HouseGoals` gives each person their part). It follows
  the goal, and goes when it's dropped or deleted, 30 days after it's done, when
  sharing stops, or when the owner leaves.
- **Limits:** the others need permission to see lists in Household. They can't
  rename a milestone, remove one, or change the goal itself. Nobody is notified
  when a goal is shared or a milestone is marked.

### Giving someone a connector

A mailbox, a calendar by its iCal address, a Google account, Google Calendar,
Garmin and Monarch each have a sign-in of their own, so they can move to the
person's own workspace (`HandOver`, `hand-over.js`).

1. On the connector's card: "Give to someone". The workspace that had it stops
   reading it at once, without signing it out.
2. It waits in Household, encrypted, and nothing there reads it. "Take back"
   and "Delete" are on Household's Connectors tab.
3. The person finds it on their own workspace's page, as "Ready for you", and
   connects it. A mailbox or an iCal calendar is tried first.

A new mailbox or iCal calendar added to Household can be someone's from the
start ("For"), so that nobody else's Delta ever reads it.

- What passes is sealed from one workspace to the next: no Delta and no browser
  can open it. Household itself can, for as long as it waits there.
- A member's device may ask Household only for what waits for them.
- **Limits:** what the first workspace already read stays there. Nothing tells
  the person that something waits: they have to be told. The message bridge
  can't be given: it has one person's texts.

## Accounts and access

### Inviting someone

1. Jordan adds a person: their name, daily token limit, and what they may do.
2. Host creates their Delta, and Jordan gets a single-use link to pass on.
3. Robin opens it, chooses a username and password, and sets up encryption.
4. Robin pairs their phone from their own Settings. The Household workspace
   is already connected.

### What Jordan can do

| Jordan can | Jordan can't, in Delta |
| --- | --- |
| Add and remove people | Read their chats, memory or private items |
| Set token limits and see total use | See what the tokens were used for |
| Choose what each person may do in Household | See or change their connectors (Jordan can offer one, and they take it) |
| Update and restart the server | Sign in as them |

Access to Household is set by area: home control, locks and doors, shopping,
lists, calendars, money. Each is off, see, or change.

### A workspace of your own on their server

Someone else on the server can have workspaces there too, for their own mail
and calendars. They make them themselves, from the set up guide or Settings →
Workspaces.

- **Host does it, for them alone.** Their Delta leaves the request in its own
  folder. Host checks that a device they approved signed it, against their own
  encryption ID, and takes only create, start, stop and remove, of their own
  workspaces. Nothing about the server.
- On the machine it's called `robin.personal` (service, folder), so everyone
  can have a Personal. Its service reads its own folder, the model key and the
  plan with the limits, and nothing of anyone's Delta.
- Jordan sees neither its name nor what's connected in it. The services and
  folders are visible to whoever has Windows administrator access.
- It uses the server's model key, which its page never shows. That counts in
  Robin's daily limit, together with Robin's Delta. With a key of its own it
  counts in nobody's.
- Removing Robin removes the services, and keeps the data with the rest of
  theirs.
- After Robin resets encryption: `Delta.Agent.exe host --repin robin`.

### Limits people should be told

- **Whoever has Windows administrator access can open anyone's files on the
  server.** Sealed content is the exception. The invitation says this.
- **A password reset from the server would let an administrator in.** So a
  forgotten password is reset from the person's own paired phone. The server
  command stays as the last resort. It signs out their sessions, and every
  device of theirs is told.
- **Unsharing stops future access.** It can't take back what someone saw, or
  what their Delta said about it in a chat.

### Removing someone

Their devices are signed out, and they can export their data first. What they
moved to Household stays, and their mirrors go. Their folder is kept for 30
days and then deleted, once Jordan confirms.

## Room devices

Voice devices and old phones left in a room are the house's: everyone who
shares it can use them as themselves. (With one person, they work as
[presence.md](presence.md) says.)

- **When nobody's known, it's a guest.** They're paired with Jordan's Delta,
  whose guest agent answers. It has nothing of anyone's, and reaches the house
  through Household.
- **"It's me"** comes from any member's phone. Everyone's phone is asked, and
  whoever taps is answered by their own Delta, until it's quiet for 5 minutes.
  The last to say so counts.
- **"Always mine"** is a person's own choice, on their own website. Jordan can't
  set it for Robin: Robin's things would then be said to whoever is in that room.
  The others see whose it is.
- **"Only you are home"** works for whichever member is alone, going by their
  name in Home Assistant. Each can turn it off for themselves. They need to be
  allowed to see the home in Household.
- **"Guests are over"** is one switch for everyone who shares the house. The last
  to say so counts, and the others' Deltas have it within seconds.

How it works (`Rooms`, `FrontDoor.AskAsync`):

1. The door asks Jordan's Delta whether the token is a shared device's.
2. It asks each Delta whether it's its person there, saying which device but not
   what was asked. Only the Deltas of those who share the house say yes.
3. It passes the question to that one, which checks again. **So what Robin asks
   never goes through Jordan's Delta.** The other Deltas are told only that
   someone else is using it.

- A Delta that doesn't answer says nothing, so its person is a guest meanwhile.
- **This differs from the first design**, where the devices belonged to Household.
  Whose a device is stays with each person's Delta, so nothing shared can decide
  that someone is Robin.
- **Limits:** without Jordan's Delta, shared devices don't answer anyone. Only
  Jordan can pair one. Whoever speaks at a claimed device is taken for the person
  who claimed it.

## Moving what's there

These go from Jordan's Personal workspace to Household:
- the Home Assistant connection, with home control, the checks on the house,
  who's home, and the playbooks that are about nothing but the house;
- the shopping list, with its history, so "buy again" still works;
- the lists Jordan picks;
- the shared calendars Jordan picks;
- the facts about the house that Jordan picks.

Jordan sees the list first and chooses. Each database is backed up before the
move, and the same choice can be run again without making duplicates.
Personal keeps everything else. The phone may hold offline changes to things
that moved, so the old ids keep working.

How it goes (`HomeMove`, `home-move.js`), led by Jordan's browser over the
sealed setup channel:
1. Personal says what it has, and Jordan picks.
2. Personal packs what was picked and seals it for Household alone. Home
   Assistant's token is in it, so neither Delta nor the browser can open it.
3. Household tries it from where it runs, copies its database and settings to
   `database-backups`, and takes it.
4. Personal lets go of what was taken, and remembers where each thing went.
   It keeps Home Assistant's token only if something it reads is still there.

Until step 4 it's in both, so stopping halfway loses nothing. An item changed
while it was moving stays in Personal, and moving again brings it. Reminders
never move: they're for whoever asked. A playbook that uses the house *and*
something of Jordan's own (sends a text) stays, and can't use the house any
more; the dialog names it first. A phone's change to something that moved
reaches Personal, which answers where it is now, and Delta sends it on. Once
the shopping list is Household's, something to buy that Delta finds in Jordan's
texts becomes a to-do of Jordan's, because everyone sees the list. Moving back
isn't built.

### Facts about the house

Household keeps them in a table of its own (`HouseFacts`), and they go to each
member's Delta like its other records, so a Delta still knows them while
Household can't be reached. They're in the *lists* area: whoever may see the
lists sees them, and whoever may change the lists may change them. A pinned one
is always in both Deltas' minds; the rest come up when they matter. They're in
the briefs (pinned ones) and in what the phone knows offline, too.

- What Delta knows about Jordan is in Jordan's own Delta, not in Personal, so
  these aren't part of moving the home. Jordan picks them in the Notebook, under
  About you. Each is let go of once Household has it.
- In chat, "remember that the shutoff is behind the stairs" goes to Household
  (`rememberForHouse`). What's about a person, or unclear, stays private.
- Changing one needs Household to be connected. Offline changes are to your own
  facts only.

`DefaultWorkspace` becomes two settings: where a person's own things go, and
where the house is. The home, weather and errands calls use the second.

## Setting it up

For people who have never set anything like this up. The guide (Settings →
Set up guide, `setup.js`) shows one step at a time, in plain words, and does
the technical parts itself.

- **Who is Delta for?** "Just me" or "My household" comes first. It's kept in
  `settings.json` (`usedBy`), and can change later in Settings → Your
  household. An install that already has a house is a household's.
- **The steps:** your name, the recovery key, the Claude key, getting Delta
  ready, then for a household what you share and who lives with you, then the
  phone. What's done is read from what's there (`/setup/progress`), so a step
  that's done is skipped, and leaving and coming back loses nothing. Going
  from one person to a household shows only what's left.
- **Getting it ready** (`places.js`): each workspace is created by Delta
  Host, approved, set to Open with Act after asking, and given the Claude
  key, with nothing to compare or type. Pressing Start again carries on from
  where it stopped.
  - *Approved without comparing:* only a workspace Delta Host lists on this
    same server. The website the person is using comes from that server too,
    and the workspace is Open to Delta anyway. One on another computer, and
    every phone and browser, is still compared.
  - *The key* goes from Delta to the signed-in browser of whoever runs the
    install, as it already does to their phone, and on to the workspace
    sealed for it.
  - Settings someone has already chosen are never loosened: it says which
    page to change them on.
- **Inviting someone** asks for a name, and "The usual" (home control,
  shopping, lists; not locks, calendars or money) or "Let me choose". The id
  and the daily limit are under More options.
- **Someone invited** gets their own short guide: name, recovery key, the
  home (which connects by itself), the phone, and a space of their own if
  they want their mail or calendar read.

## Build order

Each stage ends with its tests passing. Deploys only after asking. **Robin
isn't invited until H3 is done**, because without Household their account
would be nearly empty.

- [ ] **H1. The door and a second person.** The front door, accounts that
  aren't the admin, a Delta per person, Host and updates covering all of
  them. *Try: sign in as two people in two browsers; neither sees the
  other's chats, and each other's tokens are refused.*
  - [x] The door, a Delta that belongs to a person, tokens, sign-in, pairing
    and the invitation link (`src/Core/Delta.Agent/Door`; `DoorProcessTests`
    runs two Deltas and a door as real processes).
  - [ ] Delta Host adds and removes a person: the folder, service, account
    and permissions, the door's service, and moving Delta behind it. Built
    (`Host/PeopleHost.cs`) and tested with processes in place of services;
    not yet tried with real Windows services.
  - [ ] Updates, Setup and `install-service.ps1` cover the door and every
    Delta, and put them all back together, with their databases, when one
    fails. Built (`Installing/EveryDelta.cs`) and tested with processes in
    place of services; Setup and the script not yet run.
  - [x] Settings → Your household, the daily limits, and a setup guide without the
    steps that are for whoever runs the server. A limit is in the door's plan,
    which only Host changes; it covers everything a person's Delta asks of
    Claude, and is checked where the client for the key is made
    (`DailyLimit.cs`, `ModelSelection`), once a turn, so the turn that reaches
    it finishes. People sharing a browser have separate keys in it. Tried in a
    browser with processes in place of services.
  - [x] A forgotten password is reset from the person's own phone
    (`PasswordReset.cs`): behind the phone's screen lock, and signed by its
    approved key once encryption is set up, so a stolen token isn't enough.
    The server command does the same as a last resort
    (`--Delta:Person=<id>` for another person). The app's page builds; not
    yet tried on a phone.
- [x] **H2. Household has members.** One link, position and set of
  permissions per member; the two default workspaces. *Try: both Deltas show
  the same list, and turning off an area removes it from one.*
  - [x] A link, a position and a set of permissions per member, enforced by
    the workspace (`MemberAccess`, `MemberLinks`; `HouseholdMembersTests` runs
    two Deltas and the workspace they share). The permissions are in the
    workspace's signed settings (`members`), so only a device of whoever runs
    it can let a member into more. A member's Delta gets nothing until a
    device of theirs has set the workspace to Open there too. A member
    can also be connected by hand, with `workspace --name household pair --member <id> --hub
    <their Delta>` when Household isn't on their Delta's server; `members` lists them and `remove-member <id>` ends one.
  - [x] The two default workspaces: your own things (`DefaultWorkspace`),
    and the house (`HouseWorkspace`, chosen in Settings → Delta → Where things
    go; until it is, they're one). `WhereThingsGo` says which is whose:
    shopping and home control are the house's, and everything else is the
    person's own and never goes to the house unasked. Nothing moves when it's
    chosen: that's H3.
  - [x] The permissions in Settings → Your household, signed by Jordan's browser into
    Household's settings, and Household connected by itself when someone is
    invited (`HouseholdShare`, `household.js`). Robin's browser makes the
    pairing code once their encryption is set up; Jordan's Delta collects it
    from Robin's, at the address in the front door's plan, and gives it to
    Household, which takes it only for someone its signed settings name. The
    invitation carries Household's fingerprint, so Robin's browser approves
    that workspace and no other. Without it (another browser, or shared later)
    Robin compares it in Settings. Household has to be on the same server;
    one elsewhere is still connected with `pair --member`.
- [ ] **H3. The home moves in.** Home Assistant, shopping, lists, shared
  calendars and house facts; "shared" shown on items; who a notification is
  for. *Try: Robin adds milk, and Jordan checks it off at the store with no
  signal.* **Then invite Robin.**
  - [x] Moving the home: Home Assistant, shopping, and the lists and calendars
    Jordan picks.
  - [x] House facts: Household keeps them, and both Deltas read them.
  - [x] "Shared" shown on items, and who a notification is for.
- [ ] **H4. Sharing one thing.** Moving and mirroring to-dos and notes, note
  commands, who does it, private-when-unclear, "Hide from". *Try: share a
  to-do that came from mail; Robin sees the task and nothing of the email.*
  - [x] Who does it: one person, either, or both.
  - [x] Moving and mirroring to-dos and notes.
  - [x] Private when it's unclear whose something is.
  - [x] "Hide from" for deliveries and plans.
  - [x] "Hide from" for to-dos, notes and shopping made in Household.
  - [x] Hide from, and share with, some of the people at home.
- [ ] **H5. Robin's own sources.** Their mail and calendars; shared trips,
  deliveries, people, goals and money.
  - [x] A workspace of their own on this server, for their mail and calendars.
  - [x] Giving someone a calendar, or a mailbox or other connector, that whoever
    runs the server connected.
  - [x] Sharing their own calendars with Household, one by one.
  - [x] Sharing a trip or a plan, with who's going too.
  - [x] Sharing deliveries, all together or one by one.
  - [x] Sharing people and birthdays, one by one or several at once.
  - [x] Sharing goals, to see or to work on together.
  - [x] Money: accounts one by one, and the budget.
  - [x] Hiding one transaction from someone, with totals that say some are
    hidden.
- [x] **H6. Room devices know who's asking.**

H1 and H2 are the largest, and little is visible until H3.

## Tests that must always pass

1. A token for one person is refused by another person's Delta.
2. A record a member may not see never reaches their Delta's database.
3. A mirror contains only the fields its kind may share.
4. Nothing goes from a private workspace to Household without a rule, the
   person's words or their tap behind it, and the change log says which.
5. A hidden item isn't in the other person's pages, chat, search, brief,
   notifications or totals.
6. Moving an item keeps changes that were made to it offline.
7. A failed update leaves every service on the same version.

## Not planned

- Children's accounts, with rules set by a parent.
- One Delta serving several separate households.
- Messages between people through Delta. Sharing an item isn't a chat.

## To decide

1. **Can an unclaimed room device read or add to the shopping list?** Decided:
   it may add, not read, as anyone in the house could ask, visitors included.
2. **Robin's texts.** The message bridge gives texts to one workspace. Robin's
   phone would need its own bridge, or go without. For now it goes without.
3. **Money.** Decided: Household gets a copy of the accounts each person picks,
   and everything else stays private. The budget covers all accounts, so it's
   shared whole or not at all.
4. **How much an extra Delta costs to run.** Just started and empty, about
   210 MB of memory, and 70 MB for the door. It grows with use. Tokens for its
   background jobs aren't measured yet: that needs a model key and a few days,
   before setting Robin's limit.
