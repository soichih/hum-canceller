# Hum canceller

An experimental web app that tries to cancel a steady, very low hum (about 30-45 Hz) near your pillow. A phone listens, and a speaker plays the opposite wave.

**Try it: https://soichih.github.io/hum-canceller/**

No build step and no dependencies. Sound is processed on the phone and never uploaded.

## Use it

Open it in Chrome on Android, over HTTPS. Work down the page:

1. **Listen**: shows the low spectrum and the steady tones it finds. It can also save a low-frequency recording.
2. **Set the volume limit**: check that the speaker plays 37 Hz cleanly. This is a ceiling: the app picks its own volume below it.
3. **Measure the speaker**: 13 tones, switched on and off three times, teach it the speaker's delay and its response at each frequency. It starts quietly and raises its own volume until the low tones are clear. The higher tones pin down the timing. The low ones are measured one by one.
4. **Long timing test** (optional): measuring already checks that the delay is steady. This looks for rarer jumps over 2 or 10 minutes, mostly a Bluetooth problem.
5. **Cancel the hum**: then use "Compare on and off" to see whether it really helps.

## How it works

- `engine.js` runs in an AudioWorklet. It subtracts its own expected sound from the microphone to estimate the hum, fits each tone's level, phase and frequency, and plays the opposite, allowing for the speaker's delay.
- A faint pilot tone tracks changes in the speaker delay while it runs.
- It mutes and re-checks if the hum gets louder at the phone, and stops after six tries.
- `analysis.js` has the spectrum, speaker measurement and timing maths. `app.js` is the screen.

## Limits

- Only steady tones can be canceled. Voices, bangs and wavering rumbles can't.
- The quiet zone is small: very roughly 90 cm around the phone at 37 Hz.
- The speaker must be able to play the tone. Many small Bluetooth speakers can't play 37 Hz.
- It has been tested in simulation only, not yet in a real room.
- It needs the screen on ("Dark screen" blacks it out).

## Develop

`npm test` runs the engine against a simulated room (Node 22 or later). To run the app locally: `python3 -m http.server`, then open http://localhost:8000.
