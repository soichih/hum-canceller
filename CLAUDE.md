# Notes for Claude Code

Goal: cancel a steady low hum near a pillow, with an Android phone as the microphone and controller and a Bluetooth (or wired) speaker. Static site, no build step, meant for GitHub Pages from `main`. See README.md for the design.

This repo is public: never add names, addresses, places or recordings.

## Findings so far (from one 6-second phone recording)
- Two clean tones at 35.2 and 37.1 Hz, about 15% of the recorded energy. A smeared cluster at 65-85 Hz holds over half.
- Best-case prediction, 37 Hz tones: about -11 dB at 20 ms delay, -8 at 50 ms, -7 at 100-300 ms. That came from 6 seconds only. Longer recordings show the pitch drifts, so keep the delay as short as possible.
- Best-case prediction, 75 Hz cluster: -13 dB at 10 ms, -1 dB at 50 ms. Out of reach over Bluetooth.
- Timing error limit at 37 Hz: 1 ms gives -13 dB, 2 ms gives -7 dB, 4.5 ms gives no benefit, 10 ms makes it 5 dB louder.
- This engine on that recording, simulated room, 200 ms delay: about -6 dB in the 33-40 Hz band.

## Canceling (one button, learns as it goes)
- Replaced measure-first canceling and its helper tone. No calibration, and the delay does not need to be known.
- Loudness-only guessing (keep a change if it got quieter) was simulated first and fails once the hum's pitch wanders by 0.01 Hz: each guess takes about 3 s. Using the phase the microphone hears fixes that.
- Only steady tones: with 0.7 s of delay, nothing else in the recording was predictable (33-37 Hz about -5 dB, 20-30 and 40-90 Hz none).
- Simulated with the recording's background level: steady hum about -10 dB, pitch wandering 0.01 Hz about -7 dB with some 30 s stretches near 0, 100 ppm drift about -6 dB, thumps 25 times louder than the hum about -5 dB.
- Tried and dropped: always fading over 3 s (limits it to -4 dB), a constant wiggle (costs 3 dB on a steady hum), weighting readings by broadband noise (worse).

## Speaker measurement
- Tones switched on and off replaced the sweep. All tones share one delay and drift; strength and phase are measured per tone, because speaker and room timing differ by frequency.
- Simulated with a weak speaker, error at 35-37 Hz is about 15%, against 26% for the sweep. It also survives steady delay drift, which broke the sweep.
- The measurement also reports timing wobble, so the separate timing test is optional.
- Volume is found by quick probes, and never goes above the user's limit.
- No microphone template: the mic's response is in both the hum and the speaker measurement, so it cancels out.
- On a real phone and Bluetooth speaker: the old sweep heard nothing. The on/off tones worked at 18% volume: 35, 37, 52, 75 and 130 Hz clear, 42.5 Hz not heard, delay about 679 ms, drifting a steady -9 ppm (3.5 ms in 6 minutes). So the helper tone must be chosen from what was heard.

## Status
- `npm test` passes (17 tests). The page was also run in headless Chromium with a simulated room.
- Published at https://soichih.github.io/hum-canceller/ (Pages, `main`, root).
- Canceling has not been tried in a real room.

## Windows app (`windows/`)
- Native C# app: ASIO sound card, wired mic and a powered subwoofer. Independent of the web app. See `windows/README.md`.
- `Live/Canceller.cs` is the math. `Live/Program.cs` decides when to play and has the sound card code. `App/Program.cs` is the window; it runs `Live.dll` as a separate program. After a change, build and run `python windows/test.py` (no sound, no recordings).
- Real room: typically 13-16 dB quieter at the mic, on against off.
- The speaker's strength at the mic drifts by more than half within 20 minutes, so it is measured again while playing. Too strong an assumed speaker costs the most; up to twice too weak does no harm.
- Open: a whole night with the newest version, how it sounds away from the mic, a second hum that stops suddenly. Not ready for unattended use.

## Next
1. On the phone: Start, then Compare on and off. Does it get quieter in the real room?
2. If the web page is too limited (screen must stay on, mic processing), consider a native Android app.
