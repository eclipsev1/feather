// Organic 7-puff breathing cloud orb (ported from MIT Echo bar.rs:294-479, adapted to Feather's sky/slate/gold palette).
// Stops requestAnimationFrame completely when calm/paused so idle CPU is ~0% and slow frames are 0.
const profiles = {
  connecting:  ['Connecting...', 1.4,  .014, .028, 0],
  idle:        ['Ready',         0.9,  .012, .024, 0],
  listening:   ['Listening',     1.35, .018, .048, 1],
  thinking:    ['Thinking',      2.15, .016, .045, 0],
  acting:      ['Working',       2.75, .018, .048, 0],
  interrupted: ['Stopped',       0,    0,    0,    0],
  success:     ['Done',          1.2,  .012, .024, 0],
  error:       ['Check status',  0.8,  .010, .020, 0],
  paused:      ['Paused',        0,    0,    0,    0]
};
const blues = ['#d8f6ff', '#7ee0fc', '#49affd', '#4788f7', '#8fa2ff', '#0f233a'];
const quiet = ['#dce7f0', '#b1c8da', '#8ca9c4', '#7591b8', '#98afc9', '#222d3a'];
const golds = ['#dcf8ff', '#6ee7ff', '#818cf8', '#c084fc', '#ffcf6e', '#1a1236'];
const clamp = (n, a = 0, b = 1) => Math.min(b, Math.max(a, n));

// 7-puff cloud geometry (angle deg, distance from center, radius) — MIT Echo bar.rs
const PUFFS = [
  [0, 0.0, 0.60],
  [-100, 0.40, 0.46],
  [-38, 0.44, 0.42],
  [22, 0.43, 0.45],
  [84, 0.42, 0.44],
  [146, 0.45, 0.40],
  [205, 0.43, 0.46]
];
const EDGE_N = 72;
const TAU = Math.PI * 2;
const TH_COS = new Float32Array(EDGE_N);
const TH_SIN = new Float32Array(EDGE_N);
for (let i = 0; i < EDGE_N; i++) {
  const th = -Math.PI + (i * TAU) / EDGE_N;
  TH_COS[i] = Math.cos(th);
  TH_SIN[i] = Math.sin(th);
}
const PUFF_XY = PUFFS.map(([ang, dist, r]) => {
  const rad = (ang * Math.PI) / 180;
  return [dist * Math.cos(rad), dist * Math.sin(rad), r];
});
const _best = new Float32Array(EDGE_N);
const _sm = new Float32Array(EDGE_N);

function cloudOutline(phase, amp, radius) {
  _best.fill(0);
  for (let j = 0; j < PUFF_XY.length; j++) {
    const [px, py, r0] = PUFF_XY[j];
    const r = amp > 0.0005 ? r0 * (1 + amp * Math.sin(phase + j * 1.7)) : r0;
    const p2mr2 = px * px + py * py - r * r;
    for (let i = 0; i < EDGE_N; i++) {
      const bd = px * TH_COS[i] + py * TH_SIN[i];
      const disc = bd * bd - p2mr2;
      if (disc >= 0) {
        const d = bd + Math.sqrt(disc);
        if (d > _best[i]) _best[i] = d;
      }
    }
  }
  let maxE = 0.001;
  for (let i = 0; i < EDGE_N; i++) {
    let sum = 0;
    for (let k = -2; k <= 2; k++) sum += _best[(i + EDGE_N + k) % EDGE_N];
    const avg = sum * 0.2;
    const v = Math.max(_best[i] * 0.6 + avg * 0.4, avg);
    _sm[i] = v;
    if (v > maxE) maxE = v;
  }
  const scale = (radius * 0.98) / maxE;
  let d = '';
  for (let i = 0; i < EDGE_N; i++) {
    const e = _sm[i] * scale;
    const x = (TH_COS[i] * e).toFixed(2);
    const y = (TH_SIN[i] * e).toFixed(2);
    d += (i === 0 ? 'M' : 'L') + x + ' ' + y;
  }
  return d + 'Z';
}

let _wakeMotion = () => {};
function wakeMotion() { _wakeMotion(); }

function startMotion(root, model, reduced) {
  const q = s => root.querySelector(s);
  const path = q('#drop'), lens = q('#refraction'), crystal = q('#crystal'), mark = q('#plume');
  const colors = [...root.querySelectorAll('#frost stop'), mark];
  const bars = [...root.querySelectorAll('#meter i')];
  const rgb = c => [1, 3, 5].map(i => parseInt(c.slice(i, i + 2), 16));
  const normal = blues.map(rgb), fast = golds.map(rgb), rest = quiet.map(rgb);
  let phase = 0, clockS = 0, level = 0, amp = 0, mute = -1, gold = -1, last = 0;
  let prevPath = '', prevTransform = '', rafId = 0;

  function draw(now) {
    rafId = 0;
    const elapsed = last ? Math.min(50, now - last) : 16;
    last = now;
    const { state, lightning } = model, still = reduced();
    const speed = lightning ? 1 : 0;
    const desat = ['connecting', 'paused', 'idle', 'interrupted'].includes(state) ? 1 : 0;
    const [, rate, breathe, baseAmp, react] = profiles[state] || profiles.listening;
    const glide = (a, b, ms) => a + (b - a) * (1 - Math.exp(-elapsed / ms));
    const rawLevel = react * model.level;
    level = !rate ? glide(level, 0, 120) : glide(level, Math.sqrt(clamp(rawLevel)), rawLevel > level ? 44 : 136);

    const colorMoving = gold < 0 || Math.abs(speed - gold) > .002 || Math.abs(desat - mute) > .002;
    if (colorMoving) {
      mute = mute < 0 || still || Math.abs(desat - mute) < .002 ? desat : glide(mute, desat, 108);
      gold = gold < 0 || still || Math.abs(speed - gold) < .002 ? speed : glide(gold, speed, 166);
      colors.forEach((el, i) => {
        if (!el) return;
        const c = normal[i].map((v, k) => Math.round((v + (rest[i][k] - v) * mute) * (1 - gold) + fast[i][k] * gold)).join(',');
        el.setAttribute(el === mark ? 'fill' : 'stop-color', 'rgb(' + c + ')');
      });
    }

    const active = !still && rate > 0;
    if (active) {
      const dt = elapsed * 0.001;
      clockS += dt;
      phase += dt * rate * (1 + 0.45 * gold + (state === 'listening' ? 0.9 * level : 0));
    }
    const targetAmp = active ? (baseAmp + (state === 'listening' ? 0.085 * level : 0)) : 0;
    amp = still ? 0 : glide(amp, targetAmp, 140);

    if (path) {
      const d = cloudOutline(phase, amp, 25.5);
      if (d !== prevPath) path.setAttribute('d', prevPath = d);
    }
    if (crystal) {
      const breathRate = state === 'listening' ? TAU / 1.4 : TAU / 5.0;
      const swell = active ? (Math.sin(clockS * breathRate) * breathe + (state === 'listening' ? 0.14 * level : 0)) : 0;
      const transform = 'scale(' + (1 + swell).toFixed(4) + ')';
      if (transform !== prevTransform) crystal.style.transform = prevTransform = transform;
    }
    if (lens && active) {
      const spinning = state === 'thinking' || state === 'acting';
      const ang = -2.27 + 0.35 * Math.sin(clockS * 0.5) + (spinning ? clockS * (state === 'acting' ? 2.2 : 1.5) : 0);
      lens.setAttribute('transform', 'translate(' + (Math.cos(ang) * 7.5).toFixed(2) + ' ' + (Math.sin(ang) * 7.5).toFixed(2) + ')');
    }
    if (bars.length === 3) {
      for (let i = 0; i < 3; i++) {
        const wave = !active ? 0.15 : 0.45 + 0.55 * Math.abs(Math.sin(now * 0.006 * Math.max(0.8, rate) + i * 1.15));
        const h = state === 'listening'
          ? 1 + clamp(level * 2.4 * (0.75 + i * 0.12), 0, 2.3)
          : state === 'thinking' || state === 'acting'
            ? 1 + wave * 1.7
            : 1;
        bars[i].style.transform = 'scaleY(' + h.toFixed(2) + ')';
      }
    }

    // Idle timer stop: when paused/interrupted/reduced-motion and transitions settled, sleep at 0 FPS.
    const needsNext = active || colorMoving || level > 0.004 || amp > 0.001;
    if (needsNext) {
      rafId = requestAnimationFrame(draw);
    } else {
      last = 0;
    }
  }

  _wakeMotion = () => {
    if (!rafId) rafId = requestAnimationFrame(draw);
  };
  _wakeMotion();
}
