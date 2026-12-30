# Passkeys: signing in without a password

Status: **K1 is built (`Passkeys.cs`, `js/passkeys.js`), 2026-12-29. K2 is not**
(see [Build order](#build-order)).

A person signs in to Delta's website with their fingerprint, face or PIN.
The password stays, and so does resetting it from the phone
([pairing.md](../operations/pairing.md#the-website-and-its-account)).

The examples use Jordan, who runs the install, and Robin, Jordan's partner
([household.md](household.md)).

## What people see

- **Adding one:** Settings → Devices and encryption → Passkeys → **Add a
  passkey**. Delta asks for the current password, then the browser asks for
  the fingerprint, face or PIN.
- **Signing in:** a **Use a passkey** button on the sign-in page. The browser
  also offers the passkey in the username box. No username is typed.
- **Looking after them:** each passkey is listed with its name, when it was
  made and last used, and whether it's synced. It can be renamed or removed.
- **Being told:** adding a passkey notifies the person's devices, as a
  password reset does.

The phone app and the desktop app don't change: they pair, and have their own
tokens. The phone's *browser* can use a passkey like any other.

## Where they work

Browsers allow passkeys only over HTTPS, and only for a domain name.

| Delta opened at | Passkey | Password |
| --- | --- | --- |
| The public address, `https://delta.example.com` | Yes | Yes |
| The home address, `http://<server>:5180` | No | Yes |
| `http://localhost:5180`, on the server itself | Only one made there | Yes |

- Where they can't work, the buttons are hidden and Settings says why.
- A passkey belongs to the address it was made at. If Delta's domain changes,
  everyone signs in with their password and adds a new one.

## Decisions

| | |
| --- | --- |
| **The password stays** | It's the only way in at the home address, and the way back when the domain changes |
| **Adding one needs the current password** | Otherwise a browser left signed in could be turned into lasting access |
| **The fingerprint, face or PIN is always required** | A passkey stands in for the username and the password, so holding the device isn't enough |
| **Any passkey provider is accepted** | Delta doesn't ask what made it (no attestation) |
| **A password reset keeps passkeys** | Forgetting a password says nothing about them. The notification says how many there are and where to remove them |
| **A new browser still needs approving** | A passkey signs in. It doesn't open what workspaces seal ([sealing.md](sealing.md)) |

## How it works

### Data

A `Passkeys` table in each person's own database: the credential's id and
public key, its name, the domain and origin it was made at, its signature
counter, whether it's synced, and when it was made and last used. Delta never
has the private key.

### Endpoints

| | |
| --- | --- |
| `POST /api/account/passkeys/options` `{current}` | *Website.* Checks the password; what the browser needs to make one |
| `POST /api/account/passkeys` | *Website.* Saves the new passkey |
| `GET /api/account/passkeys` · `POST …/{id}/name` · `DELETE …/{id}` | *Website.* List, rename, remove |
| `POST /api/login/passkey/options` | *Signed out.* A challenge |
| `POST /api/login/passkey` | *Signed out.* The signed challenge; sets the session cookie, as `/api/login` does |

Failed attempts count toward the same lockout as wrong passwords.

### Which address is Delta's

Delta has no setting for its public address, and shouldn't believe the
`Host` header. So the origin is kept with each passkey when it's made, by
someone who is signed in and gave their password. Signing in has to match
that origin and domain exactly.

### Behind the front door

A password sign-in says a username, so the door can ask whose it is. A
passkey sign-in starts with nothing, and only the finished answer says which
passkey was used.

1. **The challenge** comes from whichever Delta answers, usually Jordan's. It
   holds the time and random bytes, authenticated with a key made from the
   door's key, which every Delta behind it has. With no door (as K1 is
   built), Delta uses a key it makes each time it starts.
2. **The answer** carries the passkey's id. The door asks each Delta "is this
   yours?", as it does for usernames (`POST /door/passkey`), and passes the
   answer to the one that says yes. If none does, it goes to Jordan's Delta
   and is refused there.
3. **That Delta checks everything itself:** that the challenge is real, under
   5 minutes old and not used before, then the origin, the domain, the
   fingerprint/face/PIN flag and the signature.

A passkey belongs to one Delta, so that Delta alone can remember which
challenges were used. It keeps them in memory, and refuses any made before it
last started.

The passkey's user id is random. It isn't `robin`, since browsers and
password managers store it.

### Checking the signatures

Use the **Fido2** package (`fido2-net-lib`). .NET 10 has passkey support, but
as part of ASP.NET Core Identity, and Delta has its own accounts. Writing
the parsing and signature checks by hand isn't worth the risk. It's 4.3.3,
under the MIT licence. Delta takes ES256 and RS256 keys.

The signature counter is recorded, and a drop is logged rather than refused:
synced passkeys often report 0 every time.

## Limits people should be told

- **A synced passkey is as safe as the account that syncs it.** Google
  Password Manager, iCloud Keychain and other password managers copy passkeys
  between devices. Someone who gets into that account and past its own checks
  could sign in to Delta. A passkey kept on one device, or a security key,
  avoids that.
- **Whoever administers the server can still get in**, as they can by
  resetting a password ([household.md](household.md#limits-people-should-be-told)).
- **Removing a passkey doesn't sign out browsers** that already used it. Those
  are removed under Your devices.

## Build order

- [x] **K1. One person.** The table, the endpoints, Settings and the sign-in
  page. Tried in Edge with its virtual authenticator on `localhost`; not yet
  with a real fingerprint or at a public address. *Try: add a passkey at the public address, sign out, and sign in with
  a fingerprint.*
- [ ] **K2. Behind the door.** The shared challenge, and finding whose passkey
  it is. *Try: Jordan and Robin each sign in with a passkey in the same
  browser.*

Until K2, only whoever runs the install can add a passkey. Behind a door,
Robin's sign-in would be sent to Jordan's Delta and refused, so Robin's
Settings say passkeys don't work for that account yet.

## Tests that must always pass

1. A passkey for one person never signs in as another, through the door or
   straight to a Delta.
2. A challenge works once, and not after 5 minutes, after a restart, or when
   Delta didn't make it.
3. An answer made at another origin or domain is refused.
4. An answer without the fingerprint, face or PIN is refused.
5. A passkey can't be added without the current password, or from a paired
   device's token.
6. A removed passkey stops working at once.
7. The password still works with passkeys set up, and at the home address.

The .NET tests use a passkey made in software. The website is tried in
Chromium with its virtual authenticator on `localhost`. A real phone and the
public address are tried by hand before release.

## Not included

- **Signing in with Google.** It needs a Google Cloud client for each install,
  and the internet.
- **Accounts with no password.** The home address needs it.
- **Unlocking encryption with a passkey.** Some passkeys could (the `prf`
  extension), but approving a browser from another device works everywhere.
