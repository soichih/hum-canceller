import test from 'node:test'; import assert from 'node:assert';
import { Room, bandDb, rng } from './sim.js';
import { spectrum, peaks, pickPilot } from '../analysis.js';
const TAU = 2 * Math.PI;
// Two tones whose pitch wanders slightly, plus broadband noise.
function hum(seed = 1, on = () => 1, wander = 0.05) {
  const r = rng(seed); let p1 = 0, p2 = 1, w1 = 0, w2 = 0;
  return t => { w1 += (r() - .5) * 0.002 * wander - w1 * 2e-6; w2 += (r() - .5) * 0.002 * wander - w2 * 2e-6; p1 += TAU * (35.24 + w1) / 48000; p2 += TAU * (37.07 + w2) / 48000; return on(t) * .02 * (Math.sin(p1) + Math.sin(p2)) + .004 * (r() - .5); };
}
const cancel = (c, o = {}) => ({ mode: 'cancel', level: .4, delay: c.delay, tones: [35.24, 37.07].map(f => ({ f, S: c.at(f) })), pilot: { f: 42.5, S: c.at(42.5), level: .01 }, ...o });
const tail = (z, s) => z.subarray(z.length - s * 48000);
const trips = R => R.msgs.filter(m => m.type === 'trip').map(m => m.why);

test('finds delay and response while the hum is on', () => {
  const R = new Room({ delay: .21, noise: hum() }), c = R.calibrate();
  assert.ok(Math.abs(c.delay - .21) < .01, `delay ${c.delay}`);
  // The true response at f, reflections included
  for (const f of [35.24, 37.07, 50, 75]) { let a = 0, b = 0; for (const [g, q] of [[.3, 0], [.12, .011], [-.075, .027]]) { a += g * Math.cos(TAU * f * (.21 + q)); b -= g * Math.sin(TAU * f * (.21 + q)); }
    const S = c.at(f), err = Math.hypot(S[0] - a, S[1] - b) / Math.hypot(a, b); console.log(`response at ${f} Hz off by ${(100 * err).toFixed(0)}%, snr ${c.snr(f).toFixed(0)}`); assert.ok(err < .1 && c.snr(f) > 4); }
});
test('says a silent speaker cannot be heard', () => { const R = new Room({ gain: 0, noise: hum(9) }), c = R.calibrate(); const q = [35.2, 37, 42, 50, 75].map(f => c.snr(f)); console.log('silent speaker snr', q.map(v => v.toFixed(1)).join(' ')); assert.ok(Math.max(...q) < 2.5); });
test('measures through steady delay drift', () => {
  const R = new Room({ delayAt: t => .2 + 3e-4 * t, noise: hum(10) }), c = R.calibrate(); console.log('drift found', (c.drift * 1e3).toFixed(0), 'ms, snr', c.snr(37).toFixed(1)); assert.ok(c.snr(37) > 3 && Math.abs(c.drift - .033) < .01);
});
test('a speaker with no bass is heard only at the high tones', () => {
  const R = new Room({ noise: hum(11) }), t = R.eng.tick.bind(R.eng), k = Math.exp(-TAU * 150 / 48000), a = [0, 0, 0, 0], p = [0, 0, 0, 0];
  R.eng.tick = x => { let v = t(x); for (let i = 0; i < 4; i++) { const y = k * (a[i] + v - p[i]); p[i] = v; a[i] = y; v = y; } return v; };
  const c = R.calibrate(.05); console.log('no bass snr', [35, 37, 130, 165].map(f => c.snr(f).toFixed(1)).join(' ')); assert.ok(c.snr(35) < 3 && c.snr(37) < 3 && c.snr(130) > 5);
});
test('tells steady timing from unsteady timing', () => {
  const w = [0, .003, .006].map((j, i) => { const r = rng(20 + i), J = Array.from({ length: 200 }, () => (r() - .5) * 2 * j); return new Room({ noise: hum(13 + i), delayAt: t => .2 + 1e-4 * t + J[Math.floor(t / 3)] }).calibrate().wobble; });
  console.log('wobble for shifts of 0, 3 and 6 ms:', w.map(v => v?.toFixed(2)).join(' ')); assert.ok(w[0] < .3 && w[1] > 1 && w[2] > 1);
});
test('finds its own volume and respects the limit', () => {
  for (const [gain, limit] of [[.5, .5], [.02, .5], [.004, .2]]) {
    const R = new Room({ gain, noise: hum(12) }), t = R.eng.tick.bind(R.eng); let mx = 0; R.eng.tick = x => { const y = t(x); mx = Math.max(mx, Math.abs(y)); return y; };
    const a = R.autoCalibrate(limit); console.log('gain', gain, 'tried', a.tried.map(v => v.toFixed(2)).join(' '), 'used', a.level.toFixed(2), 'snr', a.c.snr(37).toFixed(1));
    assert.ok(mx <= limit + 1e-6 && a.tried.length <= 5); if (gain > .01) assert.ok(a.c.snr(35) > 3 && a.c.snr(37) > 3);
  }
});
test('peak finder separates the two tones', () => {
  const R = new Room({ noise: hum(2) }); R.run(12); const p = peaks(spectrum(Float64Array.from(R.data.flatMap(m => [...m.x])), R.eng.fd), 30, 45);
  assert.equal(p.length, 2); assert.ok(Math.abs(p[0].f - 35.24) < .15 && Math.abs(p[1].f - 37.07) < .15, JSON.stringify(p));
});
test('cancels with 200 ms delay', () => {
  const R = new Room({ delay: .2, noise: hum(3) }), c = R.calibrate(); R.eng.start(cancel(c)); const { e, d } = R.run(30);
  const g = bandDb(tail(e, 15), tail(d, 15), 48000, 33, 39); console.log('steady', g.toFixed(1), trips(R)); assert.ok(g < -8); assert.equal(trips(R).length, 0);
});
test('follows slow delay drift of 1 ms every 10 s', () => {
  let t0 = 1e9; const R = new Room({ delay: .2, noise: hum(4), delayAt: t => .2 + Math.max(0, t - t0) * 1e-4 }), c = R.calibrate(); t0 = R.i / 48000; R.eng.start(cancel(c)); const { e, d } = R.run(150);
  const g = bandDb(tail(e, 20), tail(d, 20), 48000, 33, 39); console.log('drift 15 ms total', g.toFixed(1), 'tracked', (R.eng.dtau * 1e3).toFixed(1), 'ms', trips(R)); assert.ok(g < -6);
});
test('recovers after a sudden 9 ms jump without staying loud', () => {
  let t0 = 1e9; const R = new Room({ delay: .2, noise: hum(5), delayAt: t => t > t0 ? .209 : .2 }), c = R.calibrate(); t0 = R.i / 48000 + 25; R.eng.start(cancel(c)); const { e, d } = R.run(70);
  const w = (a, b) => bandDb(e.subarray(a * 48000, b * 48000), d.subarray(a * 48000, b * 48000), 48000, 33, 39);
  console.log('jump: before', w(12, 25).toFixed(1), 'during', w(25, 31).toFixed(1), 'after', w(52, 70).toFixed(1), trips(R)); assert.ok(w(25, 31) < 7 && w(52, 70) < -6);
});
test('follows 17 ms of slow creep with a helper tone, using one that was heard', () => { // 30 minutes of the drift seen on a real speaker, squeezed into 10
  const run = helper => {
    const R = new Room({ delay: .679, delayAt: t => .679 - 27.6e-6 * t, gain: .3, noise: hum(15) }), { c, level } = R.autoCalibrate(.41), snr = c.snr;
    const pilot = pickPilot({ ...c, snr: f => f === 42.5 ? 1 : snr(f) }, [35.24, 37.07], level, .41); assert.ok(pilot && pilot.f !== 42.5);
    const cfg = cancel(c, { level: .41, pilot: helper ? pilot : undefined }); R.eng.start(cfg); R.run(10); R.eng.stop(); R.run(1); R.eng.start(cfg); // stop and start again
    const { e, d } = R.run(600), g = bandDb(tail(e, 30), tail(d, 30), 48000, 33, 39);
    console.log(`helper ${helper ? pilot.f + ' Hz' : 'none'}: ${g.toFixed(1)} dB, followed ${(R.eng.dtau * 1e3).toFixed(1)} ms`, trips(R), R.eng.mode); return { g, n: trips(R).length };
  };
  const a = run(true), b = run(false); assert.ok(a.g < -10 && a.n === 0); assert.ok(b.g > a.g + 6 || b.n > 0);
});
test('goes quiet when the boiler stops', () => {
  let t0 = 1e9; const R = new Room({ delay: .2, noise: hum(6, t => t > t0 ? 0 : 1) }), c = R.calibrate(); t0 = R.i / 48000 + 20; R.eng.start(cancel(c, { pilot: undefined })); R.run(30);
  const o = R.msgs.filter(m => m.type === 'cancel').at(-1).tones.reduce((s, t) => s + t.out, 0), was = R.msgs.filter(m => m.type === 'cancel').at(-50).tones.reduce((s, t) => s + t.out, 0);
  console.log('speaker level', was.toFixed(3), '->', o.toFixed(4)); assert.ok(o < was * .05);
});
test('mutes itself when calibration is badly wrong', () => {
  const R = new Room({ delay: .2, noise: hum(7) }), c = R.calibrate(); const k = cancel(c, { pilot: undefined }); k.tones.forEach(t => t.S = t.S.map(v => -v)); R.eng.start(k); const { e, d } = R.run(120);
  const w = bandDb(e, d, 48000, 33, 39); console.log('wrong calibration, whole run', w.toFixed(1), trips(R), R.eng.mode); assert.ok(trips(R).length >= 1); assert.equal(R.eng.mode, 'idle');
});
test('output never exceeds the volume limit', () => {
  const R = new Room({ delay: .1, gain: .001, noise: hum(8) }), c = R.calibrate(); R.eng.start(cancel(c, { level: .1, pilot: undefined })); let m = 0; for (let i = 0; i < 20 * 48000; i++) m = Math.max(m, Math.abs(R.eng.tick(R.noise(i / 48000))));
  console.log('peak output', m.toFixed(3)); assert.ok(m <= .101);
});
