# Hum canceller

An experimental web app that tries to cancel a steady, very low hum (about 30-45 Hz) near your pillow. A phone listens, and a speaker plays the opposite wave.

**Try it: https://soichih.github.io/hum-canceller/**

No build step and no dependencies. Sound is processed on the phone and never uploaded.

## Use it

Open it in Chrome on Android, over HTTPS, with the phone near your pillow and the speaker close by.

1. While the hum is on, tap **Start**. It listens for about 8 seconds, plays a few low test sounds, then starts canceling.
2. Tap **Compare on and off** to see whether it really helps.
3. If it can't hear the speaker, **Speaker checks** can show which notes the speaker manages and whether its delay is steady.

"Never louder than" is a hard ceiling. The app picks its own volume below it.

## How it works

- `engine.js` runs in an AudioWorklet. It finds steady tones between 28 and 70 Hz that stand well clear of the background.
- For each tone it plays short push-pull nudges, louder each time, until the microphone hears their effect. That gives the right volume and phase.
- About every 3 seconds it updates three things together with a Kalman filter: the hum, how fast its phase is turning, and the speaker's effect. Slow Bluetooth clock drift and a wandering hum both show up as turning, so it aims at where the hum will be when the sound arrives.
- When it is quiet it adjusts very little. When the hum creeps back it checks more.
- It ignores readings spoiled by loud bumps. If the hum gets louder it goes quiet and learns again, and stops after six tries. If the hum stops, it goes quiet and waits.
- `analysis.js` has the spectrum and the speaker measurement. `app.js` is the screen.

## Windows app

[windows/](windows/) has a separate, faster version for a PC with a sound card, a wired microphone and a subwoofer.

## Limits

- Only steady tones can be canceled. Voices, bangs and wavering rumbles can't.
- The quiet zone is small: very roughly 90 cm around the phone at 37 Hz.
- The speaker must be able to play the tone. Many small Bluetooth speakers can't play 37 Hz.
- It has been tested in simulation only, not yet in a real room.
- It needs the screen on ("Dark screen" blacks it out).

## Develop

`npm test` runs the engine against a simulated room (Node 22 or later). To run the app locally: `python3 -m http.server`, then open http://localhost:8000.
