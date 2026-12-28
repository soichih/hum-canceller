"""Checks the canceller without a sound card or any recording: an invented room, an invented hum, no sound played."""
import os, re, shutil, subprocess, sys, tempfile, numpy as np
from concurrent.futures import ThreadPoolExecutor
from scipy.signal import butter, sosfilt
fs, S = 2000, 80
here = os.path.dirname(os.path.abspath(__file__))
dll = os.path.join(here, 'Live', 'bin', 'Release', 'net10.0-windows', 'Live.dll')
dotnet = shutil.which('dotnet') or os.path.expanduser('~/.dotnet/dotnet.exe')
rng = np.random.default_rng(1)
t = np.arange((S + 2) * fs) / fs
band = lambda lo, hi, n=2: butter(n, [lo, hi], 'bandpass', fs=fs, output='sos')

# subwoofer to mic: 15 ms away, with two echoes
d = np.zeros(800)
d[30], d[48], d[70] = 1, -.3, .2
room = sosfilt(band(25, 150), d)
room *= .025 / abs((room * np.exp(-2j * np.pi * 36 * np.arange(800) / fs)).sum())
known = 1.3 * np.r_[room[1:], 0]                 # the canceller starts with a slightly wrong idea of the room
rumble = sosfilt(band(15, 200), rng.normal(size=len(t)))
rumble *= 3e-4 / rumble.std()
steps = sum(.02 * np.exp(-np.maximum(t - a, 0) / .1) * (t >= a) * np.sin(2 * np.pi * 38 * (t - a)) for a in range(12, S, 9))
hum = .0022 * np.sin(2 * np.pi * 35.3 * t) + .0012 * np.sin(2 * np.pi * 37 * t + 1)

def run(name, x, wait):
    with tempfile.TemporaryDirectory() as q:
        for n, v in (('room', room), ('known', known), ('hum', x)):
            v.astype('<f4').tofile(os.path.join(q, n + '.f32'))
        p = subprocess.run([dotnet, dll, 'offline', 'known.f32', 'room.f32', 'hum.f32', '0', str(S), '0.5'], cwd=q,
                           capture_output=True, text=True, env={**os.environ, 'HUM_WAIT': str(wait)}, timeout=120)
        assert p.returncode == 0, p.stderr
        y = np.fromfile(os.path.join(q, 'live-offline-mic.f32'), '<f4').astype(float)
    a, b = (sosfilt(band(34, 39, 4), v)[45 * fs:len(y)] for v in (x, y))
    return name, 20 * np.log10(b.std() / a.std()), float(re.search(r'peak out ([\d.]+)', p.stdout)[1]), p.stdout

cases = [('steady hum', hum + rumble, 3), ('steady hum, 10 s wait', hum + rumble, 10), ('no hum, rumble and footsteps', rumble + steps, 3)]
with ThreadPoolExecutor(3) as ex:
    results = list(ex.map(lambda c: run(*c), cases))
bad = 0
for i, (name, change, peak, text) in enumerate(results):
    ok = change < -8 if i < 2 else peak == 0
    bad += not ok
    print('%-5s %-30s change at the mic %.1f dB, loudest output %.2f' % ('ok' if ok else 'FAIL', name, change, peak))
    if not ok: print(text)
sys.exit(bad > 0)
