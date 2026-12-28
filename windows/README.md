# Hum canceller for Windows

An experimental native app that makes a steady, very low hum (about 34-39 Hz) quieter at one spot, using a wired microphone, an ASIO sound card and a powered subwoofer. Sound is processed on the PC and never uploaded.

**Experimental: stay with it while it runs.** It can make a hum louder if something changes. It has a hard output limit and stops itself when it seems to make things worse, but it has not been proven over long runs.

## What you need

- A sound card with an ASIO driver. The name `Focusrite USB ASIO` is written in `Live/Program.cs` and `SweepPlayer/Program.cs`; change it for another card.
- A mic on input 1, close to where your head is, and a subwoofer that plays 35 Hz on the line outputs. Direct monitoring off.
- .NET 10 SDK, and Python 3 with `numpy` and `scipy` for measuring and testing.

## Use it

Run these from this folder.

1. Build: `dotnet build Live -c Release` and `dotnet build SweepPlayer -c Release`
2. Measure the subwoofer (**plays low sounds** for about 1 min 45 s; start with it turned down): `python measure.py`
3. Listen only, no sound: `dotnet Live/bin/Release/net10.0-windows/Live.dll muted path-all.f32 60`
4. Cancel, for up to an hour: `dotnet Live/bin/Release/net10.0-windows/Live.dll play path-all.f32 3600 0.5`
5. See what it really did, on against off: `python on_off.py`

To stop it early, create a file called `stop.txt` here. Delete it before the next run. Measure again whenever the mic, the subwoofer or a volume knob has moved.

Each run saves what the mic heard as `live-*.f32`. Those are recordings of your room, so git ignores them.

## Settings

Edit `settings.json`. A running canceller picks up changes within a few seconds.

| Setting | Meaning |
|---|---|
| `waitSeconds` | how long the hum must be heard before it starts (2-15) |
| `quietestHumDb` | ignore hums quieter than this at the mic |
| `onSeconds`, `offSeconds` | it pauses regularly to measure the real difference; `offSeconds` 0 means no pauses |

## How it works

- It subtracts its own sound from the mic signal to get the hum alone, predicts where the hum will be when the sound arrives, and plays the opposite.
- It learns 50 times a second. It only starts when nearly all the low sound sits in one or two narrow pitches, so footsteps and rumble shouldn't set it off.
- Before playing, a soft 2-second tone wakes the subwoofer and measures its strength and timing, because both change within the hour.
- It goes quiet and checks itself if the level rises, if a tone of its own making appears, or if the subwoofer doesn't reach the mic. It keeps going through short thumps without learning from them.

## Test

`python test.py` checks it against an invented room and hum. It plays no sound.
