# Notes, reminders, history and glance (Phase 4)

## On the watch

The hold-UP menu has:
- **Tell me more:** next part of the reply on screen, when there is one.
- **Save as note:** saves the reply on screen to HA's Notes list. A
  "Saved to Notes" toast confirms it.
- **New note:** say the note after the buzz.
- **Remind me:** say what and when, e.g. "call mom at 5 pm" or "in 20
  minutes take the bread out".
- **Quick questions:** the four fixed questions. Opens on top of the Actions
  menu, so BACK goes back one level.
- **History:** your last 10 exchanges, newest first. Pick one to read it
  again. BACK goes back one level here too.
- **Listen on open** (on by default): the app starts listening as soon as
  it opens, once per launch. Connect IQ apps can't be assigned to a Hot Key
  on the fr955. The quickest path is to move the Delta glance to
  the top of the glance list, then go watch face → DOWN → START → speak.
- **Ping phone.**

After a note or reminder is saved, the watch shows a short toast ("Note
saved", "Reminder tomorrow 9:00 AM") and goes back to the home screen. The
entry is still in History.

Plain **START** understands notes and reminders too: "remind me to … at …",
or "take a note …" / "note to self …".

The **glance** in the widget loop shows the latest exchange on one line. In
the simulator it uses about 6 kB of its 60 kB budget, because only
`DeltaApp`, `History` and `DeltaGlanceView` are glance code. All
the logic lives in `Assistant`, which only loads in the full app.

## Where things go

- **Notes:** HA Local To-do list **Notes** (`todo.notes`). The phone puts a
  `todo.add` entry in its sync journal, and Delta calls `todo.add_item`, now
  or once it can be reached. Items longer than 250 characters keep the full
  text in the description.
- **Reminders:** the phone parses the time and sets the reminder itself
  (see [phone-control.md](phone-control.md)):
  - **Within a day:** a labelled alarm.
  - **Later:** a notification at the time.
  - **Always:** an item with the due time in the Local To-do list
    **Reminders** (`todo.reminders`), through the sync journal
    (`reminder.add`).

  The watch toast says "Reminder" and when.
- Both lists are exposed to Assist, so you can ask "what are my notes?".

## Reminder times

`ReminderParser` is deterministic: it doesn't use the LLM, so reminders are
reliable. It's unit-tested in `src/Interfaces/Phone/Delta.Phone.Tests`, with 25 cases.
- **Relative:** "in 20 minutes", "in an hour and a half", "in half an
  hour", "in 1 hour 15 minutes", "in five minutes".
- **Clock:** "at 5 p.m.", "at 5:30", "at 17:45", "at noon", "at midnight".
- **A bare "at 5":** means the next 5 o'clock (5 PM if it's 3 PM now). On a
  future day, 1–6 means afternoon.
- **Days:** "today", "tonight" (8 PM), "tomorrow" (9 AM), "tomorrow
  afternoon", "this evening" (7 PM), "on Friday", "Monday at 8 a.m.".
- **No time recognised:** the watch says so and gives examples.
