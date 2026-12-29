# Hum canceller for Windows

An experimental native app that makes a steady, very low hum (about 34-39 Hz, and other steady hums up to 100 Hz) quieter at one spot, using a wired microphone, an ASIO sound card and a powered subwoofer. Sound is processed on the PC and never uploaded.

**Experimental: stay with it while it runs, and start with the subwoofer turned down.** It can make a hum louder if something changes. It has a hard output limit and checks itself, but the newest version has not been proven over a whole night.

**If you have a version from before the window (`App`) was added, please update.** It could feed back and make a loud 58 Hz squeal.

## What to expect

In one real room: typically 13-16 dB quieter at the microphone. The quiet zone is small, roughly 30-45 cm around the mic at 36 Hz and less for higher pitches. Voices, traffic and other changing sounds are not reduced.

## What you need

- A sound card with an ASIO driver. The name `Focusrite USB ASIO` is written in `Live/Program.cs` and `SweepPlayer/Program.cs`; change it for another card.
- A mic on input 1, close to where your head is, and a subwoofer that plays 35 Hz on the line outputs. Direct monitoring off.
- .NET 10 SDK, and Python 3 with `numpy` and `scipy` for measuring and testing.

## Use it

Run these from this folder.

1. Build: `dotnet build Live -c Release`, `dotnet build App -c Release` and `dotnet build SweepPlayer -c Release`
2. Measure the subwoofer (**plays low sounds** for about 1 min 45 s; start with it turned down): `python measure.py`
3. Open the window: `App/bin/Release/net10.0-windows/HumCanceller.exe`, then press **Start**. Tick "Listen only" first if you want to try it without sound.

It listens, and starts by itself when it hears a hum. Escape or **Stop** ends it. Closing the window ends it too. Measure again whenever the mic, the subwoofer or a volume knob has moved.

Without the window: `dotnet Live/bin/Release/net10.0-windows/Live.dll play path-all.f32 3600 0.5` cancels for up to an hour (`muted path-all.f32 60` only listens). To stop it early, create a file called `stop.txt` here, and delete it before the next run.

`python on_off.py` shows what the newest run really did, on against off. It needs pauses, so keep `offSeconds` above 0 for that.

## What it saves

All of this stays on your PC, and git ignores it.

- `live-*.f32`: what the mic heard, at most the last hour, written when you stop. These are recordings of your room.
- `live-window-*.txt`: what the canceller reported.
- `hum-log.csv`: one line a minute with the hum's level and pitch.

To log the outside temperature as well, create `weather.json` with `{ "latitude": 0.0, "longitude": 0.0 }` for your area. The app then sends those coordinates to open-meteo.com every 10 minutes. Without the file it asks nothing.

## Settings

Edit `settings.json`, or use the sliders in the window. A running canceller picks up changes within a few seconds.

| Setting | Meaning |
|---|---|
| `waitSeconds` | how long the hum must be heard before it starts (2-15) |
| `quietestHumDb` | ignore hums quieter than this at the mic |
| `onSeconds`, `offSeconds` | it pauses regularly to measure the real difference; `offSeconds` 0 means no pauses |
| `maxRiseDbPerSecond` | the fastest its own sound may get louder |
| `loudestDb` | the loudest its own sound may get at the mic |

## How it works

- It subtracts its own sound from the mic signal to get the hum alone, predicts where the hum will be when the sound arrives, and plays the opposite.
- It learns 50 times a second. It only starts when nearly all the low sound sits in one or two narrow pitches, so footsteps and rumble shouldn't set it off.
- Before playing, a soft 2-second tone wakes the subwoofer and measures its strength and timing.
- Those drift while it plays, in a real room by more than half within 20 minutes. So about once a minute it adds two very quiet tones, 3 Hz to either side of the hum, and measures again. It corrects in small steps, compares the level at the mic with before, and takes the steps back if it got louder.
- Other steady hums get their own canceller, up to three at a time. Their test tones are 1.25 Hz off the hum's pitch, so that a sleeping subwoofer can't look like a valid answer.
- It goes quiet and checks itself if the level rises, if a tone of its own making appears, or if playing doesn't make it quieter. It keeps going through short thumps without learning from them.

## Known weak spots

- If a second hum (for example at 50 Hz) stops suddenly, it can add a low sound of its own for a few seconds.
- Following the drift has been tried on one real hum only. The rest was simulated.
- The level "without canceling" in the window is an estimate, and has been several dB too high at times.
- How it sounds away from the mic has not been measured.

## Test

`python test.py` checks it against an invented room and hum. It plays no sound.
