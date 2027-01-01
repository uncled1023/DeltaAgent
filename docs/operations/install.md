# Installing Delta's programs

**Delta Setup (`DeltaSetup.exe`) is the only thing that installs.** It installs Delta's server, the desktop app
(`Delta.exe`) and the workspace for another computer (`DeltaWorkspace.exe`). Those files, and the server's
`Delta-server-win-x64.zip`, are what a release carries. Setup downloads them and checks them against `checksums.json`.
They don't install themselves.

## What Setup does

For each part you tick, Setup asks where it goes, with a folder filled in:

| Part | Suggested folder | Who it's for |
| --- | --- | --- |
| Delta, on this computer (the server) | `C:\Program Files\Delta\app`, data in `C:\ProgramData\Delta` | the computer (Windows services) |
| Desktop app | `%LocalAppData%\Delta` | you |
| Workspace for another computer | `%LocalAppData%\DeltaWorkspace\app` | you |

Run again, Setup suggests where each part already is. Each card says whether it's up to date, going by the program's own version; one that is gets left alone unless it's all you ticked (**Reinstall**). It updates the part there, or moves it if you pick another folder: the program goes from the old one, and your settings and
workspaces stay. Only files Setup put in a folder are ever removed from it. That's for the desktop app and the workspace. To move the server, use `scripts/move-delta.ps1`, not Setup, which only updates it where it is.
A folder only an administrator can change (`Program Files`, say) says so under it. Windows then asks before Setup
copies anything there. Setup runs a copy of itself as administrator (`--elevated-copy`, `--elevated-delete`), and that
copy does the one copy or removal and nothing else. Everything else, such as shortcuts, starting with Windows and the
record below, stays yours. The server always needs an administrator.

Then it:

- **Records it** in Windows' list of installed programs (Settings → Apps: *Delta Desktop*, *Delta Workspace*,
  *Delta Server*), with its folder (`InstallLocation`) and version. That record is what *installed* means, for Setup and
  for the programs (`InstallRecord`, `src/Core/Delta.Shared/Installing`). The desktop app and the workspace are recorded
  for you (`HKCU`), and the server for the computer (`HKLM`). Removing a part from Settings → Apps runs the copy of
  Setup kept in its folder.
- **The desktop app:** puts in a Start menu shortcut and sets it to start with Windows, then starts it.
- **The workspace:** the downloaded `DeltaWorkspace.exe` lays itself out in a staging folder (`stage-program`: the
  program and the files it carries, its settings and the desks), which is copied in. Workspaces already set up stop
  first and start again from the new folder (`start-all`). Each workspace's data stays in
  `%LocalAppData%\DeltaWorkspace\<name>`, wherever the program is. With none set up yet, its window opens to set one up.
- **Delta's website** gets every part published (signed with Delta's update key) under Settings → Devices and security. A new Windows
  computer downloads **Delta Setup** from there, and a phone downloads the Android app.

Without a window: `DeltaSetup.exe --silent --desktop --desktop-dir "<folder>" --workspace --workspace-dir "<folder>"`.

## When a program is started before it's installed

- **Delta.exe** says it isn't installed and offers Delta Setup: the copy beside it or in another installed part's folder,
  else the release page. You can also run it from where it is without installing it.
- **Started from another folder while installed,** it offers to start the installed one. Setup updates or moves that.
- **DeltaWorkspace.exe** shows the same in its window. Opened from another folder while installed, it starts the
  installed one.
- A desktop app installed by an earlier `Delta.exe` itself (in `%LocalAppData%\Delta`, before there was a record) is
  recorded the first time it starts, not asked about. A workspace program an earlier Setup put straight into
  `%LocalAppData%\DeltaWorkspace` is moved to its own folder the next time Setup installs it.

## Updates

Once installed, each program updates itself in place from Delta (see [updates.md](updates.md)). Replacing its own files
isn't installing: the folder and the record stay as Setup left them, and only the version Windows shows changes. Where
the folder needs an administrator, Windows asks each time, and nothing goes in by itself.
