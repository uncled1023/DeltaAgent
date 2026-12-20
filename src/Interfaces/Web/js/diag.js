// Measures how the website performs in the browser it's running in and reports it to Delta's log
// (POST /api/diag), once per page load when the address has ?diag (https://delta.example.com/?diag#chat),
// so slowness on a particular phone and browser can be traced to its cause:
// - frame rate (requestAnimationFrame gaps) with the orb animating, then for 4 s with it paused;
// - the orb's own script time per frame;
// - how long taps and keystrokes waited before the page handled them (Event Timing);
// - how long requests to Delta took (Resource Timing).
let started = false;

const stats = gaps => {
  if (!gaps.length) return null;
  const s = [...gaps].sort((a, b) => a - b), pick = q => +s[Math.min(s.length - 1, Math.floor(q * s.length))].toFixed(1);
  return { frames: gaps.length, fps: +(1000 / (gaps.reduce((a, b) => a + b, 0) / gaps.length)).toFixed(1), median: pick(.5), p95: pick(.95), worst: pick(1) };
};

function frameGaps(ms) {
  return new Promise(done => {
    const gaps = [];
    let last = 0, finished = false;
    const end = performance.now() + ms;
    const finish = () => { if (!finished) { finished = true; done(gaps); } };
    setTimeout(finish, ms + 500);  // a hidden tab gets no frames at all
    function tick(t) {
      if (finished) return;
      if (last) gaps.push(t - last);
      last = t;
      if (t < end && !document.hidden) requestAnimationFrame(tick); else finish();
    }
    requestAnimationFrame(tick);
  });
}

/** orb: the chat page's orb ({ stop, start, cost }); send: posts the report. */
export function startDiagnostics(orb, send) {
  if (started) return;
  started = true;

  const events = [];
  try {
    const observer = new PerformanceObserver(list => {
      for (const e of list.getEntries()) {
        events.push({ type: e.name, delay: Math.round(e.processingStart - e.startTime), handler: Math.round(e.processingEnd - e.processingStart), total: Math.round(e.duration) });
      }
    });
    observer.observe({ type: 'event', durationThreshold: 16, buffered: true });
  } catch { /* Event Timing not supported here */ }

  const canvas = document.getElementById('orb');
  const report = {
    ua: navigator.userAgent, dpr: devicePixelRatio, viewport: `${innerWidth}x${innerHeight}`,
    canvas: `${canvas.width}x${canvas.height} shown at ${canvas.clientWidth}px`, cores: navigator.hardwareConcurrency,
  };

  (async () => {
    await new Promise(r => setTimeout(r, 2500));  // let the page settle first
    if (document.hidden || document.getElementById('view-chat').hidden) return;
    report.withOrb = stats(await frameGaps(5000));
    report.orbCost = orb.cost;
    orb.stop();
    report.orbPaused = stats(await frameGaps(4000));
    if (!document.getElementById('view-chat').hidden) orb.start();
    send({ part: 'frames', ...report });

    // Then a minute of normal use: what the taps and keystrokes waited, and request times.
    await new Promise(r => setTimeout(r, 60000));
    report.part = 'use';
    const slow = events.filter(e => e.total >= 50);
    report.input = {
      measured: events.length,
      slow: slow.length,
      worst: [...events].sort((a, b) => b.total - a.total).slice(0, 8),
    };
    report.requests = performance.getEntriesByType('resource')
      .filter(r => r.name.includes('/api/'))
      .map(r => ({ url: new URL(r.name).pathname, ms: Math.round(r.duration), wait: Math.round(r.responseStart - r.requestStart) }))
      .slice(-25);
    report.orbCostLater = orb.cost;
    send(report);
  })().catch(() => {});
}
