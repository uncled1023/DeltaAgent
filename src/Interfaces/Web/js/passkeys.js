// Passkeys (docs/architecture/passkeys.md): making one in Settings, and signing in with one. The browser and whatever keeps
// the passkey do the work; Delta checks what they sign.
import { api } from './ui.js';

const bytes = text => Uint8Array.from(atob(text.replaceAll('-', '+').replaceAll('_', '/')), c => c.charCodeAt(0));
const text = buffer => btoa(String.fromCharCode(...new Uint8Array(buffer))).replaceAll('+', '-').replaceAll('/', '_').replace(/=+$/, '');

// Browsers don't allow them at an IP address, even with HTTPS.
const atAnIp = () => /^[\d.]+$|^\[/.test(location.hostname);
export const supported = () => isSecureContext && !!globalThis.PublicKeyCredential && !atAnIp();
export const whyNot = () => !isSecureContext || atAnIp()
  ? 'Browsers allow passkeys only at an HTTPS address with a domain name. Open Delta at that address to add one.'
  : "This browser doesn't support passkeys.";

/** What to say when it failed: the browser's own errors (cancelled, timed out) say nothing useful. */
export const why = (error, otherwise) => error?.name === 'InvalidStateError' ? 'This device already has a passkey for Delta.'
  : error instanceof DOMException ? otherwise : error.message;

/** Makes a passkey and has Delta keep it. */
export async function add(password, name) {
  const make = await api('POST', '/account/passkeys/options', { current: password });
  const made = await navigator.credentials.create({ publicKey: {
    rp: { name: 'Delta' },  // no id: it's this page's domain
    user: { id: bytes(make.userHandle), name: make.username, displayName: make.username },
    challenge: bytes(make.challenge),
    pubKeyCredParams: make.algorithms.map(alg => ({ type: 'public-key', alg })),
    excludeCredentials: make.have.map(id => ({ type: 'public-key', id: bytes(id) })),
    authenticatorSelection: { residentKey: 'required', requireResidentKey: true, userVerification: 'required' },
    attestation: 'none',
    timeout: make.timeout,
  } });
  await api('POST', '/account/passkeys', {
    id: text(made.rawId), clientData: text(made.response.clientDataJSON), attestation: text(made.response.attestationObject), name,
  });
}

let waiting = null;  // the request that's out: a browser takes one at a time
let renew = 0;

/** Ends whatever is being asked; what's asked next is the only one. */
export function stop() {
  clearTimeout(renew);
  waiting?.abort();
  waiting = null;
}

async function ask(mine, quiet) {
  const { challenge, timeout } = await api('POST', '/login/passkey/options');
  const got = await navigator.credentials.get({ signal: mine.signal, ...(quiet ? { mediation: 'conditional' } : {}),
    publicKey: { challenge: bytes(challenge), userVerification: 'required', timeout } });
  return {
    id: text(got.rawId), clientData: text(got.response.clientDataJSON), authenticatorData: text(got.response.authenticatorData),
    signature: text(got.response.signature), userHandle: got.response.userHandle ? text(got.response.userHandle) : null,
  };
}

/** Asks for a passkey now, and returns the signed challenge for Delta. */
export function use() {
  stop();
  waiting = new AbortController();
  return ask(waiting, false);
}

/** Has the browser offer passkeys in the username box, where it can; `then` gets the signed challenge if one is picked. */
export async function offer(then) {
  stop();
  const mine = waiting = new AbortController();
  try {
    if (!supported() || !await PublicKeyCredential.isConditionalMediationAvailable?.() || mine.signal.aborted) return;
    // The page may sit open for hours, and a challenge lasts five minutes: a new one before it runs out.
    renew = setTimeout(() => offer(then), 4 * 60 * 1000);
    const answer = await ask(mine, true);
    if (mine.signal.aborted) return;
    clearTimeout(renew);
    await then(answer);
  } catch { /* none picked, or the button was used instead */ }
}
