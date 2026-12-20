# Sealing: end-to-end encryption for workspace content

Workspaces ([workspaces.md](workspaces.md)) send two things for each result:
a cleaned part Delta's model may read, and a **sealed** part only the
user's devices can open. Delta stores and relays the sealed part as
ciphertext. It has no key that opens it, so no server code can put sealed
text into a prompt.

The code is in `src/Core/Delta.Agent/Sealing/` (the format, Delta's key
directory and store), `wwwroot/js/seal-core.js` and `seal.js` (the website),
and `src/Interfaces/Phone/Delta.Phone/Sealing/` (the phone, which compiles in the same
`SealFormat.cs` and `SealedTripwire.cs`).

## Cryptography

P-256 everywhere, because WebCrypto, the Android Keystore and .NET all have
it:

- **ECDH** to wrap content keys for each device, **ECDSA** (SHA-256, raw
  `r‖s` signatures) for every signed statement.
- **HKDF-SHA256** to derive wrapping keys, **AES-256-GCM** for content and
  wraps.
- **Key commitment:** `HMAC-SHA256(contentKey, "delta-key-commit-v1")`, so
  one ciphertext can't open to two different texts under two keys.

Public keys are SPKI DER in base64url. Times are UTC round-trip strings.

## Keys

- **Device keys.** Each device has an agreement key and a signing key. On
  the phone they're in the Android Keystore, and the app can't read them
  (key agreement there needs Android 12). In a browser they're
  non-extractable WebCrypto keys in IndexedDB. A key's id is the first 22
  characters of base64url(SHA-256(`delta-key-v1\n{agreePub}\n{signPub}`)).
  Its **fingerprint** is the first 20 hex characters of the same hash, in
  groups of 5. People compare fingerprints before approving.
- **Owner key, which is also the recovery key.** It's made once at setup
  and signs the first device. The public half is Delta's root of trust. The
  private half is shown once as 55 base32 characters (11 groups of 5,
  including a 2-byte checksum, so typos are caught) and then forgotten. It's
  used again only to approve a device when every other device is lost.
- **Encryption ID.** A fingerprint of the owner key. Every device shows it,
  and they should all match.

## Statements (UTF-8, `\n`-separated, signed)

| Statement | Fields | Signed by |
| --- | --- | --- |
| `delta-enroll-v1` | keyId, agreePub, signPub, name, at, by | the owner, or an approved device |
| `delta-revoke-v1` | keyId, at, by | the owner, or an approved device |
| `delta-register-v1` | keyId, deviceId, at | the device itself (proof it holds the key) |
| `delta-workspace-v1` | name, signPub, at, by | the owner, or an approved device |
| `delta-sealed-v1` | ref, workspace, created, expires, nonce, ciphertext, commit | the workspace |
| `delta-spoke-v1` | workspace, kind (register, answer), id, at, hash of the body | the workspace |
| `delta-ws-settings-v1` | workspace, hash of the settings JSON, at, by | the owner, or an approved device |
| `delta-workspace-agree-v1` | workspace, agreePub (its receiving key) | the workspace's identity key |
| `delta-inbound-v1` | ref, workspace, created, by, nonce, ciphertext, commit, and the wrap's key, eph, nonce and wrapped key | the sending device |

`by` is `owner` or the signer's keyId.

A key is **valid** when a chain of approvals leads from the owner key to it
and it hasn't been revoked. Revoking a device doesn't revoke the keys it
approved earlier, so revoke those too if a device was lost or stolen. Each
client works this out itself (`SealFormat.ValidKeys`, `seal-core.js
validKeys`). Delta's directory is only a list: it can't add a valid key,
because it can't sign as the owner or as a device.

## A sealed item

```
{ v, ref, workspace, created, expires, nonce, ciphertext, commit, signature,
  wraps: [ { key, eph, nonce, wrapped } ] }
```

- The content is AES-GCM under a fresh content key, with AAD
  `delta-sealed-v1\n{ref}\n{workspace}`, so an item can't be moved to
  another ref. The plaintext is JSON: `{title, body?, fields?:[{label,value}]}`.
- **One wrap per valid device.** Each wrap uses a fresh ephemeral ECDH key:
  `kek = HKDF(shared, salt = ephemeral SPKI, info = "delta-wrap-v1\n{keyId}\n{ref}")`,
  then AES-GCM of the content key.
- The workspace signs the whole item. A client opens it only when that
  workspace was approved by the owner or an approved device
  (`delta-workspace-v1`), the signature checks, and the key commitment
  matches.

Delta checks the same signature before storing an item, refuses expired or
oversized items (256 KB), and hands each device only its own wrap
(`GET /api/sealed/{ref}`).

## Sealed for a workspace (notes the user sends it)

The other direction: a device sends a workspace a note that Delta must not
read (`SealFormat.SealInbound`, `seal-core.js sealInbound`).
- **The receiving key.** Each workspace has an ECDH P-256 key besides its
  identity key, kept in its secrets (`identity-agree`). It registers the key
  with Delta, signed by its identity key (`delta-workspace-agree-v1`). A
  device uses it only when that signature checks out and the workspace itself
  is approved through the device's pinned owner key.
- **The envelope.** The content (the note's form, as JSON) is encrypted with
  a fresh content key (AES-256-GCM, AAD `delta-inbound-v1\n{ref}\n{workspace}`,
  with the same key commitment as a sealed item). There is one wrap, for the
  workspace's receiving key, with key id `workspace:{name}`. The envelope is
  signed by the sending device (`delta-inbound-v1`).
- **A file** is encrypted separately with its own key and nonce (AAD
  `delta-inbound-file-v1\n{ref}`). The key and nonce go inside the sealed
  content, so the file is ciphertext on Delta too. It is uploaded in pieces,
  like a note's file.
- **The ref** is `{workspace}:in-{random}`. The workspace remembers the refs
  it has added, so a note sent twice is added once.
- **Delta** accepts an envelope only for that workspace's key, signed by one
  of the user's valid devices. It keeps the envelope and the file until the
  workspace collects them, then deletes them. Anything not collected within
  30 days is deleted, and uploads that were never sent are deleted after a
  day.
- **The workspace** opens a note only when the signer is valid through the
  owner key it pinned. It drops anything else, and logs why.

## Refs

Model text names sealed items by ref: `[[work:T12]]`. Clients replace each
ref with the item's decrypted title on screen, and with a placeholder ("a
work item") in speech and on the watch. A reply card with kind `sealed` and
`data.ref` shows the whole item.

## On Delta

- Tables in delta.db: `SealOwners`, `DeviceKeys`, `SealedWorkspaces`,
  `SealedItems` (ciphertext only).
- Endpoints, all for paired devices and signed-in browsers:
  - `GET /api/keys` returns the directory: the owner key and its
    fingerprint, every key with its approval, revocation and device, and the
    workspaces.
  - `POST /api/keys/register` takes a new key with its proof.
  - `POST /api/keys/setup` sets the owner key and the first approval, and
    works only once.
  - `POST /api/keys/{keyId}/approve` and `/revoke`.
  - `POST /api/workspaces/{name}/approve`.
  - `GET /api/sealed/{ref}`.
  - `POST /api/workspaces/{name}/inbound/uploads` and
    `PUT /api/workspaces/{name}/inbound/uploads/{id}?offset=` take an
    encrypted file in pieces.
  - `POST /api/workspaces/{name}/inbound` takes `{envelope, upload}`.
- For the workspace: `GET /api/spoke/next` also returns what is waiting for
  it. `GET /api/spoke/inbound/{id}/file` returns a file, and
  `POST /api/spoke/inbound/{id}/done` tells Delta to delete its copy.
- The table `InboundNotes` and the folder `workspace-inbound\` hold
  only ciphertext.
- Removing a paired device or a signed-in browser unbinds its key. That
  stops the key getting new content but doesn't revoke it. Revoke from
  Settings → Devices and encryption.
- `Delta.Agent.exe reset-encryption` (it asks you to type RESET) forgets
  the owner, every key and every sealed item. Use it only to start over
  when the recovery key is lost.

## On the clients

- **Settings → Devices and encryption** (phone and website): one entry per
  device or website sign-in, with its key beside it (opens workspace content,
  waiting with its fingerprint, or revoked) and Approve, Revoke, Rename and
  Remove. Keys with no device of their own any more are listed under it, to
  revoke. Above them: set up (the phone is better: a website can be changed on
  the server, an installed app can't), the encryption ID, and the recovery
  key. A key shows under its device's name, so renaming the device renames it.
- Each client **pins** the owner key the first time it's approved. If Delta
  later shows a different owner key, the client opens nothing and says so.
- A **workspace** pins it at pairing only if it matches the **owner check** in
  the code the user typed: the device that made the code derives it from the
  owner key it pinned and the workspace's name (PBKDF2-SHA256 over
  `delta-owner-check-v1`, 600,000 rounds, the first 10 letters of the result
  in the same alphabet as recovery keys). So Delta can't hand a new workspace
  an owner key of its own.
- The settings JSON a device signs (`delta-ws-settings-v1`) holds a `version`
  that only goes up; a workspace takes signed settings only when they're
  newer than the last it took, so ones signed before can't be sent again to
  loosen them back.
- Decrypted content stays in memory and is shown on screen only.

## The tripwire (phone)

The phone can call Claude directly when Delta is unreachable (`ClaudeDirect`,
the personal key). Everything the phone decrypts is fingerprinted by
`SealedTripwire`: SHA-256 hashes of every 4-word run, and whole short texts
with at least 12 letters. `ClaudeDirect`'s HTTP client runs every request
through `SealedTripwireHandler`. If a request's JSON strings contain any of
those fingerprints, the request isn't sent.

## Known limit

The website's JavaScript is served by Delta. A changed server could serve
script that reads what the browser decrypts. The phone app doesn't have this
problem. A workspace's settings can limit its sealed content to the phone.

## Tests

- `SealingTests` covers sealing and opening, tampering, the recovery key,
  approval chains, revocation, registration proofs, ciphertext-only storage
  (with a canary), the tripwire, refs, and Android's DER signatures.
- `SealingInteropTests` runs `seal-core.js` under Node against .NET's
  output, and the other way round, including a note the browser seals for a
  workspace. It's skipped when Node isn't installed.
- `WorkspaceInboundTests` sends a note with a file from a device to a
  workspace through Delta. It checks that Delta refuses an unsigned, changed
  or misaddressed note, that Delta holds only ciphertext, that the
  workspace's notes get it, that Delta deletes its copy, and that a repeat
  isn't added twice.
