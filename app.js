import { spectrum, peaks, burstPlan, probePlan, nextLevel, START, burstResponse, HEARD, lockin, wav } from './analysis.js';
const $ = i => document.getElementById(i), TAU = 2 * Math.PI, css = n => getComputedStyle(document.documentElement).getPropertyValue(n);
const store = { get(k) { try { return localStorage.getItem(k); } catch { return null; } }, set(k, v) { try { localStorage.setItem(k, v); } catch {} } };
let ctx, node, stream, src, fd = 1000, mode = 'idle', job = null, rec = null, lock = null, found = [];
const supported = !!(navigator.mediaDevices?.getUserMedia && window.AudioWorkletNode);
const X = [], R = []; let last = 0; // recent decimated samples, for the live view
const level = () => $('lvl').value / 100;
const send = m => node.port.postMessage(m);
const say = (id, t, c = '') => { $(id).textContent = t; $(id).className = 'out ' + c; };

// ---------- start ----------
async function openMic(id) {
  stream?.getTracks().forEach(t => t.stop()); src?.disconnect();
  stream = await navigator.mediaDevices.getUserMedia({ audio: { echoCancellation: false, noiseSuppression: false, autoGainControl: false, channelCount: 1, ...(id ? { deviceId: { exact: id } } : {}) } });
  src = ctx.createMediaStreamSource(stream); src.connect(node);
  const t = stream.getAudioTracks()[0], s = t.getSettings?.() || {}, on = ['echoCancellation', 'noiseSuppression', 'autoGainControl'].filter(k => s[k]);
  t.onended = () => { stopAll(); say('heard', 'The microphone was disconnected. Tap Start again.', 'bad'); stream = null; $('mic').hidden = false; $('mic').disabled = false; ui(); };
  const list = (await navigator.mediaDevices.enumerateDevices()).filter(d => d.kind === 'audioinput'), sel = $('dev');
  sel.replaceChildren(...list.map((d, i) => new Option(d.label || 'Microphone ' + (i + 1), d.deviceId, false, d.deviceId === s.deviceId))); sel.hidden = list.length < 2;
  note = /bluetooth|headset|hands.?free/i.test(t.label) ? "This is a Bluetooth microphone. Choose the phone's own microphone, or the speaker may lose its bass." : on.length ? 'This phone keeps some voice processing on, which can hide the hum: ' + on.join(', ') + '.' : '';
}
let note = '';
async function startMic() {
  $('mic').disabled = $('go').disabled = true; let ok = false;
  try {
    if (!ctx) {
      ctx = new AudioContext({ latencyHint: 'playback' }); await ctx.audioWorklet.addModule('worklet.js');
      node = new AudioWorkletNode(ctx, 'hum', { outputChannelCount: [2] }); node.connect(ctx.destination); node.port.onmessage = e => onMsg(e.data);
      fd = ctx.sampleRate / Math.round(ctx.sampleRate / 1000);
      navigator.mediaDevices.addEventListener?.('devicechange', () => { if (mode !== 'idle') { stopAll(); say('canO', 'An audio device connected or disconnected, so it stopped. Check the speaker, then start again.', 'bad'); } });
    }
    await ctx.resume(); await openMic($('dev').value); ok = true;
    $('mic').hidden = true; $('listen').hidden = false; $('rec').disabled = false;
  } catch (e) {
    stream = null; $('mic').disabled = false;
    say('canO', e.name === 'NotAllowedError' ? 'The microphone is blocked. Allow it in the site settings (the icon beside the address), then try again.' : e.name === 'NotFoundError' ? 'No microphone was found.' : 'Could not start: ' + e.message, 'bad');
  }
  ui(); return ok;
}
$('mic').onclick = startMic;
$('dev').onchange = async () => { stopAll(); try { await openMic($('dev').value); } catch (e) { say('heard', 'Could not use that microphone: ' + e.message, 'bad'); } ui(); };

// ---------- engine messages ----------
function onMsg(m) {
  if (m.type === 'data') {
    X.push(m.x); R.push(m.r); if (X.length > 160) X.shift(), R.shift(); last = m.n;
    rec?.push(m.x); if (rec) { const s = Math.floor(rec.length * 100 / fd); $('recT').textContent = `${Math.floor(s / 60)}:${String(s % 60).padStart(2, '0')} recorded`; if (s >= 1800) endRec(); }
    job?.data?.(m); if (++tickN % 5 === 0) draw();
  } else if (m.type === 'mode') { mode = m.mode; job?.mode?.(m); if (mode === 'idle') { job = null; if (ended) say('canO', ended, 'bad'); else if (wasAuto) say('canO', 'Stopped.'); wasAuto = false; } ui(); }
  else if (m.type === 'auto') onAuto(m);
  else if (m.type === 'weak') ended = `Your phone could not hear the speaker at ${m.f.map(f => f.toFixed(1)).join(' or ')} Hz, even at the volume limit. Move the speaker closer or raise the limit a little. A small speaker may not be able to play this low.`;
  else if (m.type === 'trip') { if (m.trips >= 6) ended = 'It stopped itself because the hum kept getting louder. Try moving the speaker or phone, or use a cable instead of Bluetooth.'; else trip = 'It got louder, so it went quiet and is learning again.'; tripAt = Date.now(); }
}
let tickN = 0, trip = '', tripAt = 0, ended = '', wasAuto = false;
function ui() {
  const run = mode !== 'idle' || !!job; $('bar').classList.toggle('on', run); $('barT').textContent = { tone: job?.label || 'Playing a tone', bursts: 'Measuring', auto: 'Canceling the hum' }[mode] || 'Working';
  const ready = !!stream && !run; for (const b of ['cal', 'dr']) $(b).disabled = !ready; document.querySelectorAll('[data-tone]').forEach(b => b.disabled = !ready);
  $('go').disabled = run || !supported; $('go').hidden = mode === 'auto'; $('ab').disabled = mode !== 'auto' || ab || !locked; $('dark').disabled = mode !== 'auto'; $('lvl').disabled = run; $('dev').disabled = run;
  if (run) navigator.wakeLock?.request('screen').then(l => { if (mode === 'idle' && !job) l.release(); else { lock?.release(); lock = l; } }).catch(() => {}); else { lock?.release(); lock = null; $('night').classList.remove('on'); }
}
document.addEventListener('visibilitychange', () => { if (!document.hidden && ctx) { ctx.resume(); ui(); } });
function stopAll() { ab = false; if (node) send({ type: 'stop' }); }
$('stop').onclick = stopAll;

// ---------- live spectrum ----------
const flat = (A, n) => { const o = new Float64Array(Math.min(n, A.length) * 100); A.slice(-n).forEach((c, i) => o.set(c, i * 100)); return o; };
function frame(id) { const c = $(id), r = devicePixelRatio || 1, w = c.clientWidth, h = c.clientHeight; c.width = w * r; c.height = h * r; const g = c.getContext('2d'); g.scale(r, r); g.font = '13px system-ui'; g.fillStyle = css('--dim'); return { g, w, h }; }
function draw() {
  if (X.length < 20) return;
  const sp = spectrum(flat(X, 120), fd, 16384), { g, w, h } = frame('spec'), lo = 20, hi = 120, px = f => (f - lo) / (hi - lo) * w, top = 30, base = h - 22;
  // While canceling, for each tone: the hum as it would be without us, and our own sound as loud as it arrives at the phone.
  const T = mode === 'auto' && locked ? tones.filter(t => t.gain) : [];
  let mx = 1e-7; for (let f = 25; f < hi; f += sp.df) mx = Math.max(mx, sp.a[Math.round(f / sp.df)]); for (const t of T) mx = Math.max(mx, t.noise, t.out * t.gain);
  const y = v => base - Math.max(0, 1 + Math.log10(v / mx + 1e-9) / 2.2) * (base - top);
  g.textAlign = 'center'; for (const f of [40, 60, 80, 100]) g.fillText(f + ' Hz', px(f), h - 5);
  g.beginPath(); g.moveTo(0, base); for (let i = Math.ceil(lo / sp.df); i * sp.df <= hi; i++) g.lineTo(px(i * sp.df), y(sp.a[i])); g.lineTo(w, base); g.closePath(); g.fillStyle = css(mode === 'auto' ? '--calm' : '--hum'); g.fill();
  $('key').hidden = !T.length; g.lineWidth = 4;
  for (const t of T) for (const [v, c, d] of [[t.noise, '--hum', -1], [t.out * t.gain, '--own', 1]]) { g.strokeStyle = css(c); g.beginPath(); g.moveTo(px(t.f) + 4 * d, y(v)); g.lineTo(px(t.f) + 22 * d, y(v)); g.stroke(); }
  if (mode === 'auto') say('heard', '');
  if (mode !== 'idle') return;
  if (X.length < 60) return say('heard', 'Listening. Give it a few seconds.');
  found = peaks(sp, 30, 45); g.fillStyle = css('--ink'); found.forEach((p, i) => g.fillText(p.f.toFixed(1), px(p.f) + (found.length > 1 ? (i ? 16 : -16) : 0), Math.max(14, y(p.a) - 8)));
  say('heard', (found.length ? `Steady tones between 30 and 45 Hz: ${found.map(p => p.f.toFixed(1) + ' Hz').join(', ')}.` : 'No steady tone between 30 and 45 Hz right now.') + (note ? '\n' + note : ''), note ? 'bad' : '');
}

// ---------- recording ----------
function endRec() { const d = flat(rec, rec.length), a = document.createElement('a'); rec = null; $('rec').textContent = 'Record'; a.href = URL.createObjectURL(new Blob([wav(d, Math.round(fd))], { type: 'audio/wav' })); const t = new Date(); a.download = `hum-${t.getFullYear()}-${t.getMonth() + 1}-${t.getDate()}-${t.getHours()}${String(t.getMinutes()).padStart(2, '0')}.wav`; a.click(); setTimeout(() => URL.revokeObjectURL(a.href), 60000); $('recT').textContent = 'Saved to your downloads.'; }
$('rec').onclick = () => { if (rec) endRec(); else { rec = []; $('rec').textContent = 'Stop and save'; } };

// ---------- volume and tones ----------
$('lvl').value = store.get('level') || 30; const showL = () => $('lvlT').textContent = $('lvl').value + '%'; showL();
$('lvl').oninput = () => { showL(); store.set('level', $('lvl').value); };
document.querySelectorAll('[data-tone]').forEach(b => b.onclick = () => { job = { label: `Playing ${b.dataset.tone} Hz` }; send({ type: 'start', cfg: { mode: 'tone', f: +b.dataset.tone, level: level() } }); });

// ---------- measure ----------
// Quick probes first, louder each time until the low tones are clear, then the full measurement at that level.
$('cal').onclick = () => { $('resp').hidden = true; measure(Math.min(START, level()), probePlan(), true); };
function measure(lv, plan, probe) {
  const x = [], r = []; let n0 = -1; const pct = Math.max(1, Math.round(lv * 100)) + '%';
  say('calO', probe ? `Finding the right volume: trying ${pct}. Please stay quiet.` : `Measuring at ${pct}. Please stay quiet.`);
  job = {
    data(m) { if (n0 < 0) return; for (let i = 0; i < 100; i++) if (m.n - 99 + i >= n0) { x.push(m.x[i]); r.push(m.r[i]); } $('barT').textContent = `${probe ? 'Finding volume' : 'Measuring'}, ${Math.max(0, Math.round(plan.end - x.length / fd))} s left`; },
    mode(m) {
      if (m.mode === 'bursts') { n0 = m.n; return; }
      if (x.length < (plan.end - 0.5) * fd) return say('calO', 'Measurement stopped early.');
      if (probe) { const z = nextLevel(burstResponse(x, r, fd, plan), lv, level()); setTimeout(() => measure(z.level, z.again ? probePlan() : burstPlan({ gain: z.gain }), z.again)); return; }
      const c = burstResponse(x, r, fd, plan), q = f => { const a = c.snr(f); return a > 6 ? 'clear' : a > HEARD ? 'weak' : 'not heard'; }, some = c.curve.some(p => p[2] > HEARD), low = Math.min(c.snr(35), c.snr(37)) > HEARD, buzz = c.buzz.some(b => b > 1.5);
      const why = low ? 'The phone can hear this speaker at 35 to 37 Hz, so canceling should work.'
        : !some ? 'The phone could not pick out any of the tones. If you heard them, move the speaker closer, or raise the limit or the volume on the speaker a little. If that changes nothing, the phone may be filtering the sound out, or the Bluetooth delay may be jumping around: try a cable.'
        : 'The phone hears this speaker, but not low enough. ' + (buzz ? 'At low notes it mostly makes overtones, which is the buzz you hear. A louder setting will not fix that. A subwoofer would.' : `It was tested at ${pct}${lv > level() * .98 ? ', your limit' : ''}. Move it closer, raise the limit a little, or use a subwoofer.`);
      const timing = c.wobble === null ? 'Timing: too faint to judge' : `Timing: ${c.wobble < 1 ? 'steady' : 'too unsteady for good canceling, try a cable'} (wobbles ${c.wobble.toFixed(1)} ms${Math.abs(c.drift) > .002 ? `, drifts ${Math.abs(c.drift * 1000).toFixed(0)} ms over the test, which the app follows` : ''})`;
      say('calO', `${some ? `Volume chosen: ${pct}\nDelay: about ${Math.round(c.delay * 1000)} ms\n${timing}\n${[35, 37, 42.5, 52, 75, 130].map(f => `${f} Hz: ${q(f)}`).join('\n')}\n` : ''}${why}`, low && !(c.wobble >= 1) ? 'good' : 'bad');
      if (some) drawResp(c); ui();
    },
  };
  send({ type: 'start', cfg: { mode: 'bursts', plan, level: lv } }); ui();
}
function drawResp(c) {
  $('resp').hidden = false; const { g, w, h } = frame('resp'), px = f => 16 + Math.log(f / 32) / Math.log(165 / 32) * (w - 32), mx = Math.max(...c.curve.filter(p => p[2] > HEARD).map(p => p[1])), y = v => 34 + Math.max(0, Math.min(1, -20 * Math.log10(v / mx + 1e-9) / 40)) * (h - 62);
  g.fillText('Speaker strength at the phone. Hollow: not heard', 0, 14); g.textAlign = 'center'; for (const f of [36, 52, 75, 130]) g.fillText(f + ' Hz', px(f), h - 5);
  g.strokeStyle = g.fillStyle = css('--calm'); g.lineWidth = 2; for (const [f, v, q] of c.curve) { g.beginPath(); g.arc(px(f), y(v), 5, 0, TAU); if (q > HEARD) g.fill(); else g.stroke(); }
}

// ---------- timing test ----------
$('dr').onclick = () => {
  const f = +$('drF').value, total = $('drT').value * 60, x = [], r = [], pts = []; let n0 = -1, t0 = 0, weak = 0, k = 0; const W = Math.round(4 * fd), H = Math.round(2 * fd);
  say('drO', 'Starting. The first result takes about 6 seconds.');
  const done = () => {
    if (pts.length < 8) return say('drO', weak ? `The phone can't hear the ${f} Hz tone well enough to time it. Move the speaker closer, raise the volume a little, or choose a higher tone.` : 'Stopped too early to judge.', 'bad');
    const d = pts.map(p => p[1]), wob = Math.sqrt(d.slice(2, -2).reduce((s, v, i) => s + (v - (d[i] + d[i + 1] + d[i + 3] + d[i + 4]) / 4) ** 2, 0) / (d.length - 4)), jump = Math.max(...d.slice(1).map((v, i) => Math.abs(v - d[i]))), range = Math.max(...d) - Math.min(...d);
    const good = wob < 1 && jump < 4;
    say('drO', `Over ${Math.round(pts.at(-1)[0] / 6) / 10} minutes:\nQuick wobble: ${wob.toFixed(2)} ms\nLargest sudden change: ${jump.toFixed(1)} ms\nTotal wander: ${range.toFixed(1)} ms\n${good ? 'Steady enough. Slow wander is fine because the app follows it.' : 'Too unsteady for good canceling. A cable to the speaker should fix this.'}${weak ? `\n${weak} noisy readings were skipped.` : ''}`, good ? 'good' : 'bad');
  };
  job = {
    label: 'Timing test',
    data(m) {
      if (n0 < 0) return; for (let i = 0; i < 100; i++) if (m.n - 99 + i >= n0 + 2 * fd) { x.push(m.x[i]); r.push(m.r[i]); t0++; }
      while (x.length >= W) {
        const a = x.slice(0, W), b = r.slice(0, W), z = lockin(a, b, f, fd), mag = Math.hypot(...z); x.splice(0, H); r.splice(0, H); const t = k++ * H / fd;
        const side = [-1.5, 1.5].map(o => { let c = 0, s = 0, u = 0, v = 0; for (let i = 0; i < W; i++) { const w = .5 - .5 * Math.cos(TAU * i / W), p = TAU * i / fd; c += w * a[i] * Math.cos(p * (f + o)); s += w * a[i] * Math.sin(p * (f + o)); u += w * b[i] * Math.cos(p * f); v += w * b[i] * Math.sin(p * f); } return Math.hypot(c, s) / Math.hypot(u, v); });
        if (mag < 6 * (side[0] + side[1]) / 2) { weak++; continue; }
        let ms = -Math.atan2(z[1], z[0]) / (TAU * f) * 1000; const per = 1000 / f; if (pts.length) ms -= per * Math.round((ms - pts.at(-1)[2]) / per); pts.push([t, pts.length ? ms - pts[0][2] : 0, ms]);
        $('drift').hidden = false; drawDrift(pts, total); say('drO', `Change so far: ${pts.at(-1)[1].toFixed(2)} ms`);
      }
      if (weak > 15 && pts.length < 3) return stopAll();
      $('barT').textContent = `Timing test, ${Math.max(0, Math.round((total - t0 / fd) / 6) / 10)} min left`; if (t0 / fd > total) stopAll();
    },
    mode(m) { if (m.mode === 'tone') n0 = m.n; else done(); },
  };
  send({ type: 'start', cfg: { mode: 'tone', f, level: level() } }); ui();
};
function drawDrift(p, total) {
  const { g, w, h } = frame('drift'), m = Math.max(3, ...p.map(q => Math.abs(q[1]))) * 1.15, y = v => (h - 20) / 2 - v / m * ((h - 20) / 2 - 8), px = t => 52 + t / total * (w - 56);
  g.fillStyle = '#2b3b39'; g.fillRect(52, y(2), w - 56, y(-2) - y(2)); g.fillStyle = css('--dim'); for (const v of [2, 0, -2]) g.fillText(v + ' ms', 0, y(v) + 4); g.fillText('0', 52, h - 4); g.textAlign = 'right'; g.fillText(total / 60 + ' min', w, h - 4);
  g.strokeStyle = css('--calm'); g.lineWidth = 2; g.beginPath(); p.forEach((q, i) => g[i ? 'lineTo' : 'moveTo'](px(q[0]), y(q[1]))); g.stroke();
}

// ---------- cancel ----------
let ab = false, abLog = null, locked = false, tones = [];
$('go').onclick = async () => {
  if (!stream && !await startMic()) return;
  ended = trip = ''; locked = false; wasAuto = true; say('abO', ''); say('canO', 'Listening for the hum. The speaker is silent.');
  job = { label: 'Canceling the hum' }; send({ type: 'start', cfg: { mode: 'auto', level: level() } }); ui();
};
function onAuto(m) {
  abLog?.push(m); tones = m.tones; if (mode !== 'auto' || ended) return;
  const now = m.state === 'on' || m.state === 'paused'; if (now !== locked) { locked = now; ui(); }
  const f = m.tones.map(t => t.f.toFixed(1) + ' Hz').join(' and '), st = {
    listen: m.waited < 9 ? 'Listening for the hum. The speaker is silent.' : 'No steady hum right now. Waiting quietly, and it will start by itself when the hum does.',
    learn: `Found ${f}. Playing short test sounds to learn how your speaker sounds here.`, on: `Canceling ${f}, and still adjusting.`, paused: 'Paused for comparison.', fade: 'Going quiet.' }[m.state];
  say('canO', st + (m.state === 'on' && m.limited ? '\nAt the volume limit, so it can only cancel part of the hum.' : '') + (trip && Date.now() - tripAt < 15000 ? '\n' + trip : ''), m.state === 'on' ? 'good' : '');
}
const wait = s => new Promise(r => setTimeout(r, s * 1000));
$('ab').onclick = async () => {
  ab = true; ui(); const off = [], on = [], pow = L => L.reduce((s, m) => s + m.tones.reduce((q, t) => q + t.heard ** 2, 0), 0) / L.length;
  for (let i = 0; i < 3 && ab && mode === 'auto'; i++) for (const [a, o] of [[false, off], [true, on]]) {
    say('abO', `Comparing, round ${i + 1} of 3: speaker ${a ? 'on' : 'off'}`); send({ type: 'active', on: a }); await wait(5); abLog = []; await wait(4); if (!ab || mode !== 'auto') break; const L = abLog.filter(m => m.state === (a ? 'on' : 'paused')); if (L.length && L.every(m => m.tones.every(t => t.heard !== null))) o.push(pow(L));
  }
  abLog = null; if (mode === 'auto') send({ type: 'active', on: true });
  if (!ab || off.length < 2 || on.length < 2) say('abO', 'The comparison was interrupted. Try again while it is canceling.');
  else { const mean = z => z.reduce((a, b) => a + b) / z.length, d = 10 * Math.log10(mean(on) / mean(off)), sp = Math.max(...off) / Math.min(...off); say('abO', `These tones are ${Math.abs(d).toFixed(1)} dB ${d < 0 ? 'quieter' : 'louder'} with canceling on, at the phone.${sp > 2.5 ? '\nThe hum itself changed a lot during the test, so treat this as rough.' : ''}`, d < -1 ? 'good' : 'bad'); }
  ab = false; ui();
};
$('dark').onclick = () => $('night').classList.add('on'); $('night').onclick = () => $('night').classList.remove('on');
if (!supported) { $('mic').disabled = $('go').disabled = true; say('canO', 'This browser cannot do this. Open the page in Chrome on Android.', 'bad'); }
