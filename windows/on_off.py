"""True on/off comparison of the newest live run: measured at the mic only, nothing estimated."""
import numpy as np, glob, os, sys
from scipy.signal import firwin, fftconvolve
fs = 2000; m = sys.argv[1] if len(sys.argv) > 1 else max(glob.glob('live-*-play-mic.f32'), key=os.path.getmtime)
x = np.fromfile(m, '<f4').astype(float); u = np.fromfile(m.replace('-mic', '-out'), '<f4').astype(float); N = len(x) // fs
play = np.array([np.sqrt(np.mean(u[k * fs:(k + 1) * fs] ** 2)) for k in range(N)]) > 1e-3
since = np.zeros(N, int)
for k in range(1, N): since[k] = since[k - 1] + 1 if play[k] == play[k - 1] else 0
on, off = play & (since >= 8), ~play & (since >= 2) & (np.arange(N) >= 5); print(m, N, 's, on', on.sum(), 's, off', off.sum(), 's')
db = lambda p: 10 * np.log10(p + 1e-20); P = {}
for n, lo, hi in (('hum 34-39', 34, 39), ('below 30-34', 30, 34), ('above 39-44', 39, 44), ('all 25-60', 25, 60)):
    y = fftconvolve(x, firwin(2001, [lo, hi], fs=fs, pass_zero=False), 'same'); p = P[n] = (y[:N * fs].reshape(N, fs) ** 2).mean(1)
    if on.any() and off.any(): print('%-12s off %.1f  on %.1f  change %.1f dB (medians %.1f)' % (n, db(p[off].mean()), db(p[on].mean()), db(p[on].mean()) - db(p[off].mean()), db(np.median(p[on])) - db(np.median(p[off]))))
p = P['hum 34-39']; edges = np.r_[0, np.where(np.diff(play.astype(int)))[0] + 1, N]
print('stretches:', ' '.join('%s@%d:%.0f' % ('ON' if play[a] else 'off', a, db(p[a + (4 if play[a] else 1):b].mean())) for a, b in zip(edges[:-1], edges[1:]) if b - a > 6))
