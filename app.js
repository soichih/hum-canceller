import { spectrum, peaks, sweepResponse, lockin, wav } from './analysis.js';
const $ = i => document.getElementById(i), TAU = 2 * Math.PI, css = n => getComputedStyle(document.documentElement).getPropertyValue(n);
const store = { get(k) { try { return localStorage.getItem(k); } catch { return null; } }, set(k, v) { try { localStorage.setItem(k, v); } catch {} } };
let ctx, node, stream, src, fd = 1000, mode = 'idle', cal = null, job = null, rec = null, lock = null, found = [];
const X = [], R = []; let last = 0; // recent decimated samples, for the live view
const level = () => $('lvl').value / 100;
const send = m => node.port.postMessage(m);
const say = (id, t, c = '') => { $(id).textContent = t; $(id).className = 'out ' + c; };

// ---------- start ----------
async function openMic(id) {
  stream?.getTracks().forEach(t => t.stop()); src?.disconnect();
  stream = await navigator.mediaDevices.getUserMedia({ audio: { echoCancellation: false, noiseSuppression: false, autoGainControl: false, channelCount: 1, ...(id ? { deviceId: { exact: id } } : {}) } });
  src = ctx.createMediaStreamSource(stream); src.connect(node); cal = null;
  const t = stream.getAudioTracks()[0], s = t.getSettings?.() || {}, on = ['echoCancellation', 'noiseSuppression', 'autoGainControl'].filter(k => s[k]);
  t.onended = () => { stopAll(); say('heard', 'The microphone was disconnected. Tap Start microphone again.', 'bad'); };
  const list = (await navigator.mediaDevices.enumerateDevices()).filter(d => d.kind === 'audioinput'), sel = $('dev');
  sel.replaceChildren(...list.map((d, i) => new Option(d.label || 'Microphone ' + (i + 1), d.deviceId, false, d.deviceId === s.deviceId))); sel.hidden = list.length < 2;
  note = /bluetooth|headset|hands.?free/i.test(t.label) ? "This is a Bluetooth microphone. Choose the phone's own microphone, or the speaker may lose its bass." : on.length ? 'This phone keeps some voice processing on, which can hide the hum: ' + on.join(', ') + '.' : '';
}
let note = '';
$('mic').onclick = async () => {
  $('mic').disabled = true;
  try {
    if (!ctx) {
      ctx = new AudioContext({ latencyHint: 'playback' }); await ctx.audioWorklet.addModule('worklet.js');
      node = new AudioWorkletNode(ctx, 'hum', { outputChannelCount: [2] }); node.connect(ctx.destination); node.port.onmessage = e => onMsg(e.data);
      fd = ctx.sampleRate / Math.round(ctx.sampleRate / 1000);
      navigator.mediaDevices.addEventListener?.('devicechange', () => { if (cal) { cal = null; if (mode !== 'idle') stopAll(); say('calO', 'An audio device connected or disconnected. Measure the speaker again.', 'bad'); ui(); } });
    }
    await ctx.resume(); await openMic($('dev').value); $('mic').textContent = 'Microphone on';
    document.querySelectorAll('button').forEach(b => { if (!['mic', 'can', 'ab', 'dark'].includes(b.id)) b.disabled = false; });
  } catch (e) {
    $('mic').disabled = false;
    say('heard', e.name === 'NotAllowedError' ? 'The microphone is blocked. Allow it in the site settings (the icon beside the address), then try again.' : e.name === 'NotFoundError' ? 'No microphone was found.' : 'Could not start: ' + e.message, 'bad');
  }
  ui();
};
$('dev').onchange = async () => { stopAll(); try { await openMic($('dev').value); } catch (e) { say('heard', 'Could not use that microphone: ' + e.message, 'bad'); } ui(); };

// ---------- engine messages ----------
function onMsg(m) {
  if (m.type === 'data') {
    X.push(m.x); R.push(m.r); if (X.length > 160) X.shift(), R.shift(); last = m.n;
    rec?.push(m.x); if (rec) { const s = Math.floor(rec.length * 100 / fd); $('recT').textContent = `${Math.floor(s / 60)}:${String(s % 60).padStart(2, '0')} recorded`; if (s >= 1800) endRec(); }
    job?.data?.(m); if (++tickN % 5 === 0) draw();
  } else if (m.type === 'mode') { mode = m.mode; job?.mode?.(m); if (mode === 'idle') { job = null; } ui(); }
  else if (m.type === 'cancel') onCancel(m);
  else if (m.type === 'trip') { trip = m.trips >= 6 ? 'Stopped: the hum kept getting louder. Measure the speaker again.' : m.why === 'jump' ? 'The speaker delay jumped. Muted, checking again.' : 'It got louder at the phone. Muted, checking again.'; tripAt = Date.now(); }
}
let tickN = 0, trip = '', tripAt = 0;
function ui() {
  const run = mode !== 'idle' || !!job; $('bar').classList.toggle('on', run); $('barT').textContent = { tone: job?.label || 'Playing a tone', sweep: 'Measuring', cancel: 'Canceling' }[mode] || 'Working';
  const ready = !!stream && !run; for (const b of ['cal', 'dr']) $(b).disabled = !ready; document.querySelectorAll('[data-tone]').forEach(b => b.disabled = !ready);
  $('can').disabled = !ready || !cal; $('ab').disabled = mode !== 'cancel' || ab; $('dark').disabled = mode !== 'cancel'; $('lvl').disabled = run; $('dev').disabled = run;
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
  let mx = 1e-7; for (let f = 25; f < hi; f += sp.df) mx = Math.max(mx, sp.a[Math.round(f / sp.df)]);
  const y = v => base - Math.max(0, 1 + Math.log10(v / mx + 1e-9) / 2.2) * (base - top);
  g.textAlign = 'center'; for (const f of [40, 60, 80, 100]) g.fillText(f + ' Hz', px(f), h - 5);
  g.beginPath(); g.moveTo(0, base); for (let i = Math.ceil(lo / sp.df); i * sp.df <= hi; i++) g.lineTo(px(i * sp.df), y(sp.a[i])); g.lineTo(w, base); g.closePath(); g.fillStyle = css(mode === 'cancel' ? '--calm' : '--hum'); g.fill();
  if (mode !== 'idle') return;
  if (X.length < 60) return say('heard', 'Listening. Give it a few seconds.');
  found = peaks(sp, 30, 45); g.fillStyle = css('--ink'); found.forEach((p, i) => g.fillText(p.f.toFixed(1), px(p.f) + (found.length > 1 ? (i ? 16 : -16) : 0), Math.max(14, y(p.a) - 8)));
  say('heard', (found.length ? `Steady tones between 30 and 45 Hz: ${found.map(p => p.f.toFixed(1) + ' Hz').join(', ')}.` : 'No steady tone between 30 and 45 Hz right now.') + (note ? '\n' + note : ''), note ? 'bad' : '');
}

// ---------- recording ----------
function endRec() { const d = flat(rec, rec.length), a = document.createElement('a'); rec = null; $('rec').textContent = 'Record'; a.href = URL.createObjectURL(new Blob([wav(d, Math.round(fd))], { type: 'audio/wav' })); const t = new Date(); a.download = `hum-${t.getFullYear()}-${t.getMonth() + 1}-${t.getDate()}-${t.getHours()}${String(t.getMinutes()).padStart(2, '0')}.wav`; a.click(); setTimeout(() => URL.revokeObjectURL(a.href), 60000); $('recT').textContent = 'Saved to your downloads.'; }
$('rec').onclick = () => { if (rec) endRec(); else { rec = []; $('rec').textContent = 'Stop and save'; } };

// ---------- volume and tones ----------
$('lvl').value = store.get('level') || 10; const showL = () => $('lvlT').textContent = $('lvl').value + '%'; showL();
$('lvl').oninput = () => { showL(); store.set('level', $('lvl').value); if (cal) { cal = null; say('calO', 'The volume limit changed. Measure the speaker again.'); ui(); } };
document.querySelectorAll('[data-tone]').forEach(b => b.onclick = () => { job = { label: `Playing ${b.dataset.tone} Hz` }; send({ type: 'start', cfg: { mode: 'tone', f: +b.dataset.tone, level: level() } }); });

// ---------- measure ----------
$('cal').onclick = () => {
  const x = [], r = []; let n0 = -1; const P = 10, reps = 4; cal = null; say('calO', 'Measuring. Please stay quiet.');
  job = {
    data(m) { if (n0 < 0) return; for (let i = 0; i < 100; i++) if (m.n - 99 + i >= n0) { x.push(m.x[i]); r.push(m.r[i]); } $('barT').textContent = `Measuring, ${Math.max(0, Math.round(P * reps - x.length / fd))} s left`; },
    mode(m) {
      if (m.mode === 'sweep') { n0 = m.n; return; }
      if (x.length < (P * reps - 1) * fd) return say('calO', 'Measurement stopped early.');
      const c = sweepResponse(x, r, fd, P, reps), q = f => { const a = c.snr(f); return a > 10 ? 'clear' : a > 5 ? 'weak' : 'not heard'; }, fs = [35, 37, 42, 50, 75], ok = c.snr(37) > 5;
      cal = [37, 50, 75].some(f => c.snr(f) > 5) ? c : null;
      say('calO', cal ? `Delay: ${Math.round(c.delay * 1000)} ms\n${fs.map(f => `${f} Hz: ${q(f)}`).join('\n')}\n${ok ? 'The phone can hear this speaker at 37 Hz, so canceling is worth a try.' : 'This speaker is too weak at 37 Hz here. Move it closer, raise the volume a little, or use a bigger speaker.'}` : 'The phone could not hear the speaker. Check that sound comes from the speaker you expect, move it closer, or raise the volume a little.', ok ? 'good' : 'bad');
      if (cal) drawResp(c);
    },
  };
  send({ type: 'start', cfg: { mode: 'sweep', f0: 25, f1: 110, dur: 8, period: P, reps, level: level() } }); ui();
};
function drawResp(c) {
  $('resp').hidden = false; const { g, w, h } = frame('resp'), px = f => (f - 26) / 80 * w, mx = Math.max(...c.curve.map(p => p[1])), y = v => 24 + Math.min(1, -20 * Math.log10(v / mx + 1e-9) / 40) * (h - 48);
  g.fillText('Speaker strength at the phone', 0, 14); g.textAlign = 'center'; for (const f of [37, 50, 75, 95]) g.fillText(f + ' Hz', px(f), h - 5);
  g.strokeStyle = css('--line'); g.beginPath(); for (const f of [37, 75]) g.moveTo(px(f), 24), g.lineTo(px(f), h - 22); g.stroke();
  g.strokeStyle = css('--calm'); g.lineWidth = 3; g.beginPath(); c.curve.forEach(([f, v], i) => g[i ? 'lineTo' : 'moveTo'](px(f), y(v))); g.stroke();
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
$('fill').onclick = () => { if (!found.length) return say('canO', 'No steady tone between 30 and 45 Hz right now. Wait until the hum is on.', 'bad'); $('t0').value = found[0].f.toFixed(1); $('t1').value = found[1] ? found[1].f.toFixed(1) : ''; say('canO', ''); };
let ab = false, abLog = null;
$('can').onclick = () => {
  const f = ['t0', 't1'].map(i => parseFloat($(i).value)).filter(v => v >= 25 && v <= 90); say('abO', '');
  if (!f.length) return say('canO', 'Enter at least one tone between 25 and 90 Hz.', 'bad');
  if (f.length > 1 && Math.abs(f[0] - f[1]) < 1) return say('canO', 'The two tones must be at least 1 Hz apart.', 'bad');
  const w = f.filter(v => cal.snr(v) < 5); if (w.length) return say('canO', `The phone can't hear your speaker well enough at ${w.join(' and ')} Hz, so canceling there could make it louder.`, 'bad');
  const pf = [42.5, 47, 52].find(p => f.every(v => Math.abs(v - p) > 3)), pilot = cal.snr(pf) > 8 ? { f: pf, S: cal.at(pf), level: level() * .08 } : undefined;
  trip = ''; job = { label: 'Canceling' }; send({ type: 'active', on: true }); send({ type: 'start', cfg: { mode: 'cancel', level: level(), delay: cal.delay, tones: f.map(v => ({ f: v, S: cal.at(v) })), pilot } });
  // The engine's cancel start turns itself on; pausing is only for comparisons.
};
function onCancel(m) {
  abLog?.push(m);
  if (mode !== 'cancel') return;
  const st = { listen: 'Listening first', on: 'Canceling', paused: 'Paused for comparison', stopped: 'Stopped' }[m.state];
  say('canO', `${st}\nTones: ${m.tones.map(t => t.f.toFixed(2) + ' Hz').join(', ')}${m.pilotOk ? `\nDelay moved ${(m.dtau * 1000).toFixed(1)} ms since measuring` : ''}${m.limited ? '\nAt the volume limit, so it can only cancel part of the hum.' : ''}${trip && Date.now() - tripAt < 15000 ? '\n' + trip : ''}`);
}
const wait = s => new Promise(r => setTimeout(r, s * 1000));
$('ab').onclick = async () => {
  ab = true; ui(); const off = [], on = [], pow = L => L.reduce((s, m) => s + m.tones.reduce((q, t) => q + t.heard ** 2, 0), 0) / L.length;
  for (let i = 0; i < 3 && ab && mode === 'cancel'; i++) for (const [a, o] of [[false, off], [true, on]]) {
    say('abO', `Comparing, round ${i + 1} of 3: speaker ${a ? 'on' : 'off'}`); send({ type: 'active', on: a }); await wait(5); abLog = []; await wait(4); if (!ab || mode !== 'cancel') break; const L = abLog.filter(m => m.state === (a ? 'on' : 'paused')); if (L.length) o.push(pow(L));
  }
  abLog = null; if (mode === 'cancel') send({ type: 'active', on: true });
  if (!ab || off.length < 2 || on.length < 2) say('abO', 'The comparison was interrupted. Try again while it is canceling.');
  else { const mean = z => z.reduce((a, b) => a + b) / z.length, d = 10 * Math.log10(mean(on) / mean(off)), sp = Math.max(...off) / Math.min(...off); say('abO', `These tones are ${Math.abs(d).toFixed(1)} dB ${d < 0 ? 'quieter' : 'louder'} with canceling on, at the phone.${sp > 2.5 ? '\nThe hum itself changed a lot during the test, so treat this as rough.' : ''}`, d < -1 ? 'good' : 'bad'); }
  ab = false; ui();
};
$('dark').onclick = () => $('night').classList.add('on'); $('night').onclick = () => $('night').classList.remove('on');
if (!navigator.mediaDevices?.getUserMedia || !window.AudioWorkletNode) { $('mic').disabled = true; say('heard', 'This browser cannot do this. Open the page in Chrome on Android.', 'bad'); }
