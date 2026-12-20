// Restored original pearl/champagne palette & droplet motion inside the horizontal HUD bar.
const profiles = {
  connecting:  ['Connecting...', 1.56, .013, .32, 0],
  idle:        ['Ready',         0.98, .008, .16, 0],
  listening:   ['Listening',     1.35, .012, .28, 1],
  thinking:    ['Thinking',      2.52, .018, .92, 0],
  acting:      ['Working',       3.78, .021, .82, 0],
  interrupted: ['Stopped',       0,    0,    0,   0],
  success:     ['Done',          1.2,  .007, .12, 0],
  error:       ['Check status',  1,    .009, .14, 0],
  paused:      ['Paused',        0,    0,    0,   0]
};
const blues = ['#9cf2f9', '#63d4fa', '#49affd', '#4788f7', '#949eff', '#112339'];
const quiet = ['#b4d2e6', '#98bbd4', '#87a6cb', '#7a96c2', '#a2b8d9', '#232d39'];
const golds = ['#fff2ca', '#ffe4a6', '#ffca74', '#efa55d', '#ffd198', '#39230e'];
const clamp = (n, a = 0, b = 1) => Math.min(b, Math.max(a, n));
const contour = [-25.7,4.4,-26.3,-8.4,-15.7,-19.6,-1.5,-23.5,6.7,-25.8,15.9,-28.3,20.7,-23.6,25.4,-19,26.7,-7.8,25.4,1.3,23.4,15.2,14.8,25.8,.2,26,-14.2,26.2,-25.1,17.7,-25.7,4.4];

function outline(t, warp, sound) {
  const a = Math.cos(t * .93) * warp, b = Math.sin(t * 1.13) * warp, c = Math.sin(t * .81) * warp;
  const offsets = [-b,a,-b,a,a,b,c,b,c,b,a,-c-sound,a,-c-sound,a,-c-sound,b,-a,b,-a,b,-a,-c,a,-c,a,-c,a,-b,a,-b,a];
  const pts = contour.map((x, i) => (x + offsets[i]).toFixed(2));
  return 'M' + pts.slice(0, 2).join(' ') + 'C' + pts.slice(2).join(' ') + 'Z';
}

function startMotion(root, model, reduced) {
  const q = s => root.querySelector(s);
  const path = q('#drop'), lens = q('#refraction'), crystal = q('#crystal'), mark = q('#plume');
  const colors = [...root.querySelectorAll('#frost stop'), mark];
  const bars = [...root.querySelectorAll('#meter i')];
  const rgb = c => [1, 3, 5].map(i => parseInt(c.slice(i, i + 2), 16));
  const normal = blues.map(rgb), fast = golds.map(rgb), rest = quiet.map(rgb);
  let phase = 0, level = 0, warp = 0, mute = -1, gold = -1, last = 0, prevPath = '', prevTransform = '';

  function draw(now) {
    const elapsed = last ? Math.min(60, now - last) : 16;
    last = now;
    const { state, lightning } = model, still = reduced();
    const speed = lightning ? 1 : 0;
    const desat = ['connecting', 'paused', 'idle', 'interrupted'].includes(state) ? 1 : 0;
    const [, rate, breathe, strength, react] = profiles[state] || profiles.listening;
    const glide = (a, b, ms) => a + (b - a) * (1 - Math.exp(-elapsed / ms));
    const target = react * model.level;
    level = !rate ? 0 : glide(level, target, target > level ? 44 : 136);

    if (gold < 0 || Math.abs(speed - gold) > .001 || Math.abs(desat - mute) > .001) {
      mute = mute < 0 || still || Math.abs(desat - mute) < .002 ? desat : glide(mute, desat, 108);
      gold = gold < 0 || still || Math.abs(speed - gold) < .002 ? speed : glide(gold, speed, 166);
      colors.forEach((el, i) => {
        if (!el) return;
        const c = normal[i].map((v, k) => Math.round((v + (rest[i][k] - v) * mute) * (1 - gold) + fast[i][k] * gold)).join(',');
        el.setAttribute(el === mark ? 'fill' : 'stop-color', 'rgb(' + c + ')');
      });
    }
    if (!still) phase += elapsed * .001 * rate * (1 + .45 * gold);
    warp = still || !rate ? 0 : glide(warp, strength * (1 + gold * .32) + level * .62, 142);
    if (path) {
      const d = outline(phase, warp, still ? 0 : level);
      if (d !== prevPath) path.setAttribute('d', prevPath = d);
    }
    if (crystal) {
      const amount = still ? 0 : Math.sin(phase) * breathe + level * .07;
      const transform = 'scale(' + (1 + amount).toFixed(4) + ')';
      if (transform !== prevTransform) crystal.style.transform = prevTransform = transform;
    }
    if (lens && !still && rate) {
      lens.setAttribute('transform', 'translate(' + (Math.cos(phase) * 2.8 * warp).toFixed(2) + ' ' + (Math.sin(phase * 1.35) * 3.6 * warp).toFixed(2) + ')');
    }
    if (bars.length === 3) {
      for (let i = 0; i < 3; i++) {
        const wave = still || rate === 0 ? 0.15 : 0.45 + 0.55 * Math.abs(Math.sin(now * 0.006 * Math.max(0.8, rate) + i * 1.15));
        const h = state === 'listening'
          ? 1 + clamp(level * 2.7 * (0.75 + i * 0.12), 0, 2.4)
          : state === 'thinking' || state === 'acting'
            ? 1 + wave * 1.75
            : 1;
        bars[i].style.transform = 'scaleY(' + h.toFixed(2) + ')';
      }
    }
    requestAnimationFrame(draw);
  }
  requestAnimationFrame(draw);
}
