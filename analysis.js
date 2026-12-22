// Offline maths on the 1 kHz stream: FFT, spectrum peaks, sweep response, delay tracking.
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
export function sweepResponse(x, r, fd, period, reps) { // x: mic, r: what was played, aligned
  const P = Math.round(period * fd), n = 1 << Math.ceil(Math.log2(P)), h = n / 2, T = [];
  for (let k = 0; k < reps; k++) {
    const [a, b, c, d] = [0, 0, 0, 0].map(() => new Float64Array(n));
    for (let i = 0; i < P && k * P + i < x.length; i++) { a[i] = x[k * P + i]; c[i] = r[k * P + i]; }
    fft(a, b); fft(c, d); T.push([a, b, c, d]);
  }
  // Per frequency: response averaged over the sweeps, and how much the sweeps disagree (that is the noise).
  const hr = new Float64Array(h), hi = new Float64Array(h), v0 = new Float64Array(h), v = new Float64Array(h); let mx = 0;
  const S = new Float64Array(h); for (const [, , c, d] of T) for (let i = 0; i < h; i++) S[i] += c[i] * c[i] + d[i] * d[i];
  for (let i = 0; i < h; i++) mx = Math.max(mx, S[i]);
  for (let i = 0; i < h; i++) {
    const m = S[i] + 1e-4 * mx; for (const [a, b, c, d] of T) hr[i] += (a[i] * c[i] + b[i] * d[i]) / m, hi[i] += (b[i] * c[i] - a[i] * d[i]) / m;
    let e = 0; for (const [a, b, c, d] of T) e += (a[i] - hr[i] * c[i] + hi[i] * d[i]) ** 2 + (b[i] - hr[i] * d[i] - hi[i] * c[i]) ** 2;
    v0[i] = e / (reps - 1) / m;
  }
  for (let i = 2; i < h - 2; i++) v[i] = (v0[i - 2] + v0[i - 1] + v0[i] + v0[i + 1] + v0[i + 2]) / 5 + 1e-14;
  // Delay: peak of the impulse response envelope, trusting clean frequencies most.
  const er = new Float64Array(n), ei = new Float64Array(n), lo = Math.ceil(27 * n / fd), hiB = Math.floor(105 * n / fd), med = Float64Array.from(v.slice(lo, hiB)).sort()[(hiB - lo) >> 1];
  for (let i = lo; i < hiB; i++) { const w = Math.sin(Math.PI * (i - lo) / (hiB - lo)) / (1 + v[i] / med); er[i] = hr[i] * w; ei[i] = hi[i] * w; }
  fft(er, ei, true); let best = 0, bi = 0; for (let i = 0; i < 1.2 * fd; i++) { const q = er[i] ** 2 + ei[i] ** 2; if (q > best) best = q, bi = i; }
  const delay = bi / fd;
  // Response at f: a smooth fit over about 1 Hz either side that leans on the frequencies the hum has not spoiled.
  const est = f => {
    let a = 0, b = 0, w = 0, e = 0; for (let i = Math.max(2, Math.ceil((f - 4) * n / fd)); i <= (f + 4) * n / fd; i++) {
      const g = i * fd / n, k = Math.exp(-(((g - f) / 1.1) ** 2) / 2) / (v[i] + 0.2 * med), t = TAU * (g - f) * delay, c = Math.cos(t), s = Math.sin(t);
      a += k * (hr[i] * c - hi[i] * s); b += k * (hr[i] * s + hi[i] * c); w += k; e += k * k * v[i];
    }
    return { S: [a / w, b / w], se: Math.sqrt(e) / w };
  };
  const at = f => est(f).S, snr = f => { const q = est(f); return Math.hypot(...q.S) / q.se; }, curve = []; for (let f = 26; f <= 106; f++) curve.push([f, Math.hypot(...at(f))]);
  return { delay, at, snr, curve };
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
