"""Measures how the subwoofer reaches the mic. Plays low sounds for about 1 min 45 s, once the hum pauses (waits up to 40 min).
Saves path-all.f32 (use this one) and path-a/b.f32, each from half of the sweeps. Run it again when the mic, subwoofer or a volume knob has moved."""
import datetime as dt, os, shutil, subprocess, sys, time, numpy as np
from scipy.linalg import solve_toeplitz
from scipy.signal import firwin, fftconvolve, resample_poly
R, fs, M, LEVEL = 48000, 2000, 800, .18
WAKE, T, S = 6, 12, 11                      # seconds: wake-up part, sweep spacing, sweep length
PLAYER = os.path.join(os.path.dirname(os.path.abspath(__file__)), 'SweepPlayer', 'bin', 'Release', 'net10.0-windows', 'SweepPlayer.dll')
DOTNET = shutil.which('dotnet') or os.path.expanduser('~/.dotnet/dotnet.exe')
log = lambda *a: print(dt.datetime.now().strftime('%H:%M:%S'), *a, flush=True)
def run(sig, tag, lim):
    a, b = 'sweep-%s-in.f32' % tag, 'sweep-%s-out.f32' % tag
    sig.astype(np.float32).tofile(a)
    p = subprocess.run([DOTNET, PLAYER, a, b, str(lim)], capture_output=True, text=True, timeout=len(sig) / R + 20)
    if p.returncode or 'jumps=0' not in p.stdout: log('player problem:', p.stdout, p.stderr[:300]); sys.exit(1)
    return np.fromfile(b, np.float32).astype(float)
def level(x, lo=34, hi=39):
    w = np.hanning(len(x)); P = abs(np.fft.rfft(x * w)) ** 2 * 2 / (len(x) * (w ** 2).sum()); f = np.fft.rfftfreq(len(x), 1 / R)
    return 10 * np.log10(P[(f >= lo) & (f < hi)].sum() + 1e-20)
stop, calm, last = time.time() + 2400, 0, 0
while calm < 2:
    if time.time() > stop: log('the hum did not pause, nothing played'); sys.exit(3)
    l = level(run(np.zeros(5 * R), 'listen', .1)[R:]); calm = calm + 1 if l < -68 else 0
    if calm or time.time() - last > 120: log('34-39 Hz %.1f dBFS' % l); last = time.time()
    if not calm: time.sleep(10)
fade = lambda t, d, f: np.clip(np.minimum(t, d - t) / f, 0, 1)
tw, ts = np.arange(4 * R) / R, np.arange(S * R) / R
one = np.concatenate([LEVEL * np.interp(28 + 18 * ts / S, [28, 30, 39.5, 42, 46], [.6, 1, 1, .4, .3]) * fade(ts, S, .25) * np.sin(2 * np.pi * (28 * ts + 18 * ts * ts / 2 / S)), np.zeros((T - S) * R)])
sig = np.concatenate([.15 * fade(tw, 4, .5) * np.sin(2 * np.pi * 36 * tw), np.zeros((WAKE - 4) * R)] + [s * one for s in (1, -1, -1, 1, -1, 1, 1, -1)])
log('playing'); x = run(sig, 'run', LEVEL + .0001); log('done, mic peak %.3f' % abs(x).max())
y, u = resample_poly(x, 1, 24), resample_poly(sig, 1, 24)
def fit(parts):
    ac, q = np.zeros(M), np.zeros(M)
    for k in parts:
        a = (WAKE + k * T) * fs; v, z = u[a:a + T * fs], y[a:a + T * fs]
        ac += [v[i:] @ v[:len(v) - i] for i in range(M)]; q += [z[i:] @ v[:len(v) - i] for i in range(M)]
    ac[0] *= 1.02
    return solve_toeplitz(ac, q)
H = lambda h, f: (h * np.exp(-2j * np.pi * f * np.arange(M) / fs)).sum()
full, a1, a2 = fit(range(8)), fit(range(4)), fit(range(4, 8))
for n, h in (('all', full), ('a', a1), ('b', a2)): h.astype(np.float32).tofile('path-%s.f32' % n)
bp = firwin(1601, [30, 45], fs=fs, pass_zero=False); c = slice(WAKE * fs, None)
print('30-45 Hz: heard %.1f, unexplained %.1f dBFS' % tuple(20 * np.log10(fftconvolve(v, bp, 'same')[c].std()) for v in (y, y - fftconvolve(u, full)[:len(y)])))
print(' Hz  level at full output  agreement of halves (dB, lower is better)')
for f in range(28, 50): print('%3d %12.1f %18.1f' % (f, 20 * np.log10(abs(H(full, f))) - 3, 20 * np.log10(abs(H(a1, f) - H(a2, f)) / abs(H(full, f)))))
