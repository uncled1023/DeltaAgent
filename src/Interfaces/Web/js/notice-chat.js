// A notice's own chat ("Talk to Delta about it"): the notice as a card at the top, what's been said about it, and a box to
// say more. It's a thread of its own on Delta (never the main conversation), so Chat doesn't show it and it picks up where
// it left off the next time the notice is opened.
import { api, h, icon, dialog, SignedOut, toast } from './ui.js';
import { userNode, deltaNode, renderText, cardsNode, meta, streamAsk } from './chat.js';

const touch = matchMedia('(pointer: coarse)').matches;

/** Opens the notice's chat; resolves true when something was said in it (the notice may have changed or gone). */
export async function openNoticeChat(i) {
  let said = false, busy = false;
  const card = h('div', {}, noticeCard({ title: i.title, detail: i.detail, when: i.when }));
  const messages = h('div', { class: 'messages' });
  const thread = h('div', { class: 'notice-thread' }, card, messages);
  const input = h('textarea', { rows: 1, placeholder: 'What should Delta know about it?', attrs: { 'aria-label': 'Message', enterkeyhint: touch ? 'enter' : 'send', autocomplete: 'off' } });
  const send = h('button', { class: 'send', type: 'submit', attrs: { 'aria-label': 'Send', title: 'Send' } }, icon('send', 22));
  const composer = h('form', { class: 'composer', attrs: { autocomplete: 'off' } }, input, send);
  const follow = () => { thread.scrollTop = thread.scrollHeight; };
  const grow = () => { input.style.height = 'auto'; input.style.height = `${Math.min(input.scrollHeight, 168)}px`; };

  input.addEventListener('input', grow);
  input.addEventListener('keydown', e => {
    if (e.key === 'Enter' && !e.shiftKey && !e.isComposing && !touch) { e.preventDefault(); composer.requestSubmit(); }
  });
  send.addEventListener('pointerdown', e => e.preventDefault());
  composer.addEventListener('submit', async e => {
    e.preventDefault();
    const text = input.value.trim();
    if (!text || busy) return;
    busy = true;
    send.disabled = true;
    input.value = '';
    grow();
    messages.append(userNode(text));
    const reply = deltaNode('');
    reply.body.classList.add('typing');
    messages.append(reply.box);
    follow();
    try {
      // Any workspace's notice by its global id (an older page's by its number).
      const done = await streamAsk(i.gid ? { text, source: 'web', noticeGid: i.gid } : { text, source: 'web', notice: i.id }, reply, follow);
      said = true;
      reply.body.classList.remove('typing');
      renderText(reply.body, done.reply);
      const cards = cardsNode(done.cards);
      if (cards) reply.box.append(cards);
      reply.box.append(meta(done.tools ?? [], new Date().toISOString()));
      refresh();  // it may have been dismissed or marked done
    } catch (err) {
      reply.body.classList.remove('typing');
      if (err instanceof SignedOut) return;
      renderText(reply.body, err.message);
      reply.box.classList.add('failed');
    } finally {
      busy = false;
      send.disabled = false;
      follow();
    }
  });

  // What's been said about it before, and the notice as it is now.
  async function refresh(withMessages = false) {
    try {
      const talk = await api('GET', i.gid ? `/notices/${encodeURIComponent(i.gid)}/talk` : `/insights/${i.id}/talk`);
      card.replaceChildren(noticeCard(talk.notice));
      if (withMessages) {
        messages.replaceChildren(...talk.messages.map(m => m.role === 'user'
          ? userNode(m.text, m.time)
          : deltaNode(m.text, m.tools ?? [], m.time, m.cards).box));
        follow();
      }
    } catch (e) {
      if (!(e instanceof SignedOut)) toast(`Couldn't load what was said about it: ${e.message}`);
    }
  }

  const closed = dialog({ title: 'Talk to Delta', wide: true, className: 'notice-chat', body: [thread, composer] });
  refresh(true);
  if (!touch) input.focus();
  await closed;
  return said;

  /** The notice as a card: where it came from and when, its title and what it said; its state once it's settled. */
  function noticeCard(n) {
    const settled = n.status && n.status !== 'active'
      ? { done: 'Marked done', dismissed: 'Dismissed', muted: 'Muted', resolved: 'No longer showing' }[n.status] ?? n.status : null;
    return h('section', { class: 'notice-card', attrs: { 'aria-label': 'The notice' } },
      h('div', { class: 'notice-card-head' }, icon('bolt', 16),
        h('span', { text: ['Delta noticed', n.from ? `from the ${n.from}` : null, n.when].filter(Boolean).join(' · ') }),
        settled ? h('span', { class: 'chip', text: settled }) : null),
      h('div', { class: 'item-title normal', text: n.title }),
      n.detail ? h('div', { class: 'item-sub wrap', text: n.detail }) : null);
  }
}
