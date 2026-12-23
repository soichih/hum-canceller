// Offline maths on the 1 kHz stream: FFT, spectrum peaks, speaker response, delay tracking.
const TAU = 2 * Math.PI;
export function fft(re, im, inv = false) {
  const n = re.length;
  for (let i = 1, j = 0; i < n; i++) { let b = n >> 1; for (; j & b; b >>= 1) j ^= b; j ^= b; if (i < j) { [re[i], re[j]] = [re[j], re[i]]; [im[i], im[j]] = [im[j], im[i]]; } }
  for (let len = 2; len <= n; len <<= 1) {
    const a = (inv ? 1 : -1) * TAU / len;
    for (let k = 0; k < len / 2; k++) {
      const c = Math.cos(a * k), s = Math.sin(a * k);
      for (let i = k; i < n; i += len) { const j = i + len / 2, r = re[j] * c - im[j] * s, q = re[j] * s + im[j] * c; re[j] = re[i] - r; im[j] = im[i] - q; re[i] += r; im[i] += q; }
    }
  }
  if (inv) for (let i = 0; i < n; i++) re[i] /= n, im[i] /= n;
}
export function spectrum(x, fd, nfft = 32768) { // amplitude spectrum, Hann window
  const re = new Float64Array(nfft), im = new Float64Array(nfft), n = Math.min(x.length, nfft), o = x.length - n; let m = 0;
  for (let i = 0; i < n; i++) m += x[o + i]; m /= n;
  for (let i = 0; i < n; i++) re[i] = (x[o + i] - m) * (0.5 - 0.5 * Math.cos(TAU * i / n)) * 4 / n;
  fft(re, im); const a = new Float64Array(nfft / 2); for (let i = 0; i < a.length; i++) a[i] = Math.hypot(re[i], im[i]);
  return { a, df: fd / nfft, res: 2 * fd / n };
}
export function peaks(sp, lo, hi, max = 3) {
  const { a, df, res } = sp, p = [], band = Array.from(a.slice(Math.floor(lo / df), Math.ceil(hi / df))).sort((x, y) => x - y), med = band[band.length >> 1] || 0;
  for (let i = Math.max(1, Math.ceil(lo / df)); i * df <= hi; i++) if (a[i] > a[i - 1] && a[i] >= a[i + 1]) p.push({ f: i * df, a: a[i] });
  p.sort((x, y) => y.a - x.a); const out = [];
  for (const q of p) if (out.length < max && q.a > 3 * med && q.a > 0.35 * p[0].a && out.every(o => Math.abs(o.f - q.f) > Math.max(1, res * 1.2))) out.push(q);
  return out.sort((x, y) => x.f - y.f);
}
// ---------- speaker measurement: tones switched on and off ----------
export const TONES = [32, 34, 36, 38.2, 40.3, 42.5, 47, 52, 65, 75, 95, 130, 165]; // the top two are only for timing: any speaker can play them
export const HEARD = 3; // a tone counts as heard when it is this many times its own uncertainty
const PROBE = [32, 36, 40.3, 75, 130];
export function burstPlan({ tones = TONES, rounds = 3, gain = () => 1 } = {}) { // each round plays every tone once, in a mixed order; the sign flips between rounds
  const K = tones.length, step = K > 5 ? 5 : 2, list = [], lead = 5; let t = lead;
  for (let r = 0; r < rounds; r++) for (let i = 0; i < K; i++) { const k = (i * step + r * 3) % K, on = tones[k] < 45 ? 3.2 : 1.4; list.push({ k, f: tones[k], r, on, t, gain: gain(tones[k]), sign: r % 2 ? -1 : 1 }); t += on + 0.5; } // low tones are faint, so they play longer
  return { tones, list, lead, end: t + 1.5 };
}
export const probePlan = () => burstPlan({ tones: PROBE, rounds: 1 });
// After a quick probe: go up, settle on a level, or give up. Never above the limit.
export const START = 0.06, WANT = 5; // one probe round at 5 gives about 8 over three rounds
export function nextLevel(c, level, limit) {
  const low = Math.min(c.snr(34), c.snr(37)), atLimit = level > limit * 0.98, buzz = c.buzz.some(b => b > 1.5);
  if (low < WANT && !atLimit && !buzz) return { level: Math.min(limit, level * (low > 1.5 ? Math.min(3, 1.2 * WANT / low) : 3)), again: true };
  // High tones are easy to hear, so play them quieter.
  const g = f => { const q = c.snr(f < 100 ? 75 : 130); return f < 60 ? 1 : Math.max(0.15, Math.min(1, 15 / Math.max(q, 1))); };
  return { level: low > 2 * WANT ? Math.max(START / 2, level * 2 * WANT / low) : level, gain: g, again: false };
}
// Least squares: level and phase of several known frequencies at once, over n samples from i0. Phase is relative to i0.
function fitTones(x, i0, n, fr, fd) {
  const m = 2 * fr.length + 1, A = Array.from({ length: m }, () => new Float64Array(m + 1)), v = new Float64Array(m + 1);
  for (let i = 0; i < n; i++) {
    const w = 0.5 - 0.5 * Math.cos(TAU * (i + 0.5) / n);
    fr.forEach((f, k) => { const p = TAU * f * i / fd; v[2 * k] = Math.cos(p); v[2 * k + 1] = -Math.sin(p); });
    v[m - 1] = 1; v[m] = x[i0 + i] || 0;
    for (let p = 0; p < m; p++) for (let q = p; q <= m; q++) A[p][q] += w * v[p] * v[q];
  }
  for (let p = 0; p < m; p++) for (let q = 0; q < p; q++) A[p][q] = A[q][p];
  for (let p = 0; p < m; p++) for (let q = p + 1; q < m; q++) { const g = A[q][p] / A[p][p]; for (let c = p; c <= m; c++) A[q][c] -= g * A[p][c]; }
  const b = new Float64Array(m);
  for (let p = m - 1; p >= 0; p--) { b[p] = A[p][m]; for (let q = p + 1; q < m; q++) b[p] -= A[p][q] * b[q]; b[p] /= A[p][p]; }
  return fr.map((_, k) => [b[2 * k], b[2 * k + 1]]);
}
const turn = (z, p) => { const c = Math.cos(p), s = Math.sin(p); return [z[0] * c - z[1] * s, z[0] * s + z[1] * c]; };
const over = (a, b) => { const m = b[0] ** 2 + b[1] ** 2 + 1e-30; return [(a[0] * b[0] + a[1] * b[1]) / m, (a[1] * b[0] - a[0] * b[1]) / m]; };
const median = a => Float64Array.from(a).sort()[a.length >> 1];
export function burstResponse(x, r, fd, plan) { // x: mic, r: what was played, aligned
  const T = plan.tones, K = T.length, B = plan.list.map(b => ({ ...b, i: Math.round(b.t * fd) })), skip = Math.round(0.2 * fd), len = b => Math.round((b.on - 0.3) * fd), maxD = Math.round(1.6 * fd);
  // The hum itself, from the silence before the first tone. It is fitted alongside every tone so it can't pose as the speaker.
  const quiet = x.slice(Math.round(0.3 * fd), Math.round(plan.lead * fd)), hum = peaks(spectrum(Float64Array.from(quiet), fd, 16384), 28, 110, 3).map(p => p.f);
  // Rough delay: slide the on/off pattern along the recording and see where each tone's energy lines up with it.
  const score = new Float64Array(maxD);
  T.forEach((f, k) => {
    const n = x.length, a = new Float64Array(n + 1), b = new Float64Array(n + 1);
    for (let i = 0; i < n; i++) { const p = TAU * f * i / fd; a[i + 1] = a[i] + x[i] * Math.cos(p); b[i + 1] = b[i] - x[i] * Math.sin(p); }
    const on = Math.round(B.find(c => c.k === k).on * fd), E = i => { const j = Math.min(n, i + on), q = Math.min(n, i); return (a[j] - a[q]) ** 2 + (b[j] - b[q]) ** 2; }, bg = [];
    for (const c of B) if (Math.abs(c.f - f) > 6) bg.push(E(c.i + Math.round(0.4 * fd)));
    const m = median(bg) + 1e-20; for (const c of B) if (c.k === k) for (let d = 0; d < maxD; d++) score[d] += Math.log1p(E(c.i + d) / m);
  });
  let D = 0; for (let d = 0; d < maxD; d++) if (score[d] > score[D]) D = d;
  // Level and phase of every tone, leaving out the edges where the room is still building up.
  const near = (f, g) => Math.abs(f - g) > 0.5;
  const fitAt = (i, n, f, extra = []) => fitTones(x, i, n, [f, ...extra, ...hum.filter(h => [f, ...extra].every(g => near(h, g)))], fd)[0];
  const silent = (f, n) => Math.sqrt(median(B.filter(c => len(c) >= n * 0.99 && Math.abs(c.f - f) > 3 && Math.abs(2 * c.f - f) > 3 && Math.abs(3 * c.f - f) > 3).map(c => { const z = fitAt(c.i + D + skip, n, f, [c.f]); return z[0] ** 2 + z[1] ** 2; })) / 0.69);
  const ref = B.map(c => fitTones(r, c.i + skip, len(c), [c.f], fd)[0]), Z = B.map((c, j) => over(fitAt(c.i + D + skip, len(c), c.f), ref[j])); // delay D already taken out
  const level = k => Math.hypot(...ref[by[k][0]]), by = T.map((_, k) => B.map((c, j) => j).filter(j => B[j].k === k)), noise = T.map((f, k) => silent(f, len(B[by[k][0]])) / level(k)), ok = by.map((J, k) => J.reduce((s, j) => s + Math.hypot(...Z[j]), 0) / J.length > 3 * noise[k]);
  // Steady drift: the clock slope that makes repeats of each tone agree.
  const tEnd = B.at(-1).i / fd, use = by.map((J, k) => k).filter(k => ok[k]); let slope = 0, wobble = null;
  if (use.length > 2) {
    let best = -1; for (let q = -1200; q <= 1200; q += 5) {
      let s = 0; for (const k of use) { let a = 0, b = 0, m = 0; for (const j of by[k]) { const z = turn(Z[j], TAU * T[k] * q * 1e-6 * (B[j].i / fd - tEnd)); a += z[0]; b += z[1]; m += Math.hypot(...z); } s += Math.hypot(a, b) / m; }
      if (s > best + 1e-9) best = s, slope = q * 1e-6;
    }
    B.forEach((c, j) => { Z[j] = turn(Z[j], TAU * c.f * slope * (c.i / fd - tEnd)); });
    // Wobble: how far repeats of a tone still disagree, in ms. Only tones clear enough to time well count.
    let ss = 0, dof = 0; for (const k of use) {
      const m = by[k].reduce((s, j) => [s[0] + Z[j][0], s[1] + Z[j][1]], [0, 0]), w = TAU * T[k] / 1000; if (by[k].length < 2 || noise[k] * by[k].length / Math.hypot(...m) / w > 0.4) continue;
      for (const j of by[k]) { const z = over(Z[j], m); ss += (Math.atan2(z[1], z[0]) / w) ** 2; } dof += by[k].length - 1;
    }
    if (dof >= 4) wobble = Math.sqrt(ss / dof);
    // Small jumps between rounds: line each earlier round up with the last one.
    const R = B.at(-1).r; for (let r0 = 0; r0 < R; r0++) {
      let bs = -1e9, sh = 0; for (let q = -12; q <= 12; q += 0.1) { let s = 0; for (const k of use) { const [a, b] = [r0, R].map(v => Z[by[k].find(j => B[j].r === v)]), z = turn(a, TAU * T[k] * q / 1000); s += (z[0] * b[0] + z[1] * b[1]) / (Math.hypot(...a) * Math.hypot(...b)); } if (s > bs) bs = s, sh = q / 1000; }
      B.forEach((c, j) => { if (c.r === r0) Z[j] = turn(Z[j], TAU * c.f * sh); });
    }
  }
  // Average the repeats. Noise is the larger of how much they disagree and what the same fit finds with the tone off.
  const S = [], se = []; by.forEach((J, k) => { const m = [0, 1].map(c => J.reduce((s, j) => s + Z[j][c], 0) / J.length); S.push(m); se.push(Math.sqrt(Math.max(J.reduce((s, j) => s + (Z[j][0] - m[0]) ** 2 + (Z[j][1] - m[1]) ** 2, 0) / Math.max(1, J.length - 1), noise[k] ** 2) / J.length)); });
  const q = S.map((z, k) => Math.hypot(...z) / se[k]);
  // Fine delay: slope of phase against frequency, from neighboring tones that were heard.
  let fine = 0, bf = 0; for (let t = -0.08; t <= 0.08; t += 0.0005) { let s = 0; for (let k = 1; k < K; k++) if (q[k] > HEARD && q[k - 1] > HEARD && T[k] - T[k - 1] < 6) { const a = turn(S[k], TAU * T[k] * t), b = turn(S[k - 1], TAU * T[k - 1] * t); s += (a[0] * b[0] + a[1] * b[1]) / (Math.hypot(...a) * Math.hypot(...b)); } if (s > bf + 1e-9) bf = s, fine = t; }
  const delay = Math.max(0, D / fd + fine), flatS = S.map((z, k) => turn(z, TAU * T[k] * (delay - D / fd)));
  const mix = f => { let k = 1; while (k < K - 1 && T[k] < f) k++; return [k, Math.max(0, Math.min(1, (f - T[k - 1]) / (T[k] - T[k - 1])))]; };
  const at = f => { const [k, u] = mix(f), a = flatS[k - 1], b = flatS[k]; return turn([a[0] * (1 - u) + b[0] * u, a[1] * (1 - u) + b[1] * u], -TAU * f * delay); };
  const snr = f => { if (f < T[0] - 1) return 0; const [k, u] = mix(f); return u < 0.1 ? q[k - 1] : u > 0.9 ? q[k] : Math.min(q[k - 1], q[k]); };
  // Overtones: a small speaker pushed too low makes sound at 2 or 3 times the note instead of the note.
  const buzz = T.map((f, k) => f > 55 ? 0 : Math.max(...[2, 3].map(h => { const a = median(by[k].map(j => Math.hypot(...fitAt(B[j].i + D + skip, len(B[j]), h * f, [f])))) / level(k); return a > 5 * silent(h * f, len(B[by[k][0]])) / level(k) ? a / Math.hypot(...S[k]) : 0; })));
  return { delay, at, snr, buzz, wobble, drift: slope * plan.end, curve: T.map((f, k) => [f, Math.hypot(...S[k]), q[k]]) };
}
// The faint helper tone that tracks the speaker delay while canceling: the clearest one that is not close to the hum.
export function pickPilot(c, tones, level, limit) {
  const ok = [42.5, 47, 52, 65].filter(p => c.snr(p) > HEARD && tones.every(t => Math.abs(t - p) > 3)).sort((a, b) => c.snr(b) - c.snr(a));
  if (!ok.length) return; const f = ok[0], want = level * Math.min(1, 6 / c.snr(f));
  return { f, S: c.at(f), level: Math.min(limit * 0.25, Math.max(limit * 0.04, want)) };
}
export function lockin(x, r, f, fd) { // complex mic/speaker ratio at f over a Hann window
  let a = 0, b = 0, c = 0, d = 0; const n = x.length;
  for (let i = 0; i < n; i++) { const w = 0.5 - 0.5 * Math.cos(TAU * i / n), t = TAU * f * i / fd, C = w * Math.cos(t), S = -w * Math.sin(t); a += x[i] * C; b += x[i] * S; c += r[i] * C; d += r[i] * S; }
  const m = c * c + d * d + 1e-30; return [(a * c + b * d) / m, (b * c - a * d) / m];
}
export function wav(x, rate) { // 16-bit mono
  const b = new DataView(new ArrayBuffer(44 + x.length * 2)), s = (o, t) => [...t].forEach((c, i) => b.setUint8(o + i, c.charCodeAt(0)));
  let mx = 1e-9; for (const v of x) mx = Math.max(mx, Math.abs(v)); const g = Math.min(1000, 0.9 / mx);
  s(0, 'RIFF'); b.setUint32(4, 36 + x.length * 2, true); s(8, 'WAVEfmt '); b.setUint32(16, 16, true); b.setUint16(20, 1, true); b.setUint16(22, 1, true); b.setUint32(24, rate, true); b.setUint32(28, rate * 2, true); b.setUint16(32, 2, true); b.setUint16(34, 16, true); s(36, 'data'); b.setUint32(40, x.length * 2, true);
  for (let i = 0; i < x.length; i++) b.setInt16(44 + i * 2, Math.round(x[i] * g * 32767), true);
  return b.buffer;
}
