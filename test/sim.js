// A pretend bedroom: noise + delayed speaker with reflections -> microphone.
import { Engine } from '../engine.js';
import { burstResponse, burstPlan, probePlan, nextLevel, START } from '../analysis.js';
export function rng(s = 1) { return () => { let t = s += 0x6D2B79F5; t = Math.imul(t ^ t >>> 15, t | 1); t ^= t + Math.imul(t ^ t >>> 7, t | 61); return ((t ^ t >>> 14) >>> 0) / 4294967296; }; }
export class Room {
  constructor({ delay = 0.2, gain = 0.3, fs = 48000, noise, delayAt }) {
    Object.assign(this, { fs, noise, delay, gain }); this.delayAt = delayAt || (() => delay); this.buf = new Float32Array(1 << 17); this.i = 0;
    this.data = []; this.msgs = []; this.eng = new Engine(fs, m => m.type === 'data' ? this.data.push(m) : this.msgs.push(m));
  }
  get(d) { const p = this.i - d * this.fs, a = Math.floor(p), u = p - a, m = 131071; return this.buf[a & m] * (1 - u) + this.buf[(a + 1) & m] * u; }
  run(sec, onSample) { // returns noise-only and mic streams
    const n = Math.round(sec * this.fs), e = new Float32Array(n), d = new Float32Array(n);
    for (let k = 0; k < n; k++) {
      const t = this.i / this.fs, D = this.delayAt(t), nz = this.noise(t, this.i);
      const x = nz + this.gain * (this.get(D) + 0.4 * this.get(D + 0.011) - 0.25 * this.get(D + 0.027));
      e[k] = x; d[k] = nz; this.buf[this.i & 131071] = this.eng.tick(x); this.i++;
    }
    return { e, d };
  }
  autoCalibrate(limit) { // as the page does it
    let lv = Math.min(START, limit), z; const tried = [];
    do { tried.push(lv); z = nextLevel(this.calibrate(lv, probePlan()), lv, limit); lv = z.level; } while (z.again);
    return { c: this.calibrate(lv, burstPlan({ gain: z.gain })), tried, level: lv };
  }
  calibrate(level = 0.2, plan = burstPlan()) {
    this.data = []; this.eng.start({ mode: 'bursts', plan, level });
    const n0 = this.eng.n; this.run(plan.end + 0.5); const x = [], r = [];
    for (const m of this.data) for (let i = 0; i < 100; i++) if (m.n - 99 + i >= n0) { x.push(m.x[i]); r.push(m.r[i]); }
    return burstResponse(x, r, this.eng.fd, plan);
  }
}
// Level in a band around the hum, dB ratio e/d
export function bandDb(e, d, fs, lo, hi) {
  const M = 200, dec = z => { const o = []; let s = 0; for (let i = 0; i < z.length; i++) { s += z[i]; if (i % M === M - 1) { o.push(s / M); s = 0; } } return o; };
  const P = z => { z = dec(z); const n = z.length, f = fs / M; let p = 0; for (let q = lo; q <= hi; q += 0.1) { let a = 0, b = 0; for (let i = 0; i < n; i++) { const w = 0.5 - 0.5 * Math.cos(2 * Math.PI * i / n); a += w * z[i] * Math.cos(2 * Math.PI * q * i / f); b += w * z[i] * Math.sin(2 * Math.PI * q * i / f); } p += a * a + b * b; } return p; };
  return 10 * Math.log10(P(e) / P(d));
}
