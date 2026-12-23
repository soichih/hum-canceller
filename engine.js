// Hum canceller audio engine. No browser APIs in here, so it runs in an
// AudioWorklet and in Node tests alike. See README.md for how it works.
import { spectrum, peaks, fitTones } from './analysis.js';

export const DEC_TARGET = 1000; // analysis rate, Hz
const TAU = 2 * Math.PI;

function butterLP(fc, fs) { // 4th-order Butterworth low-pass as two biquads
  return [0.5411961, 1.3065630].map(q => {
    const w = TAU * fc / fs, c = Math.cos(w), al = Math.sin(w) / (2 * q), a0 = 1 + al;
    return { b0: (1 - c) / 2 / a0, b1: (1 - c) / a0, b2: (1 - c) / 2 / a0, a1: -2 * c / a0, a2: (1 - al) / a0 };
  });
}
class Decimator {
  constructor(fs, M) { this.sos = butterLP(200, fs).map(s => ({ ...s, z1: 0, z2: 0 })); this.M = M; }
  filter(x) {
    for (const s of this.sos) {
      const y = s.b0 * x + s.z1; s.z1 = s.b1 * x - s.a1 * y + s.z2; s.z2 = s.b2 * x - s.a2 * y; x = y;
    }
    return x;
  }
}
// Solve the small symmetric system A x = b in place.
function solve(A, b, n) {
  for (let i = 0; i < n; i++) A[i * n + i] *= 1 + 1e-6, A[i * n + i] += 1e-9;
  for (let i = 0; i < n; i++) {
    const p = A[i * n + i];
    for (let j = i + 1; j < n; j++) {
      const m = A[j * n + i] / p; if (!m) continue;
      for (let k = i; k < n; k++) A[j * n + k] -= m * A[i * n + k];
      b[j] -= m * b[i];
    }
  }
  for (let i = n - 1; i >= 0; i--) {
    for (let k = i + 1; k < n; k++) b[i] -= A[i * n + k] * b[k];
    b[i] /= A[i * n + i];
  }
  return b;
}
const cmul = (a, b) => [a[0] * b[0] - a[1] * b[1], a[0] * b[1] + a[1] * b[0]];
const cdiv = (a, b) => { const m = b[0] * b[0] + b[1] * b[1] + 1e-20; return [(a[0] * b[0] + a[1] * b[1]) / m, (a[1] * b[0] - a[0] * b[1]) / m]; };
const rot = p => [Math.cos(p), Math.sin(p)];

// What we believe about one tone: the hum h, how fast it is turning and changing d, and the speaker's effect s.
// A Kalman filter: every reading e = h + s * u (u is what we played) updates all three together, so drift is
// not mistaken for the speaker. Clock drift and a wandering hum both show up in d. It also learns how steady the hum is.
class Tracker {
  constructor(e, R, H) {
    this.x = [e, [0, 0], [0, 0]]; this.R = R; this.H = H; this.q = 1; this.left = 1; // left: share of the hum's power still heard, lately
    this.P = [[[R, 0], [0, 0], [0, 0]], [[0, 0], [(0.12 * H) ** 2, 0], [0, 0]], [[0, 0], [0, 0], [25, 0]]];
  }
  ahead(t) { return [this.x[0][0] + t * this.x[1][0], this.x[0][1] + t * this.x[1][1]]; }
  step(e, u, t) {
    const P = this.P, x = this.x, cj = z => [z[0], -z[1]], add = (a, b, g = 1) => [a[0] + g * b[0], a[1] + g * b[1]];
    x[0] = this.ahead(t); // time passes
    P[0][0][0] += 2 * t * P[0][1][0] + t * t * P[1][1][0]; P[0][1] = add(P[0][1], P[1][1], t); P[0][2] = add(P[0][2], P[1][2], t); P[1][0] = cj(P[0][1]); P[2][0] = cj(P[0][2]);
    const Q = this.q * (0.03 * this.H) ** 2 * t / 2.7; P[0][0][0] += Q * t * t / 3; P[0][1][0] += Q * t / 2; P[1][0][0] += Q * t / 2; P[1][1][0] += Q; P[2][2][0] += (DOUBT[0] + DOUBT[1] * Math.min(1, this.left)) * (x[2][0] ** 2 + x[2][1] ** 2);
    const k = [0, 1, 2].map(i => add(P[i][0], cmul(P[i][2], cj(u)))), V = k[0][0] + cmul(u, k[2])[0] + this.R, su = cmul(x[2], u), v = [e[0] - x[0][0] - su[0], e[1] - x[0][1] - su[1]];
    for (let i = 0; i < 3; i++) x[i] = add(x[i], cmul(k[i], v), 1 / V);
    for (let i = 0; i < 3; i++) for (let j = 0; j < 3; j++) P[i][j] = add(P[i][j], cmul(k[i], cj(k[j])), -1 / V);
    const nis = (v[0] ** 2 + v[1] ** 2) / V; this.q = Math.min(30, Math.max(0.02, this.q * Math.exp(0.15 * (Math.min(nis, 5) - 1)))); // surprised more than expected: the hum is less steady
    this.H += 0.1 * (Math.hypot(...x[0]) - this.H); this.left += 0.3 * (Math.min(2, (e[0] ** 2 + e[1] ** 2) / (this.H ** 2 + 1e-20)) - this.left);
  }
  sure() { return Math.hypot(...this.x[2]) / Math.sqrt(this.P[2][2][0]); } // is the speaker's effect real?
  retune(df) { // the oscillator moved by df: turn the picture with it
    const w = TAU * df; this.x[1] = [this.x[1][0] + w * this.x[0][1], this.x[1][1] - w * this.x[0][0]]; this.x[2] = cmul(this.x[2], rot(-w * 0.5));
  }
}
const LOOK = 1.5, WAIT = 1.2, START = 0.03;
// How fast to stop trusting the learned speaker effect, and a small alternating change in level that keeps it learnable.
// Both shrink when it is quiet and grow when the hum creeps back. Tuned in simulation.
const DOUBT = [0.002, 0.02], WIGGLE = 0.15;

export class Engine {
  constructor(fs, post = () => {}) {
    this.fs = fs; this.M = Math.round(fs / DEC_TARGET); this.fd = fs / this.M; this.post = post;
    this.dIn = new Decimator(fs, this.M); this.dOut = new Decimator(fs, this.M);
    this.cnt = 0; this.n = 0; this.mode = 'idle';
    this.N = 16384; // history, decimated samples (power of 2)
    this.x = new Float64Array(this.N);
    this.chunkX = new Float32Array(100); this.chunkR = new Float32Array(100); this.ci = 0;
    this.fade = 0; this.cap = 0.2;
  }
  stop() { this.pending = null; this.stopping = true; }
  start(cfg) { // fade out whatever is playing, then switch
    this.pending = cfg; this.stopping = true; if (this.mode === 'idle') this.begin();
  }
  begin() {
    const c = this.pending; this.pending = null; this.stopping = false; this.fade = 0; this.t = 0;
    if (!c) { this.mode = 'idle'; this.post({ type: 'mode', mode: 'idle' }); return; }
    this.mode = c.mode; this.cap = Math.min(0.5, c.level ?? 0.2);
    if (c.mode === 'tone') { this.ph = 0; this.f = c.f; }
    if (c.mode === 'bursts') this.bu = c.plan;
    if (c.mode === 'auto') this.beginAuto();
    this.post({ type: 'mode', mode: this.mode, n: this.n });
  }
  // ---------- find the hum, nudge it, learn from what the microphone hears, keep adjusting ----------
  beginAuto() { this.active = true; this.trips = 0; this.good = 0; this.listen(); }
  sec(t) { return Math.round(t * this.fd); }
  listen() { this.state = 'listen'; this.tones = []; this.next = this.n + this.sec(8); this.from = this.n; }
  setActive(on) { // pause for a comparison: go silent but remember where we were
    if (this.mode !== 'auto' || on === this.active) return; this.active = on;
    if (this.state !== 'on') return;
    for (const o of this.tones) { if (!on) { o.keep = o.T; o.T = [0, 0]; } else if (o.keep) { o.T = o.keep; o.keep = null; } }
    this.next = this.n + this.sec(WAIT + LOOK);
  }
  findHum() { // steady tones standing well clear of the background
    const L = Math.min(this.n - this.from, this.sec(12)), x = this.last(L), sp = spectrum(x, this.fd, 16384);
    const near = p => { const i = Math.round(p.f / sp.df), w = Math.round(8 / sp.df); return Float64Array.from(sp.a.slice(Math.max(0, i - w), i + w)).sort()[w]; };
    const P = peaks(sp, 28, 70, 3).filter(p => p.a > 6 * near(p)), n = this.sec(LOOK), W = Math.floor(L / n), out = [];
    P.forEach((p, k) => { // follow its phase from window to window: that gives the exact pitch, and how noisy a reading is
      let f = p.f, z, noise = 0;
      for (let it = 0; it < 3; it++) {
        z = Array.from({ length: W }, (_, j) => cmul(fitTones(x, j * n, n, P.map((q, i) => i === k ? f : q.f), this.fd)[k], rot(-TAU * f * j * n / this.fd)));
        let r = [0, 0]; for (let j = 1; j < W; j++) { const c = cmul(z[j], [z[j - 1][0], -z[j - 1][1]]); r[0] += c[0]; r[1] += c[1]; }
        if (it < 2) f += Math.atan2(r[1], r[0]) / TAU / (n / this.fd);
      }
      const m = [0, 1].map(c => z.reduce((s, v) => s + v[c], 0) / W); // noise: what is left after allowing for steady turning
      for (let j = 1; j < W - 1; j++) noise += ((z[j + 1][0] - 2 * z[j][0] + z[j - 1][0]) ** 2 + (z[j + 1][1] - 2 * z[j][1] + z[j - 1][1]) ** 2) / 6 / (W - 2);
      noise = Math.max(Math.sqrt(noise), 0.03 * p.a); if (Math.hypot(...m) > 2 * noise) out.push({ f, a: Math.hypot(...m), noise });
    });
    return out;
  }
  last(L) { return Float64Array.from({ length: L }, (_, j) => this.x[(this.n - L + 1 + j) & (this.N - 1)]); }
  auto() { // runs once per decision, about every 2.7 s
    if (this.state === 'listen') {
      const F = this.findHum(); this.next = this.n + this.sec(1); if (!F.length) return;
      this.tones = F.map(t => ({ f: t.f, f0: t.f, noise: t.noise, H: t.a, ph: 0, W: [0, 0], T: [0, 0], K: null, known: false, try: START, full: 0, side: 1, co: new Float64Array(this.N), si: new Float64Array(this.N) }));
      this.state = 'learn'; this.loud = 0; this.quiet = 0; this.skips = 0; this.rough = null; this.next = this.n + this.sec(LOOK) + 5; return;
    }
    const L = this.sec(LOOK), from = this.n - L + 1, x = this.last(L), E = this.fit(x, from, L); this.next = this.n + this.sec(WAIT + LOOK);
    // A door, a voice or a bump: the leftover sound jumps. Don't learn from that.
    let left = 0; for (let j = 0; j < L; j++) { let v = x[j]; const i = (from + j) & (this.N - 1); this.tones.forEach((o, k) => { v -= E[k][0] * o.co[i] - E[k][1] * o.si[i]; }); left += v * v; }
    if (this.rough !== null && left > 6 * this.rough) {
      this.rough *= 1.3;
      if (++this.skips > 4) for (const o of this.tones) o.T = [o.T[0] * 0.5, o.T[1] * 0.5]; // can't make sense of the microphone: let go
      return;
    }
    this.rough = this.rough === null ? left : this.rough + 0.2 * (left - this.rough); this.skips = 0;
    const share = this.cap / this.tones.length, STEP = WAIT + LOOK;
    this.tones.forEach((o, k) => {
      const e = o.E = E[k], u = o.T;
      if (!o.K) o.K = new Tracker(e, o.noise ** 2, o.H); else o.K.step(e, u, (this.n - o.at) / this.fd); o.at = this.n;
      const K = o.K, h = K.x[0], H = Math.hypot(...h); o.H = K.H;
      if (H > 4 * o.noise) { // put steady turning into the oscillator's own pitch
        const turn = (K.x[1][1] * h[0] - K.x[1][0] * h[1]) / (H * H) / TAU, f = Math.min(o.f0 + 0.6, Math.max(o.f0 - 0.6, o.f + 0.3 * turn)); K.retune(f - o.f); o.f = f;
      }
      if (!this.active) return;
      if (!o.known && K.sure() > 5) o.known = true;
      if (!o.known) { // not heard yet: push, then pull, louder each time
        if (Math.hypot(...u) > 0) { if (o.try >= share * 0.99 && ++o.full > 3) { o.dead = true; return; } o.try = Math.min(share, o.try * 2); }
        o.side = -o.side; o.T = [o.side * Math.min(o.try, share), 0]; return;
      }
      // Play the opposite of the hum as it will be when the sound arrives.
      const S = Math.hypot(...K.x[2]), c = cdiv(K.ahead(STEP), K.x[2]); let t = [-c[0], -c[1]];
      const max = Math.min(share, 1.6 * o.H / S), m = Math.hypot(...t); o.limited = m > share; if (m > max) t = [t[0] * max / m, t[1] * max / m];
      o.side = -o.side; const g = 1 + o.side * Math.min(0.2, WIGGLE * Math.sqrt(K.left)); t = [t[0] * g, t[1] * g];
      o.T = t;
      // No quieter after many tries though there is volume to spare: the speaker's effect was learned wrong. Start over, louder.
      o.stuck = !o.limited && Math.hypot(...e) > 0.75 * o.H && H > 4 * o.noise ? (o.stuck || 0) + 1 : 0;
      if (o.stuck >= 8) { o.K = null; o.known = false; o.stuck = o.full = 0; o.T = [0, 0]; o.try = Math.min(share, Math.max(0.05, 2 * m)); }
    });
    const dead = this.tones.filter(o => o.dead); if (dead.length) { this.tones = this.tones.filter(o => !o.dead); if (!this.tones.length) { this.post({ type: 'weak', f: dead.map(o => o.f) }); this.stop(); return; } }
    if (this.tones.some(o => !o.known)) { this.state = 'learn'; return; } this.state = 'on'; if (!this.active) return;
    const now = this.tones.reduce((s, o) => s + Math.hypot(...o.E) ** 2, 0), was = this.tones.reduce((s, o) => s + o.H ** 2, 0), floor = this.tones.reduce((s, o) => s + o.noise ** 2, 0);
    this.loud = now > 1.5 * was + 6 * floor ? this.loud + 1 : 0; this.good = now < was ? this.good + 1 : 0; if (this.good > 40) this.trips = 0;
    if (this.loud >= 2) { this.trips++; this.post({ type: 'trip', trips: this.trips }); if (this.trips >= 6) this.stop(); this.letGo(); return; }
    this.quiet = this.tones.every(o => Math.hypot(...o.K.x[0]) < 3 * o.noise) ? this.quiet + 1 : 0; if (this.quiet >= 5) this.letGo(); // hum has stopped
  }
  letGo() { for (const o of this.tones) o.T = [0, 0]; this.state = 'fade'; this.next = this.n + this.sec(1.5); }

  // One full-rate sample in, one out.
  tick(xin) {
    let y = 0;
    const m = this.mode, fs = this.fs;
    if (m === 'tone') { y = this.cap * Math.sin(this.ph); this.ph += TAU * this.f / fs; if (this.ph > TAU) this.ph -= TAU; }
    else if (m === 'bursts') { // silence, then short tones with gaps between them, then silence for the last one to arrive
      const s = this.bu, tt = this.t / fs; if (this.t === 0) s.j = 0; while (s.j < s.list.length && tt >= s.list[s.j].t + s.list[s.j].on) s.j++;
      const b = s.list[s.j], u = b ? tt - b.t : 0;
      if (tt >= s.end) { if (!this.stopping) this.stop(); }
      else if (b && u >= 0) y = this.cap * b.gain * b.sign * Math.min(1, u / 0.1, (b.on - u) / 0.1) * Math.sin(TAU * b.f * u);
    } else if (m === 'auto') {
      const a = 1 / (0.05 * fs);
      for (const o of this.tones) {
        o.W[0] += a * (o.T[0] - o.W[0]); o.W[1] += a * (o.T[1] - o.W[1]);
        o.c = Math.cos(o.ph); o.s = Math.sin(o.ph);
        y += o.W[0] * o.c - o.W[1] * o.s;
        o.ph += TAU * o.f / fs; if (o.ph > TAU) o.ph -= TAU;
      }
    }
    if (this.stopping) { this.fade -= 1 / (0.1 * fs); if (this.fade <= 0) { this.fade = 0; y = 0; this.begin(); } }
    else if (this.fade < 1) this.fade = Math.min(1, this.fade + 1 / (0.1 * fs));
    y *= this.fade; this.t++;
    if (y > 0.6) y = 0.6; else if (y < -0.6) y = -0.6;
    const xd = this.dIn.filter(xin), yd = this.dOut.filter(y);
    if (++this.cnt >= this.M) { this.cnt = 0; this.dec(xd, yd); }
    return y;
  }
  dec(x, r) {
    const i = this.n & (this.N - 1); this.x[i] = x;
    if (this.mode === 'auto') {
      for (const o of this.tones) if (o.c !== undefined) { o.co[i] = o.c; o.si[i] = o.s; }
      if (this.n >= this.next && !this.stopping) { if (this.state === 'fade') this.listen(); else this.auto(); }
      if (this.n % 250 === 0) this.report();
    }
    this.chunkX[this.ci] = x; this.chunkR[this.ci] = r;
    if (++this.ci === 100) { this.ci = 0; this.post({ type: 'data', n: this.n, x: this.chunkX.slice(), r: this.chunkR.slice() }); }
    this.n++;
  }
  fit(y, from, len) { // least squares: all tones together, in each oscillator's own frame
    const O = this.tones, K = O.length, n = 2 * K, A = new Float64Array(n * n), b = new Float64Array(n), v = new Float64Array(n), mask = this.N - 1;
    for (let j = 0; j < len; j++) {
      const i = (from + j) & mask;
      for (let k = 0; k < K; k++) { v[2 * k] = O[k].co[i]; v[2 * k + 1] = -O[k].si[i]; }
      for (let p = 0; p < n; p++) { b[p] += v[p] * y[j]; for (let q = p; q < n; q++) A[p * n + q] += v[p] * v[q]; }
    }
    for (let p = 0; p < n; p++) for (let q = 0; q < p; q++) A[p * n + q] = A[q * n + p];
    solve(A, b, n);
    return O.map((_, k) => [b[2 * k], b[2 * k + 1]]);
  }
  report() {
    const L = this.sec(1), E = this.state === 'on' ? this.fit(this.last(L), this.n - L + 1, L) : [];
    this.post({ type: 'auto', n: this.n, state: this.state === 'on' && !this.active ? 'paused' : this.state, waited: (this.n - this.from) / this.fd, limited: this.tones.some(o => o.limited),
      tones: this.tones.map((o, k) => ({ f: o.f, noise: o.H, heard: E[k] ? Math.hypot(...E[k]) : null, out: Math.hypot(...o.T), gain: o.known && o.K ? Math.hypot(...o.K.x[2]) : 0 })) }); // gain: how strongly the speaker arrives at the microphone
  }
}
