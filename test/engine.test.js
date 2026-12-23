import test from 'node:test'; import assert from 'node:assert';
import { Room, bandDb, rng } from './sim.js';
import { spectrum, peaks } from '../analysis.js';
const TAU = 2 * Math.PI;
// Two tones whose pitch wanders slightly, plus broadband noise.
function hum(seed = 1, on = () => 1, wander = 0.05) {
  const r = rng(seed); let p1 = 0, p2 = 1, w1 = 0, w2 = 0;
  return t => { w1 += (r() - .5) * 0.002 * wander - w1 * 2e-6; w2 += (r() - .5) * 0.002 * wander - w2 * 2e-6; p1 += TAU * (35.24 + w1) / 48000; p2 += TAU * (37.07 + w2) / 48000; return on(t) * .02 * (Math.sin(p1) + Math.sin(p2)) + .004 * (r() - .5); };
}
const tail = (z, s) => z.subarray(z.length - s * 48000);
const trips = R => R.msgs.filter(m => m.type === 'trip').map(m => m.trips);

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
const auto = (o, sec, level = .41) => { const R = new Room(o); R.eng.start({ mode: 'auto', level }); return { R, ...R.run(sec) }; };
const cut = (e, d, a, b) => bandDb(e.subarray(a * 48000, b * 48000), d.subarray(a * 48000, b * 48000), 48000, 33, 39);
const out = R => R.eng.tones.reduce((s, o) => s + Math.hypot(...o.W), 0), state = R => R.eng.mode === 'idle' ? 'idle' : R.eng.state;
test('finds and cancels the hum by itself, at any delay', () => {
  for (const delay of [.03, .2, .679, .95]) { const { R, e, d } = auto({ delay, noise: hum(3) }, 90), g = cut(e, d, 45, 90); console.log(`delay ${delay * 1000} ms:`, g.toFixed(1), 'dB', trips(R)); assert.ok(g < -8); }
});
test('follows slow and fast delay drift', () => {
  for (const ppm of [9, 100]) { const { R, e, d } = auto({ delay: .679, delayAt: t => .679 - ppm * 1e-6 * t, noise: hum(4) }, 300), g = cut(e, d, 200, 300); console.log(`drift ${ppm} ppm:`, g.toFixed(1), 'dB', trips(R)); assert.ok(g < -6); }
});
test('recovers after the delay jumps half a wave', () => {
  const { R, e, d } = auto({ delay: .2, delayAt: t => t > 60 ? .214 : .2, noise: hum(5) }, 150); console.log('jump: before', cut(e, d, 40, 60).toFixed(1), 'just after', cut(e, d, 60, 75).toFixed(1), 'later', cut(e, d, 120, 150).toFixed(1), trips(R)); assert.ok(cut(e, d, 60, 75) < 8 && cut(e, d, 120, 150) < -8);
});
test('goes quiet when the hum stops, and starts again when it returns', () => {
  const { R, e, d } = auto({ delay: .4, noise: hum(6, t => t > 60 && t < 120 ? 0 : 1) }, 110); const a = out(R), s = state(R), r = R.run(100); console.log('speaker while hum is off', a.toFixed(4), s, '- after it returns', cut(r.e, r.d, 60, 100).toFixed(1), 'dB'); assert.ok(a < .005 && s === 'listen' && cut(r.e, r.d, 60, 100) < -8);
});
test('does nothing when there is no steady hum', () => { const r = rng(8), { R } = auto({ noise: () => .1 * (r() - .5) }, 60); console.log('no hum:', state(R), out(R)); assert.ok(state(R) === 'listen' && out(R) === 0); });
test('gives up politely when the speaker cannot be heard', () => { const { R } = auto({ gain: 0, noise: hum(9) }, 60); console.log('silent speaker:', state(R)); assert.ok(R.msgs.some(m => m.type === 'weak') && state(R) === 'idle'); });
test('bumps and doors do not throw it off', () => { // thumps 25 times louder than the hum; scored without the thumps' own sound
  const h = hum(10), thump = t => { const u = t % 11; return u < .4 ? .5 * Math.sin(TAU * 28 * u) * Math.exp(-u / .1) : 0; }, { R, e, d } = auto({ delay: .679, noise: t => h(t) + thump(t) }, 150);
  for (let i = 0; i < e.length; i++) { const b = thump(i / 48000); e[i] -= b; d[i] -= b; }
  const g = cut(e, d, 90, 150); console.log('with thumps', g.toFixed(1), 'dB', trips(R)); assert.ok(g < -4 && trips(R).length <= 1);
});
test('pausing to compare keeps its place', () => {
  const { R } = auto({ delay: .3, noise: hum(11) }, 60); R.eng.setActive(false); R.run(2); const off = R.run(6), q = out(R); R.eng.setActive(true); R.run(2); const on = R.run(6); console.log('paused', bandDb(off.e, off.d, 48000, 33, 39).toFixed(1), 'resumed', bandDb(on.e, on.d, 48000, 33, 39).toFixed(1)); assert.ok(q < .001 && bandDb(on.e, on.d, 48000, 33, 39) < -8);
});
test('can stop and start again', () => { const { R } = auto({ delay: .3, noise: hum(12) }, 40); R.eng.stop(); R.run(2); assert.equal(R.eng.mode, 'idle'); R.eng.start({ mode: 'auto', level: .41 }); const { e, d } = R.run(60); console.log('second run', cut(e, d, 40, 60).toFixed(1)); assert.ok(cut(e, d, 40, 60) < -8); });
test('output never exceeds the volume limit', () => {
  const R = new Room({ gain: .02, noise: hum(13) }), t = R.eng.tick.bind(R.eng); let m = 0; R.eng.tick = x => { const y = t(x); m = Math.max(m, Math.abs(y)); return y; }; R.eng.start({ mode: 'auto', level: .1 }); R.run(60); console.log('peak output', m.toFixed(3)); assert.ok(m > .01 && m <= .101);
});
