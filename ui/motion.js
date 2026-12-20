// Telemetry ring & voice meter motion for Feather's Obsidian Arc HUD bar.
const profiles = {
  connecting:  ['Initializing', 1.15, 0],
  idle:        ['Ready',        0.25, 0],
  listening:   ['Listening',    0.65, 1],
  thinking:    ['Thinking',     2.10, 0],
  acting:      ['Working',      2.80, 0],
  interrupted: ['Stopped',      0.00, 0],
  success:     ['Done',         0.55, 0],
  error:       ['Check status', 0.25, 0],
  paused:      ['Paused',       0.00, 0]
};
const teals = ['#2dd4bf', '#38bdf8', '#2dd4bf'];
const golds = ['#fbbf24', '#f59e0b', '#fbbf24'];
const mutes = ['#64748b', '#94a3b8', '#64748b'];
const clamp = (n, a = 0, b = 1) => Math.min(b, Math.max(a, n));

function startMotion(root, model, reduced) {
  const outer = root.querySelector('#ringOuter');
  const inner = root.querySelector('#ringInner');
  const stops = [...root.querySelectorAll('#fArc stop')];
  const plumeBot = root.querySelector('#plume path:nth-child(2)');
  const bars = [...root.querySelectorAll('#meter i')];
  let angle = 0, level = 0, last = 0, prevMode = '';

  function applyPalette(mode) {
    if (mode === prevMode) return;
    prevMode = mode;
    const pal = mode === 'gold' ? golds : mode === 'muted' ? mutes : teals;
    if (stops.length >= 2) {
      stops[0].setAttribute('stop-color', pal[0]);
      stops[1].setAttribute('stop-color', pal[1]);
    }
    if (plumeBot) plumeBot.setAttribute('fill', pal[2]);
  }

  function frame(now) {
    const dt = last ? Math.min(60, now - last) : 16;
    last = now;
    const still = reduced();
    const { state, lightning } = model;
    const [, rate, react] = profiles[state] || profiles.listening;
    const mode = lightning ? 'gold' : ['paused', 'interrupted', 'idle'].includes(state) ? 'muted' : 'teal';
    applyPalette(mode);

    const targetLevel = react ? model.level : (state === 'thinking' || state === 'acting' ? 0.42 : 0);
    const k = 1 - Math.exp(-dt / (targetLevel > level ? 45 : 130));
    level += (targetLevel - level) * k;

    if (!still && rate > 0) {
      angle = (angle + dt * 0.045 * rate * (lightning ? 1.55 : 1)) % 360;
      if (outer) outer.style.transform = `rotate(${angle.toFixed(1)}deg)`;
      if (inner) inner.style.transform = `rotate(${(-angle * 0.65).toFixed(1)}deg)`;
    }

    if (bars.length === 3) {
      for (let i = 0; i < 3; i++) {
        const wave = still || rate === 0 ? 0.15 : 0.45 + 0.55 * Math.abs(Math.sin(now * 0.006 * Math.max(0.8, rate) + i * 1.15));
        const h = state === 'listening'
          ? 1 + clamp(level * 2.7 * (0.75 + i * 0.12), 0, 2.5)
          : state === 'thinking' || state === 'acting'
            ? 1 + wave * 1.85
            : 1;
        bars[i].style.transform = `scaleY(${h.toFixed(2)})`;
      }
    }
    requestAnimationFrame(frame);
  }
  requestAnimationFrame(frame);
}
