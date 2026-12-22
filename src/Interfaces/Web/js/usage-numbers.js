// The usage page's sums (usage.js), apart from the page so they can be tested: days and hours, names, and adding rows up.

/** What each call was for (Store.Jobs), in words. */
export const JOB_NAMES = {
  chat: 'Chat', guest: 'Guests', phone: 'Phone, away from home', brief: 'Briefs', specialist: 'Specialists', embeddings: 'Search', captures: 'Captures',
  'topic-check': 'Topics: is it a new one', 'topic-package': 'Topics: summaries', 'topic-categorize': 'Topics: sorting',
  'email-triage': 'Email', 'email-recheck': 'Email, second look', 'email-sent': 'Sent email', 'mail-notices': 'Email notices', 'mail-scans': 'Mail scans',
  texts: 'Texts', 'texts-recheck': 'Texts, second look', ingest: 'Shared with Delta', 'meeting-notes': 'Meeting notes', bookings: 'Bookings', packages: 'Packages',
  'flight-status': 'Flight status', 'trip-notes': 'Trip notes', 'loop-quotes': 'Loops: quotes', 'loop-review': 'Loops: review', 'loop-merge': 'Loops: merging',
  'errand-kinds': 'Errands', 'calendar-kinds': 'Calendar', 'insight-review': 'Insights', watches: 'Watches', reflection: 'Reflection', curation: 'Tidying memories',
  'learning-eval': 'Learning checks', 'self-tune': 'Self-tuning', 'specialist-tune': 'Tuning specialists', 'life-profile': 'Life profile', people: 'People',
  drafts: 'Drafts', 'workspace-ingress': 'Asking workspaces', 'workspace-answer': "Answering Delta's questions", 'workspace-cleaner': 'Cleaning answers',
};
export const jobName = job => JOB_NAMES[job.split(':')[0]] ?? job;

export const EFFORTS = { high: 'High', medium: 'Medium', low: 'Low', default: "Model's default", none: 'None (local)', unknown: 'Not recorded' };
export const ENGINES = { claude: 'Claude', ollama: 'Ollama (local)' };

/** "claude-opus-5-5-20260901" is Claude Opus 5.5; any other model keeps its own name. */
export function modelName(model) {
  const m = /^claude-([a-z]+)-(\d{1,2})(?:-(\d{1,2}))?(?:-20\d{6})?$/.exec(model);
  return m ? `Claude ${m[1][0].toUpperCase()}${m[1].slice(1)} ${m[2]}${m[3] ? `.${m[3]}` : ''}` : model;
}

const utc = ymd => new Date(`${ymd}T00:00:00Z`);
const text = date => date.toISOString().slice(0, 10);
export const addDays = (day, n) => { const d = utc(day); d.setUTCDate(d.getUTCDate() + n); return text(d); };
export const daysIn = (from, to) => Math.round((utc(to) - utc(from)) / 864e5) + 1;

/** The first day of the month `n` months from the one a day is in. */
export const monthStart = (day, n = 0) => { const d = utc(day); return text(new Date(Date.UTC(d.getUTCFullYear(), d.getUTCMonth() + n, 1))); };

/**
 * The range before or after one, as long as it: whole months for whole months (the last may still be running), else as many
 * days. Never past today.
 */
export function moved(from, to, way, today) {
  const months = (Number(to.slice(0, 4)) - Number(from.slice(0, 4))) * 12 + Number(to.slice(5, 7)) - Number(from.slice(5, 7)) + 1;
  const whole = from === monthStart(from) && (to === addDays(monthStart(to, 1), -1) || to === today && daysIn(from, to) > 1);
  const days = daysIn(from, to);
  const start = whole ? monthStart(from, way * months) : addDays(from, way * days);
  const end = whole ? addDays(monthStart(start, months), -1) : addDays(to, way * days);
  return [start, end > today ? today : end];
}

/** Every hour, day or month of a range, as the report names them: an empty one is a gap in the bars, not left out. */
export function slots(from, to, by) {
  const list = [];
  if (by === 'month') {
    for (let m = monthStart(from); m <= to; m = monthStart(m, 1)) list.push(m.slice(0, 7));
    return list;
  }
  for (let d = from; d <= to; d = addDays(d, 1)) {
    if (by === 'day') list.push(d);
    else for (let hour = 0; hour < 24; hour++) list.push(`${d}T${String(hour).padStart(2, '0')}`);
  }
  return list;
}

/** The ways a range can be cut: enough bars to see a shape, and not so many they can't be told apart. */
export function stepsFor(from, to) {
  const days = daysIn(from, to);
  return [days <= 7 && 'hour', days > 1 && 'day', days > 31 && 'month'].filter(Boolean);
}
export const usualStep = (from, to) => { const days = daysIn(from, to); return days === 1 ? 'hour' : days <= 92 ? 'day' : 'month'; };

export const tokens = f => f.input + f.output + f.cacheRead + f.cacheWrite;
export const MEASURES = { cost: f => f.cost ?? 0, tokens, requests: f => f.requests };

const NOTHING = { requests: 0, input: 0, output: 0, cacheRead: 0, cacheWrite: 0, searches: 0, cost: 0, unpriced: 0 };

/** Rows' figures added up. What has no price adds nothing to the cost, and its tokens are counted in `unpriced`. */
export function total(rows) {
  const sum = { ...NOTHING };
  for (const { figures } of rows) for (const k of Object.keys(sum)) sum[k] += figures[k] ?? 0;
  return sum;
}

/** Rows together by what `of` says of each: a Map of key to its rows. */
export function groups(rows, of) {
  const found = new Map();
  for (const r of rows) {
    const k = of(r);
    if (found.has(k)) found.get(k).push(r); else found.set(k, [r]);
  }
  return found;
}

export const money = n => n > 0 && n < 0.01 ? '<$0.01' : n.toLocaleString('en-US', { style: 'currency', currency: 'USD' });
export const count = n => Math.round(n).toLocaleString('en-US');
/** As short as it goes: 1.2M, 340K. */
export const short = n => n.toLocaleString('en-US', { notation: 'compact', maximumFractionDigits: 1 });
/** A scale's step in dollars: as many decimals as it needs, and no more. */
export const moneyShort = n => n === 0 ? '$0' : n >= 1000 ? `$${short(n)}` : Number.isInteger(n) ? `$${n}` : `$${n < 0.01 ? Number(n.toFixed(5)) : n.toFixed(2)}`;
