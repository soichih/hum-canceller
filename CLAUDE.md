# Notes for Claude Code

Goal: cancel a steady low hum near a pillow, with an Android phone as the microphone and controller and a Bluetooth (or wired) speaker. Static site, no build step, meant for GitHub Pages from `main`. See README.md for the design.

This repo is public: never add names, addresses, places or recordings.

## Findings so far (from one 6-second phone recording)
- Two clean tones at 35.2 and 37.1 Hz, about 15% of the recorded energy. A smeared cluster at 65-85 Hz holds over half.
- Best-case prediction, 37 Hz tones: about -11 dB at 20 ms delay, -8 at 50 ms, -7 at 100-300 ms. So a long fixed delay is fine.
- Best-case prediction, 75 Hz cluster: -13 dB at 10 ms, -1 dB at 50 ms. Out of reach over Bluetooth.
- Timing error limit at 37 Hz: 1 ms gives -13 dB, 2 ms gives -7 dB, 4.5 ms gives no benefit, 10 ms makes it 5 dB louder.
- This engine on that recording, simulated room, 200 ms delay: about -6 dB in the 33-40 Hz band.

## Speaker measurement
- Tones switched on and off replaced the sweep. All tones share one delay and drift; strength and phase are measured per tone, because speaker and room timing differ by frequency.
- Simulated with a weak speaker, error at 35-37 Hz is about 15%, against 26% for the sweep. It also survives steady delay drift, which broke the sweep.
- The measurement also reports timing wobble, so the separate timing test is optional.
- Volume is found by quick probes, and never goes above the user's limit.
- No microphone template: the mic's response is in both the hum and the speaker measurement, so it cancels out.
- On a real phone and Bluetooth speaker: the old sweep heard nothing. The on/off tones worked at 18% volume: 35, 37, 52, 75 and 130 Hz clear, 42.5 Hz not heard, delay about 679 ms, drifting a steady -9 ppm (3.5 ms in 6 minutes). So the helper tone must be chosen from what was heard.

## Status
- `npm test` passes (14 tests). The page was also run in headless Chromium with a simulated room.
- Published at https://soichih.github.io/hum-canceller/ (Pages, `main`, root).
- Canceling has not been tried in a real room.

## Next
1. On the phone: can the speaker play 37 Hz, and is its delay steady to about 2 ms over 10 minutes?
2. If both hold, try canceling. If the web page is too limited (screen must stay on, mic processing, Bluetooth call mode), consider a native Android app.
