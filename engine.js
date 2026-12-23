// Hum canceller audio engine. No browser APIs in here, so it runs in an
// AudioWorklet and in Node tests alike. See README.md for how it works.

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

export class Engine {
  constructor(fs, post = () => {}) {
    this.fs = fs; this.M = Math.round(fs / DEC_TARGET); this.fd = fs / this.M; this.post = post;
    this.dIn = new Decimator(fs, this.M); this.dOut = new Decimator(fs, this.M);
    this.cnt = 0; this.n = 0; this.mode = 'idle';
    this.N = 4096; // history, decimated samples (power of 2)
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
    if (c.mode === 'cancel') this.beginCancel(c);
    this.post({ type: 'mode', mode: this.mode, n: this.n });
  }
  beginCancel(c) {
    const mk = (f, S, pilot) => ({
      f, f0: f, S, pilot, ph: 0, W: [0, 0], T: [0, 0], D: [0, 0], rate: 0,
      ar: new Float64Array(this.N), ai: new Float64Array(this.N), // what was played, analytic
      co: new Float64Array(this.N), si: new Float64Array(this.N), // oscillator reference
    });
    this.tones = c.tones.map(t => mk(t.f, t.S, false));
    // S is re-interpolated as frequency moves: S(f) ~ S0 * exp(-j 2 pi (f - f0) gd)
    this.g = Math.max(0, Math.round(c.delay * this.fd)); this.gd = c.delay;
    this.L = Math.round((c.window ?? 0.7) * this.fd); this.beta = c.beta ?? 0.3;
    this.pilot = c.pilot ? mk(c.pilot.f, c.pilot.S, true) : null;
    if (this.pilot) this.pilot.W = [c.pilot.level, 0], this.pilot.T = [c.pilot.level, 0];
    this._o = null; this.P = null; // forget the last run's oscillators
    this.dtau = 0; this.pilotOk = false; this.active = c.active ?? true; this.n0 = this.n;
    this.guard = { state: 'listen', until: this.n + Math.round(3 * this.fd), base: null, bad: 0, trips: 0 };
    this.lost = 0;
  }
  setActive(on) { this.active = on; }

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
    } else if (m === 'cancel') {
      const a = 1 / (0.05 * fs);
      let mag = 0;
      for (const o of this.osc()) {
        o.W[0] += a * (o.T[0] - o.W[0]); o.W[1] += a * (o.T[1] - o.W[1]);
        o.c = Math.cos(o.ph); o.s = Math.sin(o.ph);
        y += o.W[0] * o.c - o.W[1] * o.s; mag += Math.hypot(o.W[0], o.W[1]);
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
  osc() { return this.pilot ? this._o ??= [...this.tones, this.pilot] : this.tones; }

  dec(x, r) {
    const i = this.n & (this.N - 1); this.x[i] = x;
    if (this.mode === 'cancel') {
      for (const o of this.osc()) if (o.c !== undefined) {
        o.co[i] = o.c; o.si[i] = o.s;
        o.ar[i] = (o.W[0] * o.c - o.W[1] * o.s) * this.fade; o.ai[i] = (o.W[0] * o.s + o.W[1] * o.c) * this.fade;
      }
      if (this.n - this.n0 > this.L + this.g + 50 && this.n % 50 === 0) this.update();
    }
    this.chunkX[this.ci] = x; this.chunkR[this.ci] = r;
    if (++this.ci === 100) { this.ci = 0; this.post({ type: 'data', n: this.n, x: this.chunkX.slice(), r: this.chunkR.slice() }); }
    this.n++;
  }
  Sat(o) { // speaker-to-mic response at the oscillator's present frequency, corrected for measured delay drift
    return cmul(o.S, rot(-TAU * ((o.f - o.f0) * this.gd + o.f * this.dtau)));
  }
  fit(y, from, len) { // least squares: all tones together, in each oscillator's own frame
    const O = this.osc(), K = O.length, n = 2 * K, A = new Float64Array(n * n), b = new Float64Array(n), v = new Float64Array(n), mask = this.N - 1;
    for (let j = 0; j < len; j++) {
      const i = (from + j) & mask;
      for (let k = 0; k < K; k++) { v[2 * k] = O[k].co[i]; v[2 * k + 1] = -O[k].si[i]; }
      for (let p = 0; p < n; p++) { b[p] += v[p] * y[j]; for (let q = p; q < n; q++) A[p * n + q] += v[p] * v[q]; }
    }
    for (let p = 0; p < n; p++) for (let q = 0; q < p; q++) A[p * n + q] = A[q * n + p];
    solve(A, b, n);
    return O.map((_, k) => [b[2 * k], b[2 * k + 1]]);
  }
  update() {
    const L = this.L, h = L >> 1, from = this.n - L + 1, mask = this.N - 1, d = new Float64Array(L), e = new Float64Array(L);
    // Noise estimate: microphone minus our own sound as it should arrive.
    const G = this.tones.map(o => cmul(this.Sat(o), rot(TAU * o.f * this.g / this.fd)));
    for (let j = 0; j < L; j++) {
      const i = (from + j) & mask, q = (from + j - this.g) & mask; let v = e[j] = this.x[i];
      this.tones.forEach((o, k) => { v -= G[k][0] * o.ar[q] - G[k][1] * o.ai[q]; });
      d[j] = v;
    }
    const A = this.fit(d.subarray(0, h), from, h), B = this.fit(d.subarray(h), from + h, L - h), Ef = this.fit(e, from, L);
    const K = this.tones.length;
    // Pilot: tells us how the speaker delay has moved since calibration.
    if (this.pilot) {
      // Averaged over a second or two before reading its phase, so a faint pilot still gives a steady answer.
      const P1 = cdiv(Ef[K], cmul(this.pilot.W, this.pilot.S)), P = this.P = this.P ? [0, 1].map(c => this.P[c] + 0.04 * (P1[c] - this.P[c])) : P1, p = Math.atan2(P[1], P[0]), mag = Math.hypot(P[0], P[1]);
      if (mag > 0.4 && mag < 2.5) {
        let dt = -p / (TAU * this.pilot.f); const per = 1 / this.pilot.f;
        dt -= per * Math.round((dt - this.dtau) / per);
        if (!this.pilotOk) { this.dtau = dt; this.pilotOk = true; }
        else if (Math.abs(dt - this.dtau) > 0.004) { if (++this.lost > 20) { this.lost = 0; this.trip('jump'); this.dtau = dt; } }
        else { this.dtau += 0.03 * (dt - this.dtau); this.lost = 0; }
      }
    }
    let tot = 0; const want = [];
    this.tones.forEach((o, k) => {
      const c = cmul(B[k], [A[k][0], -A[k][1]]), w = Math.atan2(c[1], c[0]) / (h / this.fd); // rad/s we are off by
      const coh = Math.hypot(B[k][0], B[k][1]) * Math.hypot(A[k][0], A[k][1]) > 0;
      if (coh) o.f = Math.min(o.f0 + 0.8, Math.max(o.f0 - 0.8, o.f + 0.05 * w / TAU));
      const look = rot(Math.max(-1, Math.min(1, w * (L / 4 / this.fd + this.gd) * 0.5)));
      const mean = [(A[k][0] + B[k][0]) / 2, (A[k][1] + B[k][1]) / 2];
      o.D = cmul(mean, look); o.E = Ef[k];
      const t = cdiv(o.D, this.Sat(o)); want.push([-t[0], -t[1]]); tot += Math.hypot(t[0], t[1]);
    });
    const lim = tot > this.cap ? this.cap / tot : 1; this.limited = lim < 1;
    this.supervise(Ef);
    const on = this.active && this.guard.state === 'on';
    this.tones.forEach((o, k) => {
      const tx = on ? want[k][0] * lim : 0, ty = on ? want[k][1] * lim : 0, b = on ? this.beta : 1;
      o.T = [o.T[0] + b * (tx - o.T[0]), o.T[1] + b * (ty - o.T[1])];
    });
    if (this.n % 250 === 0) this.post({
      type: 'cancel', n: this.n, state: this.active ? this.guard.state : 'paused', limited: this.limited, dtau: this.dtau, pilotOk: this.pilotOk,
      tones: this.tones.map(o => ({ f: o.f, noise: Math.hypot(...o.D), heard: Math.hypot(...o.E), out: Math.hypot(...o.T) })),
    });
  }
  trip(why) { const g = this.guard; g.state = 'listen'; g.until = this.n + Math.round((this.L / this.fd + this.gd + 2) * this.fd); g.bad = 0; g.trips++; this.post({ type: 'trip', why, trips: g.trips }); if (g.trips >= 6) { g.state = 'stopped'; this.stop(); } }
  supervise(E) { // mute and re-check if the hum at the mic is louder than it was with the speaker silent
    const g = this.guard, p = this.tones.reduce((s, _, k) => s + E[k][0] ** 2 + E[k][1] ** 2, 0);
    if (g.state === 'listen') { g.acc = (g.acc || 0) + p; g.cnt = (g.cnt || 0) + 1; if (this.n >= g.until) { g.base = g.acc / g.cnt; g.acc = g.cnt = 0; g.state = 'on'; g.since = this.n; } return; }
    if (g.state !== 'on') return;
    g.avg = g.avg === undefined ? p : g.avg + 0.05 * (p - g.avg);
    g.bad = g.avg > 1.6 * g.base ? g.bad + 1 : 0; // about +2 dB
    if (g.bad > 40) { g.avg = undefined; this.trip('louder'); }
    else if (this.n - g.since > 120 * this.fd) g.trips = 0, g.since = this.n;
  }
}
