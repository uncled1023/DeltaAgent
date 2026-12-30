# Pairing: who may talk to whom

Delta, the service on the home server, is the hub. It alone holds the
credentials for Home Assistant, the Anthropic API, the mail accounts, Google
Maps and the message bridges. Nothing else gets them. Delta's website, signed
in with the admin account, is where everything gets paired. Every client has
its own credential and can be removed on its own:

```
                       website (admin account) ── pairs and removes devices
watch ──signed (key from pairing)──▶ phone app ──device token──▶ Delta ──HA token──▶ Home Assistant
                                                                  │ ──API key──▶ Claude
                                     DeltaBridge ──bridge key──▶  │ ──passwords──▶ mail (IMAP)
                                                                  └ ──key──▶ Google Maps, ...
```

## The website and its account

Delta serves its own website at its address (`https://delta.example.com`, or
`http://<server>:5180` at home).

- **First visit:** with no account yet, the website asks you to create one (a username and a
  password of 8 or more characters). This works like Home Assistant's onboarding: whoever reaches it
  first creates the account, so do it right after installing. After that, setup is closed.
- **Afterwards:** the website asks you to sign in. Each sign-in is a session of its own, listed under
  **Settings → Devices and encryption**, with the devices, where any of them can be signed out. A session unused for 30 days
  ends.
- **Passkeys:** at the HTTPS address, **Settings → Devices and encryption → Passkeys** adds one, so you can
  sign in with your fingerprint, face or PIN. The password keeps working. See
  [passkeys.md](../architecture/passkeys.md).
- **Pages:**
  - **Chat:** the orb and the conversation.
  - **Settings:** the account (sign out, change password), paired devices and codes for new ones,
    signed-in browsers, Delta's model, briefing times, message bridges, mail, and today's usage.
- **Forgot the password?** In the Delta app on your phone, open **Settings → Reset your password**. It
  asks for the phone's screen lock, then sets a new one. With encryption set up, the phone has to be
  approved (your recovery key can approve it). Every browser is signed out, and your devices are told.
- **No paired phone?** On the server, in an administrator PowerShell, run
  `<apps>\app\Delta.Agent.exe reset-password` and type a new password. For another person's account add
  `--Delta:Person=<id>`. It signs their browsers out and tells their devices too. Only administrators
  can write Delta's data directory.

How a sign-in is protected:
- The password is stored as a PBKDF2-SHA256 hash (600,000 iterations) in `delta.db`.
- The session's token goes into an HttpOnly, SameSite=Strict cookie (Secure over HTTPS) that the
  page's scripts never see. Cookie requests must also send `X-Delta-Web: 1`, a header other sites
  can't add, so they can't act through your session.
- Ten failed sign-ins, pairing codes or tokens from one address lock it out for 15 minutes.
- The pages are served with a strict Content-Security-Policy and can't be framed.

Only signed-in website sessions can pair devices, or change the password with the current one. Your own
devices can also list, rename and remove devices, and your own phone or tablet can reset the password.

## Phone (or another device) ↔ Delta

1. **On the website:** Settings → **Pair a new device**. It shows a six-digit code, good for 10
   minutes and one device.
2. **On the phone:** Settings → Connection, check Delta's address, enter the code and tap **Pair with
   Delta**.
3. Delta returns a device token (`dlt_` and 43 random characters). The phone keeps it in Android
   secure storage and sends it on every call (`Authorization: Bearer …`). Delta stores only its
   SHA-256 hash, in `delta.db`.

The device appears under **Your devices** (Settings → Devices and encryption, on the website and the phone), with its
encryption key beside it: whether it can open what workspaces send, its fingerprint to approve it, **Rename**, and
**Remove**, which stops its token at once. A computer pairs as "Delta on <its name>"; a name you give it is kept.
**Unpair this phone** in the app does the same for itself.

How the codes are protected:
- A code is used up when it pairs a device.
- After 10 wrong codes, from anywhere, every code still outstanding is cancelled.
- The 15-minute lockout above covers code attempts too.

**Whose a device is** depends on what it pairs as. A phone, a tablet or a computer with the
[desktop app](../interfaces/desktop.md) (`pc`) is yours. Any other kind, like Home Assistant, is shared:
whoever asks there is a guest, and its token can only ask questions ([presence.md](../architecture/presence.md), "Who's asking").
An old phone or tablet left in a room pairs as `room`, also shared: its token can ask, fetch the wake word model and
unpair itself ([presence.md](../architecture/presence.md), "Room mode").

A Home Assistant token gets nothing from Delta. The phone no longer holds one, no longer talks to HA,
and has no HA settings. Delta tries HA's instant built-in commands itself (`HomeCommandsFirst` in
appsettings). Reminders go to `/api/home/remind`, and notes go through the sync journal's `todo.add`.
The update removes any HA token or HA setting an older version of the app had saved.

## DeltaBridge ↔ Delta

The bridge and Delta already share `<data>\bridge\bridge-key.txt`, which the bridge
creates. Delta uses it for the bridge's control API. The bridge now uses it in the other direction
too (`X-Bridge-Key`) to hand over messages. That key can only call `POST /api/texts`.

## Watch ↔ phone

The phone listens only to watches paired with it, and signs everything it sends them.

1. On the phone: **Settings → Watch → Pair a watch**. The pairing window stays open for 2 minutes.
2. On the watch, open Delta. An unpaired watch says *Not paired*. Press START, or hold UP and choose
   **Pair with phone**. The watch makes a random six-digit code, shows it, and sends it.
3. The phone asks *"Does the watch show 123 456?"* Tap **Yes, pair** and the phone makes a random
   32-byte key and sends it to the watch. The watch takes the key only while it's showing that same
   code.

From then on every message, in both directions, carries `seq` and `mac` (see
[protocol.md](../interfaces/protocol.md#signing)). Each side drops a message whose MAC is wrong, whose `seq` isn't
newer than the last one, or that has fields outside the protocol. The keys live in Android secure
storage on the phone and in the watch app's storage. **Forget** on the phone, or pairing again, ends it.

## Workspace ↔ Delta

A workspace (docs/workspaces.md) is added under **Settings → Workspaces → Add a workspace**, not with the devices. You give
its name, and the website shows a code made for that workspace only. On a laptop, DeltaWorkspace.exe's window takes it; on a
server, `Delta.Agent.exe workspace --name <name> pair --hub <url>`. A device's code can't pair a workspace, and a
workspace's code pairs only the workspace it was made for (not a phone, not another workspace). Delta names the pairing
after the workspace, and the workspace can register only under that name. A new code for a workspace that's already here
replaces its old pairing when it connects. Workspaces aren't listed under Your devices. Its token reaches only
`/api/spoke/*`, and only a workspace's token reaches those. On top of the token, it signs what it sends with its own key, which a device
approves (Settings → Workspaces, or Encryption on the phone). Removing it on the website ends the pairing and deletes what
it sent.

## Encryption keys (workspace content)

Each paired phone and signed-in browser also registers its own encryption keys with Delta, with a signature proving it
holds them. A key opens workspace content only after the owner key or an already-approved device approves it (Settings →
Encryption). Removing a device here unbinds its key; revoke it under Encryption. See [sealing.md](../architecture/sealing.md).

## Not there yet

Changing service credentials from the website: the HA token, mail passwords, the Messenger login.
