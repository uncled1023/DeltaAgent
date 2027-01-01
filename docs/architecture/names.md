# What things are called

The website, the phone app and Delta itself use the names on the left. The code, the HTTP API, the databases and most of
these docs use the ones on the right, which were kept so that installed apps, links and saved data go on working.

| People see | In the code | What it is |
|---|---|---|
| To-dos | loops (`Loops`, `/loops`) | What you owe someone, and what you're waiting on |
| Approvals | the actions queue (`/actions`) | What Delta is ready to do, once you say yes, and the time it blocked on your calendar |
| Memory | the Notebook (`NotebookPage`, `notebook.js`) | What Delta knows: past chats, facts, people, habits |
| Facts | About you facts (`ProfileFacts`) | Lasting facts Delta keeps in mind. Your name and addresses are Settings → About you |
| Past chats | memories, topics | What Delta keeps of a conversation once it ends |
| Habits | patterns | What you do regularly |
| Your rules | lessons, "How I work" | What Delta always or never does for you |
| Routines | playbooks (`/playbooks`), scheduled routines | Steps Delta follows when something happens, or at a time |
| Health | wellness (`wellness.js`) | Sleep, recovery, workouts |
| Space | workspace (`/workspaces`, `Delta.Agent.exe workspace`) | A separate place for some of your data, with its own connections, privacy and model |
| Connections | connectors | What a space reads and acts through |

Notes are what you save yourself, and goals are what you're working toward. Neither was renamed.

## Open or Sealed

A space is one or the other, and each place that lists spaces says which: an eye and **Open** (Delta can read what's in
it), or a lock and **Sealed** (Delta sees only an outline, and your own devices read the rest). The program that runs
spaces on a computer is still called Delta Workspace.

## Where the pages are

- **Every day:** Today, Chat, To-dos, Approvals.
- **Life:** Trips, Shopping, Packages, Money, Goals, Health.
- **Kept:** Notes, Memory.
- **Settings:** you and your household; your spaces; What Delta may do (by itself, routines, messages, your rules);
  Notifications; Claude and usage; Devices and security; History; and Advanced (desks, checks, what it learned).

The website's old addresses (`#loops`, `#actions`, `#notebook`, `#wellness`, `#usage`, `#history`) and the phone's
`delta://` links open the page that took their place.
