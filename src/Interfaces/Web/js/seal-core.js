// End-to-end encryption, the format (docs/sealing.md): the same as Delta.Sealing.SealFormat in C#, in WebCrypto. Pure
// functions only (no DOM, no storage), so a test runs it under Node against what .NET writes. Change nothing here without
// changing SealFormat.cs.

const subtle = globalThis.crypto.subtle;
const enc = new TextEncoder();
const EC = { name: 'ECDSA', namedCurve: 'P-256' };
const DH = { name: 'ECDH', namedCurve: 'P-256' };
const SIG = { name: 'ECDSA', hash: 'SHA-256' };
export const OWNER = 'owner';
export const VERSION = 1;

// ---- encoding -------------------------------------------------------------------------------------------------------

export function b64u(bytes) {
  const b = bytes instanceof ArrayBuffer ? new Uint8Array(bytes) : bytes;
  let s = '';
  for (let i = 0; i < b.length; i += 0x8000) s += String.fromCharCode(...b.subarray(i, i + 0x8000));
  return btoa(s).replace(/=+$/, '').replaceAll('+', '-').replaceAll('/', '_');
}

export function fromB64u(text) {
  const s = text.replaceAll('-', '+').replaceAll('_', '/');
  const bin = atob(s + '='.repeat((4 - s.length % 4) % 4));
  return Uint8Array.from(bin, c => c.charCodeAt(0));
}

const sha256 = async data => new Uint8Array(await subtle.digest('SHA-256', typeof data === 'string' ? enc.encode(data) : data));
const hex = bytes => Array.from(bytes, b => b.toString(16).padStart(2, '0')).join('');
const groups = h => h.match(/.{5}/g).join(' ');

export const keyId = async (agreePub, signPub) => b64u(await sha256(`delta-key-v1\n${agreePub}\n${signPub}`)).slice(0, 22);
export const fingerprint = async (agreePub, signPub) => groups(hex(await sha256(`delta-key-v1\n${agreePub}\n${signPub}`)).slice(0, 20));
export const ownerFingerprint = async ownerPub => groups(hex(await sha256(`delta-owner-v1\n${ownerPub}`)).slice(0, 20));
export const workspaceFingerprint = async (name, signPub) => groups(hex(await sha256(`delta-workspace-key-v1\n${name}\n${signPub}`)).slice(0, 20));
export const now = () => new Date().toISOString().replace(/Z$/, '0000Z');  // the same round-trip form as .NET's "o"

// ---- what gets signed ---------------------------------------------------------------------------------------------

export const enrollStatement = (id, agreePub, signPub, name, at, by) => enc.encode(`delta-enroll-v1\n${id}\n${agreePub}\n${signPub}\n${name}\n${at}\n${by}`);
export const revokeStatement = (id, at, by) => enc.encode(`delta-revoke-v1\n${id}\n${at}\n${by}`);
export const registerStatement = (id, deviceId, at) => enc.encode(`delta-register-v1\n${id}\n${deviceId}\n${at}`);
export const settingsStatement = async (workspace, json, at, by) => enc.encode(`delta-ws-settings-v1\n${workspace}\n${b64u(await sha256(json))}\n${at}\n${by}`);
// What a device signs to have Delta Host act on the server's workspaces (HostRequest.Statement).
export const hostStatement = async (json, at, by) => enc.encode(`delta-host-v1\n${b64u(await sha256(json))}\n${at}\n${by}`);
export const workspaceStatement = (name, signPub, at, by) => enc.encode(`delta-workspace-v1\n${name}\n${signPub}\n${at}\n${by}`);
const sealedStatement = e => enc.encode(`delta-sealed-v1\n${e.ref}\n${e.workspace}\n${e.created}\n${e.expires}\n${e.nonce}\n${e.ciphertext}\n${e.commit}`);
const contentAad = (ref, workspace) => enc.encode(`delta-sealed-v1\n${ref}\n${workspace}`);
const wrapInfo = (id, ref) => enc.encode(`delta-wrap-v1\n${id}\n${ref}`);

// ---- keys and signatures ------------------------------------------------------------------------------------------

/** A device's keys: an ECDH key to receive sealed content and an ECDSA key to sign approvals. Neither private key can be
 * exported (the browser keeps them as CryptoKeys in IndexedDB). */
export async function newDeviceKeys() {
  const agree = await subtle.generateKey(DH, false, ['deriveBits']);
  const sign = await subtle.generateKey(EC, false, ['sign']);
  const agreePub = b64u(await subtle.exportKey('spki', agree.publicKey));
  const signPub = b64u(await subtle.exportKey('spki', sign.publicKey));
  return { agree: agree.privateKey, sign: sign.privateKey, agreePub, signPub, keyId: await keyId(agreePub, signPub) };
}

/** ECDSA P-256 / SHA-256: WebCrypto writes r‖s (IEEE P1363), as every statement is signed. */
export const signWith = async (privateKey, data) => b64u(await subtle.sign(SIG, privateKey, data));

export async function verify(signPub, data, signature) {
  try {
    const key = await subtle.importKey('spki', fromB64u(signPub), EC, false, ['verify']);
    const sig = fromB64u(signature);
    return sig.length === 64 && await subtle.verify(SIG, key, sig, data);
  } catch { return false; }
}

/** An approval of another key by this device (or by the owner, when `by` is OWNER and `privateKey` the recovery key). */
export async function approve(privateKey, by, key, at = now()) {
  return { by, at, sig: await signWith(privateKey, enrollStatement(key.keyId, key.agreePub, key.signPub, key.name, at, by)) };
}

export async function revoke(privateKey, by, id, at = now()) {
  return { by, at, sig: await signWith(privateKey, revokeStatement(id, at, by)) };
}

export async function approveWorkspace(privateKey, by, name, signPub, at = now()) {
  return { by, at, sig: await signWith(privateKey, workspaceStatement(name, signPub, at, by)) };
}

// ---- opening a sealed item ----------------------------------------------------------------------------------------

/** The plaintext (bytes) of a sealed item for this device, or null when it isn't for this key, or anything doesn't check
 * out (the workspace's signature, the key commitment, the ciphertext). */
// Signs a workspace's settings (the exact JSON text Delta stores and the workspace checks).
/**
 * The version settings get when they're signed (SealFormat.NextSettingsVersion): one more than the settings changed, or the
 * time now in seconds when that's more. A workspace takes signed settings only when they're newer than the ones it took last,
 * so settings the user once signed can't be sent again later to undo a change.
 */
export const nextSettingsVersion = (current, nowMs = Date.now()) => Math.max(Math.max(Number(current) || 0, 0) + 1, Math.floor(nowMs / 1000));

/**
 * The owner check (SealFormat.OwnerCheck): added to a workspace's pairing code from the owner key this device trusts, so the
 * workspace pins the owner key Delta shows only when it's that one. PBKDF2-SHA256, 600,000 rounds, its first 50 bits in the
 * recovery key's letters, grouped "ABCDE-FGHJK".
 */
export async function ownerCheck(ownerPub, workspace) {
  const base = await subtle.importKey('raw', enc.encode(`delta-owner-check-v1\n${ownerPub}`), 'PBKDF2', false, ['deriveBits']);
  const bits = new Uint8Array(await subtle.deriveBits({ name: 'PBKDF2', hash: 'SHA-256', salt: enc.encode(`delta-owner-check-v1\n${workspace}`),
    iterations: 600000 }, base, 56));
  let out = '', buffer = 0, count = 0;
  for (const b of bits) {
    buffer = ((buffer << 8) | b) & 0xffff; count += 8;
    while (count >= 5) { out += ALPHABET[(buffer >> (count - 5)) & 31]; count -= 5; }
  }
  return `${out.slice(0, 5)}-${out.slice(5, 10)}`;
}

export async function signSettings(privateKey, by, workspace, json, at = now()) {
  return { by, at, sig: await signWith(privateKey, await settingsStatement(workspace, json, at, by)) };
}

// Signs a request for Delta Host (the exact JSON text Host checks).
export async function signHost(privateKey, by, json, at = now()) {
  return { by, at, sig: await signWith(privateKey, await hostStatement(json, at, by)) };
}

export async function open(envelope, workspaceSignPub, myKeyId, agreePrivateKey) {
  try {
    if (envelope.v !== VERSION || !await verify(workspaceSignPub, sealedStatement(envelope), envelope.signature)) return null;
    const wrap = envelope.wraps.find(w => w.key === myKeyId);
    if (!wrap) return null;
    const ephSpki = fromB64u(wrap.eph);
    const eph = await subtle.importKey('spki', ephSpki, DH, false, []);
    const shared = await subtle.deriveBits({ name: 'ECDH', public: eph }, agreePrivateKey, 256);
    const ikm = await subtle.importKey('raw', shared, 'HKDF', false, ['deriveBits']);
    const kekBytes = await subtle.deriveBits({ name: 'HKDF', hash: 'SHA-256', salt: ephSpki, info: wrapInfo(myKeyId, envelope.ref) }, ikm, 256);
    const kek = await subtle.importKey('raw', kekBytes, 'AES-GCM', false, ['decrypt']);
    const contentKey = new Uint8Array(await subtle.decrypt({ name: 'AES-GCM', iv: fromB64u(wrap.nonce) }, kek, fromB64u(wrap.wrapped)));
    const mac = await subtle.importKey('raw', contentKey, { name: 'HMAC', hash: 'SHA-256' }, false, ['sign']);
    const commit = new Uint8Array(await subtle.sign('HMAC', mac, enc.encode('delta-key-commit-v1')));
    if (b64u(commit) !== envelope.commit) return null;
    const content = await subtle.importKey('raw', contentKey, 'AES-GCM', false, ['decrypt']);
    contentKey.fill(0);
    return new Uint8Array(await subtle.decrypt({ name: 'AES-GCM', iv: fromB64u(envelope.nonce), additionalData: contentAad(envelope.ref, envelope.workspace) },
      content, fromB64u(envelope.ciphertext)));
  } catch { return null; }
}

// ---- the chain of approvals ------------------------------------------------------------------------------------------

/** The keys that may see sealed content: approved through the owner, signatures right, not revoked (see SealFormat.ValidKeys). */
export async function validKeys(keys, ownerPub) {
  const byId = new Map();
  for (const k of keys) if (await keyId(k.agreePub, k.signPub) === k.keyId && !byId.has(k.keyId)) byId.set(k.keyId, k);
  const approved = new Map();
  const working = new Set();
  const isApproved = async id => {
    if (approved.has(id)) return approved.get(id);
    const k = byId.get(id);
    if (!k?.approval || working.has(id)) return false;
    working.add(id);
    const a = k.approval;
    const signer = a.by === OWNER ? ownerPub : byId.has(a.by) && await isApproved(a.by) ? byId.get(a.by).signPub : null;
    const ok = !!signer && await verify(signer, enrollStatement(k.keyId, k.agreePub, k.signPub, k.name, a.at, a.by), a.sig);
    working.delete(id);
    approved.set(id, ok);
    return ok;
  };
  const isRevoked = async k => {
    const r = k.revocation;
    if (!r) return false;
    const pub = r.by === OWNER ? ownerPub : byId.has(r.by) && await isApproved(r.by) ? byId.get(r.by).signPub : null;
    return !!pub && await verify(pub, revokeStatement(k.keyId, r.at, r.by), r.sig);
  };
  const out = [];
  for (const k of byId.values()) if (await isApproved(k.keyId) && !await isRevoked(k)) out.push(k);
  return out;
}

export async function workspaceApproved(ws, valid, ownerPub) {
  const a = ws.approval;
  if (!a) return false;
  const pub = a.by === OWNER ? ownerPub : valid.find(k => k.keyId === a.by)?.signPub;
  return !!pub && await verify(pub, workspaceStatement(ws.name, ws.signPub, a.at, a.by), a.sig);
}

// ---- sealed for a workspace (a device sends it; only the workspace opens it) ----------------------------------------

export const workspaceKeyId = workspace => `workspace:${workspace}`;
const workspaceAgreeStatement = (workspace, agreePub) => enc.encode(`delta-workspace-agree-v1\n${workspace}\n${agreePub}`);
const inboundStatement = e => enc.encode(`delta-inbound-v1\n${e.ref}\n${e.workspace}\n${e.created}\n${e.by}\n${e.nonce}\n${e.ciphertext}\n${e.commit}\n`
  + `${e.wrap.key}\n${e.wrap.eph}\n${e.wrap.nonce}\n${e.wrap.wrapped}`);
const inboundAad = (ref, workspace) => enc.encode(`delta-inbound-v1\n${ref}\n${workspace}`);
const inboundFileAad = ref => enc.encode(`delta-inbound-file-v1\n${ref}`);

/** The workspace's receiving key, when its approved identity key signed it (see SealFormat.WorkspaceAgreeStatement). */
export async function workspaceAgreeKey(ws) {
  return ws.agreePub && ws.agreeSig && await verify(ws.signPub, workspaceAgreeStatement(ws.name, ws.agreePub), ws.agreeSig) ? ws.agreePub : null;
}

const randomBytes = n => globalThis.crypto.getRandomValues(new Uint8Array(n));

async function aesEncrypt(keyBytes, nonce, plaintext, aad) {
  const key = await subtle.importKey('raw', keyBytes, 'AES-GCM', false, ['encrypt']);
  return new Uint8Array(await subtle.encrypt(aad ? { name: 'AES-GCM', iv: nonce, additionalData: aad } : { name: 'AES-GCM', iv: nonce }, key, plaintext));
}

/**
 * Seals content (bytes) for several device keys, signed by this device (SealFormat.Seal): a fresh content key encrypts it,
 * wrapped for each recipient ({ keyId, agreePub }) with a fresh ECDH key.
 */
export async function seal(ref, workspace, created, expires, plaintext, recipients, signPrivateKey) {
  const contentKey = randomBytes(32);
  const nonce = randomBytes(12);
  const ciphertext = await aesEncrypt(contentKey, nonce, plaintext, contentAad(ref, workspace));
  const mac = await subtle.importKey('raw', contentKey, { name: 'HMAC', hash: 'SHA-256' }, false, ['sign']);
  const commit = b64u(new Uint8Array(await subtle.sign('HMAC', mac, enc.encode('delta-key-commit-v1'))));
  const wraps = [];
  for (const r of recipients) {
    const eph = await subtle.generateKey(DH, true, ['deriveBits']);
    const ephSpki = new Uint8Array(await subtle.exportKey('spki', eph.publicKey));
    const peer = await subtle.importKey('spki', fromB64u(r.agreePub), DH, false, []);
    const shared = await subtle.deriveBits({ name: 'ECDH', public: peer }, eph.privateKey, 256);
    const ikm = await subtle.importKey('raw', shared, 'HKDF', false, ['deriveBits']);
    const kek = new Uint8Array(await subtle.deriveBits({ name: 'HKDF', hash: 'SHA-256', salt: ephSpki, info: wrapInfo(r.keyId, ref) }, ikm, 256));
    const wrapNonce = randomBytes(12);
    wraps.push({ key: r.keyId, eph: b64u(ephSpki), nonce: b64u(wrapNonce), wrapped: b64u(await aesEncrypt(kek, wrapNonce, contentKey)) });
    kek.fill(0);
  }
  contentKey.fill(0);
  const envelope = { v: VERSION, ref, workspace, created, expires, nonce: b64u(nonce), ciphertext: b64u(ciphertext), commit, signature: '', wraps };
  envelope.signature = await signWith(signPrivateKey, sealedStatement(envelope));
  return envelope;
}

/** The match key's id (MatchTokens.IdOf): says which key, nothing of it. */
export async function matchKeyId(key) {
  const mac = await subtle.importKey('raw', key, { name: 'HMAC', hash: 'SHA-256' }, false, ['sign']);
  return b64u(new Uint8Array(await subtle.sign('HMAC', mac, enc.encode('delta-match-key-id-v1'))).slice(0, 12));
}

/** What a device signs to hand the match key's id on (MatchKeyShare.Statement). */
export const MATCH_KEY_REF = 'delta:match-key';
export const newMatchKey = () => randomBytes(32);

/** Seals content (bytes) for one workspace, signed by this device (SealFormat.SealInbound). */
export async function sealInbound(ref, workspace, agreePub, by, signPrivateKey, plaintext, created = now()) {
  const contentKey = randomBytes(32);
  const nonce = randomBytes(12);
  const ciphertext = await aesEncrypt(contentKey, nonce, plaintext, inboundAad(ref, workspace));
  const mac = await subtle.importKey('raw', contentKey, { name: 'HMAC', hash: 'SHA-256' }, false, ['sign']);
  const commit = b64u(new Uint8Array(await subtle.sign('HMAC', mac, enc.encode('delta-key-commit-v1'))));
  // The wrap: a fresh ECDH key with the workspace's, HKDF (salt: our public key) to a key that encrypts the content key.
  const id = workspaceKeyId(workspace);
  const eph = await subtle.generateKey(DH, true, ['deriveBits']);
  const ephSpki = new Uint8Array(await subtle.exportKey('spki', eph.publicKey));
  const peer = await subtle.importKey('spki', fromB64u(agreePub), DH, false, []);
  const shared = await subtle.deriveBits({ name: 'ECDH', public: peer }, eph.privateKey, 256);
  const ikm = await subtle.importKey('raw', shared, 'HKDF', false, ['deriveBits']);
  const kek = new Uint8Array(await subtle.deriveBits({ name: 'HKDF', hash: 'SHA-256', salt: ephSpki, info: wrapInfo(id, ref) }, ikm, 256));
  const wrapNonce = randomBytes(12);
  const wrapped = await aesEncrypt(kek, wrapNonce, contentKey);
  contentKey.fill(0);
  kek.fill(0);
  const envelope = { v: VERSION, ref, workspace, created, by, nonce: b64u(nonce), ciphertext: b64u(ciphertext), commit,
    wrap: { key: id, eph: b64u(ephSpki), nonce: b64u(wrapNonce), wrapped: b64u(wrapped) }, signature: '' };
  envelope.signature = await signWith(signPrivateKey, inboundStatement(envelope));
  return envelope;
}

/** A file sent with it: its own key and nonce go inside the sealed content (SealFormat.EncryptInboundFile). */
export async function encryptInboundFile(ref, bytes) {
  const key = randomBytes(32);
  const nonce = randomBytes(12);
  return { key: b64u(key), nonce: b64u(nonce), encrypted: await aesEncrypt(key, nonce, bytes, inboundFileAad(ref)) };
}

/** A fresh ref for something sent to a workspace. */
export const inboundRef = workspace => `${workspace}:in-${b64u(randomBytes(9))}`;
/** Where a workspace puts its answer to a setup request (sealed for your devices). */
export const replyRef = workspace => `${workspace}:re-${b64u(randomBytes(9))}`;

// ---- the owner key (the recovery key) ------------------------------------------------------------------------------

const ALPHABET = 'ABCDEFGHJKLMNPQRSTUVWXYZ23456789';  // no 0/O, 1/I: it's written down by hand

export async function recoveryText(d) {
  const data = [...d, ...(await sha256(d)).subarray(0, 2)];
  let out = '', buffer = 0, count = 0;
  for (const b of data) {
    buffer = (buffer << 8) | b; count += 8;
    while (count >= 5) { out += ALPHABET[(buffer >> (count - 5)) & 31]; count -= 5; }
    buffer &= (1 << count) - 1;
  }
  if (count > 0) out += ALPHABET[(buffer << (5 - count)) & 31];
  return out.match(/.{1,5}/g).join(' ');
}

/** A new owner key: its public half for Delta, its private half once as the recovery key, and the key to sign the first
 * device's approval with (then forgotten). */
export async function newOwner() {
  const pair = await subtle.generateKey(EC, true, ['sign', 'verify']);
  const jwk = await subtle.exportKey('jwk', pair.privateKey);
  const ownerPub = b64u(await subtle.exportKey('spki', pair.publicKey));
  return { ownerPub, recovery: await recoveryText(fromB64u(jwk.d)), key: await subtle.importKey('jwk', jwk, EC, false, ['sign']) };
}

/** The owner key back from its recovery key, checked against the owner's public key; null when mistyped or not this owner's. */
export async function fromRecovery(text, ownerPub) {
  const clean = text.toUpperCase().replace(/[\s-]/g, '').replaceAll('0', 'O').replaceAll('1', 'I');
  const data = [];
  let buffer = 0, count = 0;
  for (const c of clean) {
    const v = ALPHABET.indexOf(c);
    if (v < 0) return null;
    buffer = (buffer << 5) | v; count += 5;
    if (count >= 8) { data.push((buffer >> (count - 8)) & 255); count -= 8; }
    buffer &= (1 << count) - 1;
  }
  if (data.length < 34) return null;
  const d = Uint8Array.from(data.slice(0, 32));
  const check = (await sha256(d)).subarray(0, 2);
  if (check[0] !== data[32] || check[1] !== data[33]) return null;
  try {
    const pub = await subtle.exportKey('jwk', await subtle.importKey('spki', fromB64u(ownerPub), EC, true, ['verify']));
    const key = await subtle.importKey('jwk', { kty: 'EC', crv: 'P-256', x: pub.x, y: pub.y, d: b64u(d) }, EC, false, ['sign']);
    const probe = globalThis.crypto.getRandomValues(new Uint8Array(32));
    return await verify(ownerPub, probe, await signWith(key, probe)) ? key : null;
  } catch { return null; }
}

// ---- refs in text ----------------------------------------------------------------------------------------------------

export const REF = /\[\[([a-z0-9][a-z0-9-]{0,31}):([A-Za-z0-9_-]{1,64})\]\]/g;
export const placeholder = workspace => `a ${workspace} item`;
