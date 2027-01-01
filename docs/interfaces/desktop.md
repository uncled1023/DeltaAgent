# Delta on your computer

`desktop/`: a small Windows app. Delta hovers over your windows in the corner of the screen, with a panel to type or
talk in. Built as stage P5 of [presence.md](../architecture/presence.md). It looks and behaves the same on every computer, the work
laptop included.

## Using it

- **Delta**: drag it anywhere; click it to open or close the panel; right-click for the menu. It leaves the screen while
  a game, a film or a presentation has it.
- **Ctrl+Alt+Space** opens the panel or closes it. If the panel is open and you're typing somewhere else, it takes you
  back to the panel. You can pick another shortcut in Settings.
- **The panel** is the website's chat: files, pictures, screenshots pasted in, and an answer that goes on after the
  connection dropped. The same conversation is on your phone and the website.
- **Talk**: press the microphone and speak. It stops when you do (1.3 seconds of silence, 2 minutes at most), writes down
  what you said and asks it. Esc cancels. The answer is written, not spoken.
- **The icon by the clock** is Delta's shape at its smallest. Windows 11 may keep it behind the ^ arrow: drag it out.
- **Settings** (right-click): the shortcut, stay on the screen, a dark background behind Delta (off), always move, hide
  from screen sharing (on), start with Windows (off), unpair.

"Hide from screen sharing" also hides it from screenshots, and from remote control programs that film the screen. Turn it
off if you use the computer that way.

## Getting it onto a computer

1. `src/Interfaces/Desktop/build.ps1` makes `src/Interfaces/Desktop/dist/Delta.exe`: one file, about 48 MB, with .NET in it (`-Small`: a few MB, for a
   computer that has the .NET 10 Desktop Runtime).
2. Install it with Delta Setup (`DeltaSetup.exe`, from the release or Delta's website: Settings → Devices and security). Setup asks
   where (`%LocalAppData%\Delta` to start with), adds it to the Start menu and to starting with Windows, and records it in
   Settings → Apps. In a folder only an administrator can change (`Program Files`), Windows asks first, and again each
   time it updates. Delta.exe started before it's installed says so and offers Setup, or runs from where it is
   ([install.md](../operations/install.md)). It isn't signed, so Windows may warn the first time: More info, then Run
   anyway.
3. On Delta's website: Settings, Pair a new device. Type the code in the panel.

Delta's server needs the matching version first (`panel.html`, `/api/hear`, the device kind `pc`).

Everything it keeps is in `%LOCALAPPDATA%\DeltaDesktop`: `settings.json`, its browser data, and `delta.log` (what went
wrong, never what you asked). To remove it: Unpair, turn off Start with Windows, quit, delete the program and that folder.

## How it's built

| Piece | What it does |
| --- | --- |
| `OrbWindow` + `web/orb.*` | Delta itself: a round window with nothing behind it, which never takes the keyboard. The page draws the shapes from the website's own `js/shapes.js`, built into the app, so Delta can also say it can't be reached |
| `PanelWindow` | Shows Delta's `/panel.html` (`js/panel.js`, the website's `chat.js`), so the chat is always the version Delta has now. Pairing, settings and "can't reach Delta" are the app's own pages (`web/local.*`) |
| `DesktopApp` | What each shows. The panel's page says what Delta is doing and how loud; the app passes it to Delta and the icon |
| `DeltaLink` | Pairing, and whether Delta can be reached (`/api/me` every 30 seconds). It doesn't use `/api/events`: Delta takes that for the phone |
| `Ears.cs`, `scripts/listen.py` (server) | Speech to text that stays loaded ([voice.md](voice.md), "The desktop app") |

**The token** is encrypted with the Windows user's own key (DPAPI). The app adds it to requests to Delta's own `/api/`, and
to nothing else (`DeltaAddress.MayHaveToken`); no page ever has it. Plain http works only for an address at home. Links
open in your own browser. Only Delta's page may use the microphone, and only while the panel is open. Only the app's own
pages may pair, or change settings.

At rest it costs about a tenth of one processor core (a 2016 server's) and 220 MB.

## Trying it without Delta

A debug build reads two environment variables: `DELTA_DESKTOP_HOME` (another folder, to run beside an installed one) and
`DELTA_DESKTOP_BROWSER` (arguments for WebView2, such as `--remote-debugging-port=9333
--use-fake-device-for-media-stream --use-file-for-fake-audio-capture=question.wav`). Use this and not WebView2's own
variable, which it ignores in a program run as administrator. `dotnet test src/Interfaces/Desktop/Delta.Desktop.Tests` covers what needs
no window.

## Not in this version

Notifications and Delta coming to the computer you're at (P4), spoken answers, handing it selected text from another
program.
