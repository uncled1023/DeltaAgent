// Runs the website's seal-core.js under Node against what .NET wrote (SealingInteropTests), and writes what the website
// would make, for .NET to check. Usage: node seal-interop.mjs <seal-core.js> <input.json> <output.json>
import { readFile, writeFile } from 'node:fs/promises';
import { pathToFileURL } from 'node:url';

const [, , corePath, inputPath, outputPath] = process.argv;
const core = await import(pathToFileURL(corePath).href);
const input = JSON.parse(await readFile(inputPath, 'utf8'));
const subtle = globalThis.crypto.subtle;

const agree = await subtle.importKey('pkcs8', core.fromB64u(input.agreePkcs8), { name: 'ECDH', namedCurve: 'P-256' }, false, ['deriveBits']);
const opened = await core.open(input.envelope, input.wsPub, input.keyId, agree);
const tampered = await core.open({ ...input.envelope, ref: input.envelope.ref + 'x' }, input.wsPub, input.keyId, agree);

const valid = await core.validKeys(input.keys, input.ownerPub);

const jsOwner = await core.newOwner();
const jsDevice = await core.newDeviceKeys();
const entry = { keyId: jsDevice.keyId, name: 'Node', agreePub: jsDevice.agreePub, signPub: jsDevice.signPub };
const approval = await core.approve(jsOwner.key, core.OWNER, entry);
const registerAt = core.now();
const registerProof = await core.signWith(jsDevice.sign, core.registerStatement(jsDevice.keyId, 5, registerAt));

// Sealing for a workspace (a note sent to it): sealed here, opened by .NET.
const ws = input.inboundWs;
const agreeOk = await core.workspaceAgreeKey(ws);
const agreeForged = await core.workspaceAgreeKey({ ...ws, agreePub: jsDevice.agreePub });
const inboundRef = core.inboundRef(ws.name);
const file = await core.encryptInboundFile(inboundRef, new TextEncoder().encode('WEBVTT\n\nPat: the budget passed'));
const inbound = await core.sealInbound(inboundRef, ws.name, agreeOk, jsDevice.keyId, jsDevice.sign,
  new TextEncoder().encode(JSON.stringify({ title: 'Board meeting ✓', fileKey: file.key, fileNonce: file.nonce })));

// The match key, sealed here for .NET's devices (as the first approved device does), and its id.
const matchKey = core.fromB64u(input.matchKey);
const matchSealed = await core.seal(core.MATCH_KEY_REF, 'devices', core.now(), '2036-12-14T00:00:00.0000000Z', matchKey, input.matchRecipients, jsDevice.sign);
const matchId = await core.matchKeyId(matchKey);

const hostJson = JSON.stringify({ id: 'abcdefghijkl', op: 'create', name: 'work' });
const hostSignature = await core.signHost(jsDevice.sign, jsDevice.keyId, hostJson);
await writeFile(outputPath, JSON.stringify({
  host: { json: hostJson, signature: hostSignature },
  opened: opened ? new TextDecoder().decode(opened) : null,
  tamperedOpened: tampered !== null,
  validIds: valid.map(k => k.keyId),
  csRecoveryOk: (await core.fromRecovery(input.recovery, input.ownerPub)) !== null,
  csRecoveryTypoOk: (await core.fromRecovery('A' + input.recovery.slice(1) === input.recovery ? 'B' + input.recovery.slice(1) : 'A' + input.recovery.slice(1), input.ownerPub)) !== null,
  ownerFingerprint: await core.ownerFingerprint(input.ownerPub),
  ownerCheck: await core.ownerCheck(input.ownerPub, 'work'),
  nextVersions: [core.nextSettingsVersion(5, 1000000), core.nextSettingsVersion(2000, 1000000), core.nextSettingsVersion(undefined, 1000000)],
  jsOwner: { ownerPub: jsOwner.ownerPub, recovery: jsOwner.recovery },
  jsDevice: { keyId: jsDevice.keyId, agreePub: jsDevice.agreePub, signPub: jsDevice.signPub, fingerprint: await core.fingerprint(jsDevice.agreePub, jsDevice.signPub) },
  approval,
  register: { at: registerAt, proof: registerProof },
  inbound, inboundFile: core.b64u(file.encrypted), agreeOk: agreeOk === ws.agreePub, agreeForged: agreeForged !== null,
  match: { envelope: matchSealed, id: matchId },
}));
