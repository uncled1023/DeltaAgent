# Updates

Delta keeps its devices up to date: the desktop app (`Delta.exe`), the workspace for another computer (`DeltaWorkspace.exe`),
and the phone app. Delta's server is updated from a GitHub release by Delta Host (Settings → Overview) or Delta Setup, or
from the repository by `install-service.ps1`.

## The server

Everyone's Delta on a server, the front door and Delta Host run from one app folder, so a new version goes in for all of
them or for none:

1. The new version is made ready beside the old one while Delta still runs.
2. Host stops, and each Delta is asked whether it answers. Then the rest stop, and the folders are swapped.
3. Everyone's Delta starts, then the front door. Each upgrades its own database first, keeping a copy in its
   `database-backups\`.
4. Whoever answered before has to answer again: within 60 seconds, or 3 minutes with Setup. One that was broken before
   doesn't hold up the rest. (Host's own updates always need Delta itself to answer.)
5. If one doesn't, all of them stop, the old version goes back, and so does every database upgraded since step 3, from
   its copy. The upgraded one is kept beside it (`delta.db.undone-<time>`). Anything said to a Delta that had upgraded,
   in the minutes before it was put back, is only in that file.

The workspaces on the server are updated after that, and their databases aren't put back. `install-service.ps1` leaves
them for Settings → Overview → Delta Host → Update them.

## The key

Each install of Delta makes its own **update key** (`install-service.ps1` runs `Delta.Agent.exe updates init`, once):

- The private half sits in `updates-private\update.key` under Delta's data folder. Only Administrators and SYSTEM can read
  it, and the Delta service can't, so even a Delta that was broken into can't sign a build.
- The public half sits in `updates\update.pub`. Devices get it from `GET /api/updates/key`.

A device remembers the key the first time it checks, and again whenever it's paired (pairing again forgets the old one).
After that, it only takes builds signed with that key.

## Publishing

`publish-updates.ps1`, run as an administrator on Delta's server (no switches means all three):

1. It raises the version in the project: `<Version>` for the desktop and workspace apps, and the version code plus
   `<ApplicationDisplayVersion>` for the phone (each goes on from its last one, a release included).
2. It builds the app.
3. It runs `Delta.Agent.exe updates publish <desktop|workspace|phone> <file> <version>`. That copies the file to
   `updates\<component>\<version>\` and writes a `manifest.json` (component, version, file, size, SHA-256, when) and its
   ECDSA P-256 signature `manifest.sig`.

A build is refused unless its version is higher than the newest one published. The last three are kept.

Commit the version changes along with the change they ship.

## Getting them

Any paired device can call these (a workspace uses the same paths under `/api/spoke/updates/`):

| | |
|---|---|
| `GET /api/updates/key` | the public key |
| `GET /api/updates/{component}` | `{manifest, signature}` of the newest build |
| `GET /api/updates/{component}/file` | the file (range requests work) |

The device checks the signature against the key it remembered, that the manifest is for itself, and that the version is
higher than the one it runs. It downloads the file, then checks the size and SHA-256 before it uses it.

## On each device

**The desktop app** checks a minute or so after it reaches Delta, then every 6 hours. You pick how updates go in, under
Settings → Updates:

- **By itself** (the default): a new build goes in once Delta isn't in use (no panel open, nothing going on, nothing full
  screen). Where Windows would have to ask first (see below), it waits for you as **When I say** does instead of asking
  out of nowhere.
- **When I say**: a tray notice appears, plus an "Update to x" item in the menu and in Settings.
- **Never**.

To put a build in, the app starts the downloaded build with `--apply-update` and quits. The new build:

1. Waits for the old app to end.
2. Keeps the old app as `update\Delta-previous.exe` (in your own folder, removed once the new one has started).
3. Copies itself into place. Where you can't write `Delta.exe`'s folder (`Program Files`, say), it asks Windows first:
   a copy of itself started as administrator (`--put-file`) does the copy and nothing else. Say no and nothing changes;
   the update is offered again.
4. Starts itself with `--updated <version>`.

The new app writes `update\ok-<version>` once it reaches Delta. If that doesn't happen within 3 minutes, or the new app
ends, the old one is put back and started, and that version isn't tried again. Newer builds still are.

**The workspace for another computer** (only when its keeper runs it) checks 30 seconds after it starts, then every 6
hours. Each workspace on the computer checks on its own.

By default a new build waits for your yes. The workspace tells Delta it's waiting (`needs` with kind `update:workspace`),
which shows in the settings check and alerts you once. Answer from any device under Settings → Workspaces → *name* →
Connectors → *name*'s program, using the `update-apply` op, sealed like every setup op. "Update by itself" (`update-mode`)
skips the yes.

To put a build in:

1. The downloaded build starts a copy of itself apart from the workspace's process tree, because stopping the workspaces
   would end it otherwise.
2. It lays the new program out (`updates\program-next`) and keeps the one installed (`updates\program-previous`), both
   in the workspaces' own folder.
3. It stops every workspace on the computer and copies the new program into the folder Delta Setup installed it in.
   Where only an administrator can change that folder, Windows asks first, before anything stops: a copy of the program
   started as administrator (`put-program`) stops the workspaces and copies, nothing else. Say no and nothing changes;
   the update is offered again. "Update by itself" doesn't apply there: it waits for your yes, since Windows asks at that
   computer.
4. It starts each workspace again.

If none reaches Delta within 3 minutes, the one before goes back and the version is marked failed.

**The phone app** checks when it comes to the foreground, at most every 6 hours, and from Settings → Updates. Android won't
let an app install itself, so a ready build shows a quiet notification with an **Install** button. That opens Android's
installer, which asks you to confirm. The first time, it also asks you to allow Delta to install apps
(`REQUEST_INSTALL_PACKAGES`). The APK is signed as the installed one is, so Android takes it as an update.

## The first time

Installing, and moving a program to another folder, is Delta Setup's ([install.md](install.md)); updates only replace
the program where it is.

Devices from before this change don't have the updater yet. Each needs one last update the old way: the GitHub releases
for the desktop and laptop apps, and `src/Interfaces/Phone/build.ps1 -Install` for the phone. After that, Delta serves them.
