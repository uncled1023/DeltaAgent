// End-to-end encryption in this browser (docs/sealing.md): its own keys (kept in IndexedDB, never exportable), registering
// them with Delta, approving other devices, the recovery key, and opening sealed workspace content. Delta only relays
// ciphertext; this browser decrypts it to show it, and never sends what it decrypted back anywhere.
import { api } from './ui.js';
import * as core from './seal-core.js';

const DB = 'delta-seal';
const items = new Map();     // ref → decrypted item ({ title, body, ... }) for this page's life only
const pending = new Map();   // ref → Promise
let keysPromise = null;
let registered = null;       // keyId registered for this session
let recent = null;           // { at, promise } of the last status(), reused for a few seconds while opening refs

// ---- IndexedDB -------------------------------------------------------------------------------------------------------

function idb() {
  return new Promise((resolve, reject) => {
    const req = indexedDB.open(DB, 1);
    req.onupgradeneeded = () => req.result.createObjectStore('kv');
    req.onsuccess = () => resolve(req.result);
    req.onerror = () => reject(req.error);
  });
}

async function kv(mode, fn) {
  const db = await idb();
  return new Promise((resolve, reject) => {
    const tx = db.transaction('kv', mode);
    const req = fn(tx.objectStore('kv'));
    tx.oncomplete = () => { db.close(); resolve(req?.result); };
    tx.onerror = () => { db.close(); reject(tx.error); };
  });
}

/**
 * Whose Delta this page is signed in to: people may share a browser, and each has keys and an owner of their own here. ''
 * for whoever runs the server, whose are kept as they always were. One page is one person's (app.js loads it again for
 * another).
 */
let person = null;
const mine = async key => {
  person ??= api('GET', '/me').then(me => me.person ?? '').catch(e => { person = null; throw e; });
  const id = await person;
  return id ? `${id}/${key}` : key;
};
const load = async key => { const k = await mine(key); return kv('readonly', s => s.get(k)); };
const save = async (key, value) => { const k = await mine(key); return kv('readwrite', s => s.put(value, k)); };

/** This browser's keys, made the first time (the private keys can't be exported, even by this page). */
export function myKeys() {
  keysPromise ??= (async () => {
    let keys = await load('device');
    if (!keys) {
      keys = await core.newDeviceKeys();
      await save('device', keys);
    }
    return keys;
  })().catch(e => { keysPromise = null; throw e; });
  return keysPromise;
}

// ---- the directory -------------------------------------------------------------------------------------------------

/** Registers this browser's keys with Delta (its own signature proves it holds them). Once per page. */
export async function register(name) {
  const keys = await myKeys();
  if (registered === keys.keyId) return keys;
  const me = await api('GET', '/me');
  const at = core.now();
  const proof = await core.signWith(keys.sign, core.registerStatement(keys.keyId, me.device.id, at));
  // The desktop app's panel is a browser too: it goes by its device's name ("Delta on <computer>"), so it's easy to find
  // where it's approved.
  name ??= me.device.kind === 'pc' ? me.device.name : browserName();
  await api('POST', '/keys/register', { name, agreePub: keys.agreePub, signPub: keys.signPub, at, proof });
  registered = keys.keyId;
  return keys;
}

/**
 * Registers this browser's keys as soon as it's in use (the website, the desktop app's panel), so it's on the list to approve
 * under its own name from the start, not only once something sealed reaches it. Quietly: only the owner's devices have keys.
 */
export async function registerNow() {
  try {
    const me = await api('GET', '/me');
    if (me.device?.owner && me.device.kind !== 'room') await register();
  } catch (e) {
    console.warn('Device key:', e.message);
  }
}

export function browserName() {
  const ua = navigator.userAgent;
  const browser = /Edg\//.test(ua) ? 'Edge' : /Firefox\//.test(ua) ? 'Firefox' : /Chrome\//.test(ua) ? 'Chrome' : /Safari\//.test(ua) ? 'Safari' : 'Browser';
  const os = /Windows/.test(ua) ? 'Windows' : /Android/.test(ua) ? 'Android' : /iPhone|iPad/.test(ua) ? 'iOS' : /Mac OS/.test(ua) ? 'Mac' : /Linux/.test(ua) ? 'Linux' : '';
  return os ? `${browser} on ${os}` : browser;
}

/**
 * Where this browser stands: { setUp, ownerFingerprint, ownerChanged, me (its directory entry), approved, keys (each with
 * valid, fingerprint, mine), workspaces }. The owner's key is pinned here the first time this browser is approved: if Delta
 * later shows another, ownerChanged is true and nothing is trusted.
 */
export async function status() {
  const keys = await register();
  const dir = await api('GET', '/keys');
  const pinned = await load('owner');
  const ownerChanged = !!(pinned && dir.ownerPub && pinned !== dir.ownerPub);
  const owner = ownerChanged ? pinned : dir.ownerPub;
  const valid = owner ? await core.validKeys(dir.keys, owner) : [];
  const validIds = new Set(valid.map(k => k.keyId));
  const list = dir.keys.map(k => ({ ...k, valid: validIds.has(k.keyId), mine: k.keyId === keys.keyId }));
  const me = list.find(k => k.mine);
  const approved = !!me?.valid && !ownerChanged;
  if (approved && !pinned) await save('owner', dir.ownerPub);
  return {
    setUp: !!dir.ownerPub, ownerFingerprint: dir.ownerFingerprint, ownerChanged, ownerPub: owner,
    me, approved, keys: list, valid, workspaces: dir.workspaces ?? [],
  };
}

/** Sets encryption up with this browser as the first device. Returns the recovery key, to be written down. */
export async function setUp() {
  forget();
  const keys = await register();
  const me = (await api('GET', '/keys')).keys.find(k => k.keyId === keys.keyId);
  const owner = await core.newOwner();
  const approval = await core.approve(owner.key, core.OWNER, me);
  await api('POST', '/keys/setup', { ownerPub: owner.ownerPub, keyId: keys.keyId, approval });
  await save('owner', owner.ownerPub);
  return owner.recovery;
}

/** This browser approves another device's key (after the person compared the fingerprints). */
export async function approveKey(entry) {
  forget();
  const keys = await myKeys();
  await api('POST', `/keys/${encodeURIComponent(entry.keyId)}/approve`, await core.approve(keys.sign, keys.keyId, entry));
}

/** This browser revokes a key: it gets no more workspace content. */
export async function revokeKey(entry) {
  forget();
  const keys = await myKeys();
  await api('POST', `/keys/${encodeURIComponent(entry.keyId)}/revoke`, await core.revoke(keys.sign, keys.keyId, entry.keyId));
}

/** This browser approves a workspace (after the person compared its fingerprint): it may seal content for the user. */
export async function approveWorkspace(ws) {
  forget();
  const keys = await myKeys();
  await api('POST', `/workspaces/${encodeURIComponent(ws.name)}/approve`, await core.approveWorkspace(keys.sign, keys.keyId, ws.name, ws.signPub));
}

/**
 * Has Delta Host create, start, stop, update or remove a workspace on the server, signed by this browser (Host does only
 * what an approved device signed). Waits for Host's answer; throws with its reason when it didn't.
 */
export async function askHost(op, name, extra) {
  const keys = await myKeys();
  const id = core.b64u(crypto.getRandomValues(new Uint8Array(12)));
  const payload = { id, op, ...(name ? { name } : {}), ...(extra ?? {}) };
  const json = JSON.stringify(payload);
  await api('POST', '/host', { json, signature: await core.signHost(keys.sign, keys.keyId, json) });
  for (let i = 0; i < 160; i++) {
    await new Promise(r => setTimeout(r, i < 10 ? 1000 : 3000));
    let r;
    try { r = await api('GET', `/host/requests/${id}`); } catch { continue; }  // server restarts mid-update
    if (r.done) {
      if (!r.ok) throw new Error(r.error || 'Delta Host couldn\'t do it.');
      return;
    }
  }
  throw new Error('Delta Host hasn\'t answered: is its service running?');
}

/** A workspace's settings, signed by this browser: the workspace takes a loosening only with an approved device's signature. */
export async function saveWorkspaceSettings(name, settings) {
  const keys = await myKeys();
  // Newer than the settings changed (their version), so the workspace takes them and never an older signed copy instead.
  const json = JSON.stringify({ ...settings, version: core.nextSettingsVersion(settings.version) });
  await api('PUT', `/workspaces/${encodeURIComponent(name)}/settings`, { json, signature: await core.signSettings(keys.sign, keys.keyId, name, json) });
}

/**
 * The owner check that goes after a workspace's pairing code (core.ownerCheck), from the owner key this browser trusts: the
 * workspace pins the owner key Delta shows only when it gives the same check. Only from an approved browser (one that pinned
 * the owner key); otherwise it throws, and no code is made.
 */
export async function ownerCheckFor(name) {
  const s = await status();
  if (!s.approved || s.ownerChanged || !s.ownerPub) {
    throw new Error(s.setUp ? 'Approve this browser first (Settings → Devices and encryption): the code carries a check of the encryption ID it trusts.'
      : 'Set up encryption first (Settings → Devices and encryption): the code carries a check of your encryption ID.');
  }
  return core.ownerCheck(s.ownerPub, name);
}

/**
 * The workspaces this browser can send notes to: approved (checked here, through the owner key this browser pinned) and with
 * a receiving key their own identity key signed. Empty while this browser isn't approved itself.
 */
export async function noteTargets() {
  const s = await status();
  if (!s.approved) return [];
  const out = [];
  for (const ws of s.workspaces) {
    if (await core.workspaceApproved(ws, s.valid, s.ownerPub) && await core.workspaceAgreeKey(ws)) out.push(ws.name);
  }
  return out;
}

/** A workspace's keys, checked here: the one it signs with, and the one it receives with. For one to seal something for another. */
export async function workspaceKeys(name) {
  const s = await status();
  const ws = s.workspaces.find(w => w.name === name);
  if (!s.approved || !ws || !await core.workspaceApproved(ws, s.valid, s.ownerPub)) throw new Error(`The ${name} workspace isn't approved on this browser.`);
  const agree = await core.workspaceAgreeKey(ws);
  if (!agree) throw new Error(`The ${name} workspace can't take requests yet (it needs to connect once more).`);
  return { sign: ws.signPub, agree };
}

/**
 * Seals a note for a workspace here and sends it: only that workspace can open it (Delta relays ciphertext), and it's signed
 * by this browser so the workspace knows it's from one of your devices. A file is encrypted here too, and sent in pieces
 * with <sendPieces>(bytes) → upload id.
 */
export async function sendNote(name, note, file, sendPieces) {
  const s = await status();
  const ws = s.workspaces.find(w => w.name === name);
  if (!s.approved || !ws || !await core.workspaceApproved(ws, s.valid, s.ownerPub)) throw new Error(`The ${name} workspace isn't approved on this browser.`);
  const agreePub = await core.workspaceAgreeKey(ws);
  if (!agreePub) throw new Error(`The ${name} workspace can't receive notes yet.`);
  const keys = await myKeys();
  const ref = core.inboundRef(name);
  const content = { ...note };
  let upload = null;
  if (file) {
    const sealed = await core.encryptInboundFile(ref, new Uint8Array(await file.arrayBuffer()));
    content.fileKey = sealed.key;
    content.fileNonce = sealed.nonce;
    upload = await sendPieces(sealed.encrypted);
  }
  const envelope = await core.sealInbound(ref, name, agreePub, keys.keyId, keys.sign, new TextEncoder().encode(JSON.stringify(content)));
  await api('POST', `/workspaces/${encodeURIComponent(name)}/inbound`, { envelope, upload });
}

/**
 * A setup request for a workspace (its model key, its connectors): sealed here for that workspace and signed by this
 * browser, so the passwords and tokens in it pass through Delta unreadable. The workspace tries it first and answers sealed
 * for your devices: this waits for that answer and opens it ({ ok, error, ... }).
 */
export async function setup(name, request, { wait = 120000 } = {}) {  // wait 0: send it and don't wait
  const s = await status();
  const ws = s.workspaces.find(w => w.name === name);
  if (!s.approved || !ws || !await core.workspaceApproved(ws, s.valid, s.ownerPub)) throw new Error(`The ${name} workspace isn't approved on this browser.`);
  const agreePub = await core.workspaceAgreeKey(ws);
  if (!agreePub) throw new Error(`The ${name} workspace can't take requests yet (it needs to connect once more).`);
  const keys = await myKeys();
  const reply = core.replyRef(name);
  const envelope = await core.sealInbound(core.inboundRef(name), name, agreePub, keys.keyId, keys.sign,
    new TextEncoder().encode(JSON.stringify({ ...request, reply })));
  await api('POST', `/workspaces/${encodeURIComponent(name)}/inbound`, { envelope, upload: null });
  if (!wait) return null;
  const until = Date.now() + wait;
  while (Date.now() < until) {
    await new Promise(r => setTimeout(r, 1500));
    let answer;
    try { answer = await api('GET', `/sealed/${encodeURIComponent(reply)}`); } catch { continue; }  // not there yet
    const bytes = await core.open(answer, ws.signPub, keys.keyId, keys.agree);
    if (!bytes) throw new Error("The workspace's answer didn't check out.");
    return JSON.parse(new TextDecoder().decode(bytes));
  }
  throw new Error(`The ${name} workspace didn't answer in ${Math.round(wait / 60000)} minutes. Is it running?`);
}

// ---- the match key (docs/orchestrator.md, "Structure crosses") ------------------------------------------------------

let sharing = null;

/**
 * Makes sure every workspace has the one match key, so their tokens for the same address, number or message match. The
 * first approved device makes it; it's kept on Delta sealed for every approved device (Delta never opens it), sealed again
 * when the devices change, and sent to each workspace whose key id differs (once an hour at most while it hasn't taken it).
 * Quiet: nothing here needs the person.
 */
export function shareMatchKey() {
  sharing ??= shareMatchKeyNow().catch(e => console.warn('Match key:', e.message))
    .finally(() => setTimeout(() => { sharing = null; }, 60000));
  return sharing;
}

async function shareMatchKeyNow() {
  if (!await load('owner')) return;  // never approved here: don't even register this browser's keys
  const s = await status();
  if (!s.approved || !s.valid.length) return;
  const keys = await myKeys();
  const { share } = await api('GET', '/match-key');
  let key = null;
  const sealer = share && s.valid.find(k => k.keyId === share.by);
  if (share && sealer) {
    if (!share.envelope.wraps.some(w => w.key === keys.keyId)) return;  // another device seals it for this one
    const bytes = await core.open(share.envelope, sealer.signPub, keys.keyId, keys.agree);
    if (bytes && await core.matchKeyId(bytes) === share.id) key = bytes;
  }
  // None yet, or its sealer is no longer approved (or it didn't check out): a new key, and every token changes.
  key ??= core.newMatchKey();
  const id = await core.matchKeyId(key);
  const sealedFor = new Set(share?.envelope.wraps.map(w => w.key) ?? []);
  if (!share || share.id !== id || s.valid.length !== sealedFor.size || s.valid.some(k => !sealedFor.has(k.keyId))) {
    const created = core.now();
    const expires = new Date(Date.now() + 3650 * 86400000).toISOString().replace(/Z$/, '0000Z');
    const envelope = await core.seal(core.MATCH_KEY_REF, 'devices', created, expires, key,
      s.valid.map(k => ({ keyId: k.keyId, agreePub: k.agreePub })), keys.sign);
    await api('PUT', '/match-key', { by: keys.keyId, id, envelope });
  }
  const text = core.b64u(key);
  for (const ws of s.workspaces) {
    if (ws.matchKeyId === id || !await core.workspaceApproved(ws, s.valid, s.ownerPub) || !await core.workspaceAgreeKey(ws)) continue;
    const sent = await load(`match-key-sent:${ws.name}`);
    if (sent?.id === id && Date.now() - sent.at < 3600000) continue;
    await setup(ws.name, { op: 'match-key', key: text }, { wait: 0 });
    await save(`match-key-sent:${ws.name}`, { id, at: Date.now() });
  }
}

/** The fingerprint of a workspace this browser knows is approved; null for any other. */
export async function trustedFingerprint(name) {
  const s = await status();
  const ws = s.workspaces.find(w => w.name === name);
  return s.approved && ws && await core.workspaceApproved(ws, s.valid, s.ownerPub) ? core.workspaceFingerprint(name, ws.signPub) : null;
}

/** A workspace's fingerprint, worked out here (not taken from Delta) to compare with what the workspace shows. */
export const workspaceFingerprint = (name, signPub) => core.workspaceFingerprint(name, signPub);

/** Approves this browser with the recovery key (when no approved device is at hand). The key is used once and forgotten. */
export async function useRecovery(text) {
  forget();
  const keys = await register();
  const dir = await api('GET', '/keys');
  if (!dir.ownerPub) throw new Error('Encryption isn\'t set up yet.');
  const owner = await core.fromRecovery(text, dir.ownerPub);
  if (!owner) throw new Error("That recovery key isn't right. Check it for typos.");
  const me = dir.keys.find(k => k.keyId === keys.keyId);
  await api('POST', `/keys/${encodeURIComponent(keys.keyId)}/approve`, await core.approve(owner, core.OWNER, me));
  await save('owner', dir.ownerPub);
}

export const fingerprint = entry => entry.fingerprint;

/** After a change to the keys: open everything afresh (an item that failed may open now). */
export function forget() { recent = null; items.clear(); }

// ---- opening sealed content ------------------------------------------------------------------------------------------

/**
 * A sealed item, decrypted: { title, body, ... }, or { error } when this browser can't open it: error says why in a few
 * words, help says what to do about it (or that there's nothing to do), go is where to do it ({ label, href }). Kept in
 * memory for the page's life only.
 */
const devices = { label: 'Devices and encryption', href: '#settings/devices' };

export function openRef(ref) {
  if (items.has(ref)) return Promise.resolve(items.get(ref));
  if (!pending.has(ref)) {
    pending.set(ref, (async () => {
      let item;
      try {
        if (!recent || Date.now() - recent.at > 30000) recent = { at: Date.now(), promise: status() };
        const st = await recent.promise;
        const name = ref.split(':')[0];
        const here = st.me?.device?.name ?? st.me?.name ?? 'this device';
        if (!st.approved) {
          item = st.ownerChanged
            ? { error: 'Delta shows a different encryption ID than before', help: 'Nothing is trusted until you check it: if you didn\'t set encryption up again yourself, something is wrong.', go: devices }
            : { error: `${here} isn't approved yet`, later: true,
              help: `Only your approved devices can open what ${name} sends. On one that is (your phone: Settings → Devices and encryption), approve “${here}” if it shows ${st.me?.fingerprint ?? 'the same fingerprint as here'}. Then this opens here.`,
              go: devices };
        } else {
          const ws = st.workspaces.find(w => w.name === name);
          if (!ws || !await core.workspaceApproved(ws, st.valid, st.ownerPub)) {
            item = { error: `${name} isn't approved yet`, later: true,
              help: `Your devices only open what ${name} sends once you've approved ${name} itself: its Overview in Settings shows its fingerprint to compare with its own window.`,
              go: { label: `${name}'s settings`, href: `#settings/workspace/${encodeURIComponent(name)}` } };
          } else {
            const envelope = await api('GET', `/sealed/${encodeURIComponent(ref)}`);
            const keys = await myKeys();
            if (envelope.locked === 'gone') {
              item = { error: 'No longer kept', help: `Delta keeps what ${name} sends only for a while (its setting), and this one has expired.` };
            } else if (envelope.locked || !envelope.wraps?.some(w => w.key === keys.keyId)) {
              // Sealed for the devices approved then: the content can only ever be opened by them. Nothing to turn on.
              item = { error: `Locked before ${here} was approved`, later: true,
                help: `${name} encrypted this for the devices you had approved then, so only they can open it. Nothing needs turning on: everything ${name} sends from now on opens here.` };
            } else {
              const bytes = await core.open(envelope, ws.signPub, keys.keyId, keys.agree);
              item = bytes ? JSON.parse(new TextDecoder().decode(bytes))
                : { error: 'It didn\'t check out', help: `It was changed on the way, or it isn't from ${name}: it isn't shown.` };
            }
          }
        }
      } catch (e) { item = { error: e.message, later: true }; }
      // What can change once something's approved (or Delta is back) is tried again the next time it's shown.
      if (item.later) recent = null; else items.set(ref, item);
      pending.delete(ref);
      return item;
    })());
  }
  return pending.get(ref);
}

/** The text with each ref as its decrypted title where already opened, else as a placeholder ("a work item"). */
export function show(text) {
  return (text ?? '').replace(core.REF, (_, ws, id) => {
    const item = items.get(`${ws}:${id}`);
    return item && !item.error && item.title ? item.title : core.placeholder(ws);
  });
}

/** Refs in the text not opened yet. */
export function unopened(text) {
  return [...new Set([...(text ?? '').matchAll(core.REF)].map(m => `${m[1]}:${m[2]}`))].filter(r => !items.has(r));
}

/**
 * A Sealed workspace's rows (a loop, an event, a booking: anything in <root> with a `card`, a sealed ref) say only
 * "Something in Work" until this browser opens their cards; then each takes its card's title (in place of `cardFor`, its
 * part of the title, where there's one), who and where, and `then` draws it all again. Rows that can't be opened stay.
 */
export async function openCards(root, then) {
  const rows = [];
  (function walk(x) {
    if (Array.isArray(x)) x.forEach(walk);
    else if (x && typeof x === 'object') {
      if (typeof x.card === 'string' && !x.cardOpened) rows.push(x);
      Object.values(x).forEach(walk);
    }
  })(root);
  if (rows.length === 0) return;
  let changed = false;
  await Promise.all(rows.map(async r => {
    const c = await openRef(r.card);
    if (c.error || !c.title) return;
    const field = label => c.fields?.find(f => f.label === label)?.value;
    if ('what' in r) r.what = c.title;
    else r.title = r.cardFor && r.title?.includes(r.cardFor) ? r.title.replace(r.cardFor, c.title) : c.title;
    if (field('Who')) r.person = field('Who');
    if (field('From') && 'context' in r) r.context = field('From');
    if (field('Where') && !r.location) r.location = field('Where');
    r.cardOpened = changed = true;
  }));
  if (changed) then();
}

/** Opens every ref in the text, then calls back (to draw it again with the titles). */
export async function openAll(text, then) {
  const refs = unopened(text);
  if (refs.length === 0) return;
  await Promise.all(refs.map(openRef));
  then();
}
