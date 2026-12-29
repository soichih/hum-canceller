using System.Numerics;

namespace Hum;

public sealed class Settings
{
    public double Center = 36.75;      // Hz, middle of the band we work in
    public double Tone => Center - 0.75;   // Hz, the test tone, and where the speaker's strength is exact
    public double Wide = 9, Watch = 14; public int WatchLen = 401;   // Hz to either side: learned from a little, and watched for getting louder
    public int Phase = 0;              // ticks; several cancellers do their heavy work at different moments
    public int Taps = 30;              // predictor memory, 20 ms per tap
    public double Forget = 0.997;      // per update, 50 updates a second
    public int InputLen = 321;         // samples at 2 kHz, the fast input filter
    public double InputDelay = 0.035;  // s, the delay it is designed for
    public double InputEdge = 9.5;     // Hz from the centre: everything further away is kept out. Speakers are often far stronger at 45-75 Hz, and feed back there
    public double TrainCut = 2.5;      // Hz, width of the band we try to make quiet
    public double WideWeight = 0.05;    // how much the rest of the band counts while learning
    public double Load = 3e-2;         // keeps the solution small and stable
    public double Headroom = 1;        // how far above the hum's usual level (+3 dB) our sound may go. Two pitches together peak well above their average
    public double SideLoad = 0.3;      // how strongly output outside 34-39.5 Hz is discouraged
    public double Cap = 0.7;           // hard limit on output, full scale = 1
    public double MinLevelDb = -68;    // don't act on anything quieter than this (dBFS, 34-39 Hz)
    public double OpenDb = 4, CloseDb = 2; // predicted benefit needed to start / keep playing
    public bool Guard = true;
    // Going silent now and then to see whether the hum is real is not needed: with no hum our own sound shrinks a little on every
    // round and fades away by itself, even when the speaker is dead. Kept for comparison.
    public bool Probe = false;
    public double Rise = 4;            // power rise over the speaker-off level that makes us stop and look (4 = 6 dB)
    public double Drop = 0.25;         // power drop after muting that proves it was us
}

/// <summary>Runs at 2 kHz, one sample in, one sample out. No audio device code in here.</summary>
public sealed class Canceller
{
    public const int Fs = 2000, Tick = 4, TicksPerUpdate = 10;

    readonly Settings s;
    readonly float[] path;             // measured speaker-to-mic response, reversed
    readonly Complex[] pathBb;         // same, in baseband, one value per tick, includes the output ramp
    readonly Complex[] lp; readonly double[] g, gT, wide, wideT;
    readonly float[] uHist; int uPos;  // our own output, doubled buffer
    readonly Ring dem = new(2048), x = new(1024), rf = new(1024), micDem = new(2048);
    readonly Complex[] w, wNext, v, vw;
    readonly Complex[,] R; readonly Complex[] p;
    long n; int tick;
    Complex uPrev, uNow;
    double yAvg, ownP, ownW, tripOwnP, tripOwnW;
    double gain, jOn = 1e-20, jOff = 1e-20, micP, humP, refP;
    readonly double[] mon;   // wider watch, about 22-51 Hz
    double micW, humW, refW, tripP, tripW, fastP, fastW, hold, badFor, sinceFault = 1e9;
    readonly Complex[,] side; readonly Complex[][] sideBand; readonly double[] sideP = new double[2], sideRef = new double[2], sideTrip = new double[2]; double howlFor, quietFor; bool howlCheck;
    double playFor, closedFor = 1e9, sinceProof = 1e9, probe, probeHum;
    bool open, wasEnabled = true;

    public int Trips { get; private set; }
    public int Faults { get; private set; }
    /// <summary>Times we went quiet to check and the hum was not there: the speaker is not reaching the mic.</summary>
    public int Unheard { get; private set; }
    /// <summary>Times a tone next to the hum's band grew while we played and vanished when we stopped: we were reacting to ourselves.</summary>
    public int Howls { get; private set; }
    // Three within half an hour is a real problem. Counted over a whole night it would only be a matter of time.
    readonly Queue<double> howlAt = new(), unheardAt = new();
    bool Often(Queue<double> q) { double now = n / (double)Fs; q.Enqueue(now); while (q.Peek() < now - 1800) q.Dequeue(); return q.Count >= 3; }
    public bool Lost { get; private set; }
    /// <summary>Times 20 s of playing did not make the mic any quieter, and going silent did not make it louder either.</summary>
    public int Useless { get; private set; }
    double worseFor; public bool FastCheck = true; double baseP, slowP, weakFor, askP; bool asking;
    /// <summary>The safety check decided we were making it louder. Stays off until recalibrated.</summary>
    public bool Stopped { get; private set; }
    public bool Playing => gain > 0.01;
    /// <summary>Off = fade out and stay silent, but keep listening and learning.</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>True when there is a hum worth cancelling, whether or not we are allowed to play.</summary>
    public bool Wants => open && !Stopped;
    /// <summary>The newest sample of the hum on its own, shifted down by the centre pitch.</summary>
    public Complex Clean { get; private set; }
    /// <summary>Extra sound to play with the next sample (the wake-up tone). It is subtracted from the mic like our own.</summary>
    public double Extra { get; set; }
    /// <summary>What the mic hears around 34-39 Hz, and the hum we think is there without us. dBFS rms.</summary>
    public double MicDb => 10 * Math.Log10(2 * fastP + 1e-20);
    /// <summary>How loud our own sound should be at the mic, the same way as MicDb.</summary>
    public double OwnDb => 10 * Math.Log10(2 * ownP + 1e-20);
    public double HumDb => 10 * Math.Log10(2 * humP + 1e-20);
    public double PredictedDb => 10 * Math.Log10(jOn / jOff);

    // A thump (someone moving, a door) is loud on both sides of the hum at once. Then: go back to what we knew a second or two ago,
    // learn nothing until it has passed, and keep playing.
    public bool RideBumps = true; public bool Bump => bumpFor > 0; public int Bumps { get; private set; }
    readonly double[] sideF = new double[2], sideN = new double[2]; double bumpFor, bumpAge, bumpRest, snapAge, bandP;
    sealed class Snap(int n) { public readonly Complex[,] R = new Complex[n, n]; public readonly Complex[] P = new Complex[n], W = new Complex[n]; public double On = 1e-20, Off = 1e-20; public bool Used; }
    Snap older, newer;
    void Save(Snap z) { Array.Copy(R, z.R, R.Length); p.CopyTo(z.P, 0); w.CopyTo(z.W, 0); z.On = jOn; z.Off = jOff; z.Used = true; }
    void Restore(Snap z) { if (!z.Used) return; Array.Copy(z.R, R, R.Length); z.P.CopyTo(p, 0); z.W.CopyTo(w, 0); jOn = z.On; jOff = z.Off; }

    bool InBump(double dt)
    {
        bool up = true; bandP += (Dsp.Abs2(dem.Fir(g)) - bandP) * dt / 0.15;
        for (int i = 0; i < 2; i++)
        {
            double now = Dsp.Abs2(dem.Fir(sideBand[i])); sideF[i] += (now - sideF[i]) * dt / 0.15;
            up &= sideN[i] > 0 && sideF[i] > 5 * sideN[i] + 2e-9 && sideF[i] > 0.03 * bandP;      // a bump is spread out. If nearly all of it is in the hum's band, it is the hum starting
        }
        bumpRest -= dt;
        if (up && bumpFor <= 0 && bumpRest <= 0) { Bumps++; bumpAge = 0; Restore(older); older.Used = newer.Used = false; snapAge = 0; bumpFor = 1.5; }
        else if (up && bumpFor > 0) bumpFor = 1.5;                           // 1.5 s after the last of it, the filters are clean again
        if (bumpFor > 0)
        {
            bumpFor -= dt; bumpAge += dt;
            if (bumpAge > 20) { bumpFor = 0; bumpRest = 10; sideF.CopyTo(sideN, 0); }   // this is no thump, get used to it
            if (bumpFor <= 0) { refP = Math.Max(refP, micP); refW = Math.Max(refW, micW); }
            return true;
        }
        for (int i = 0; i < 2; i++) sideN[i] = sideN[i] == 0 ? (tick > 1000 ? sideF[i] : 0) : sideN[i] + (sideF[i] - sideN[i]) * dt / (sideF[i] > sideN[i] ? 10 : 2);
        if ((snapAge += dt) > 1.5) { snapAge = 0; (older, newer) = (newer, older); Save(newer); }
        return false;
    }

    /// <summary>Keep listening but learn nothing, for while a test tone is in the air.</summary>
    public bool Freeze { get; set; }
    public double QuietestDb;

    /// <summary>Our own sound may start at Floor (output amplitude, barely audible) and grow by at most this many dB a second. Getting quieter is never held back.</summary>
    public double MaxRise = 1000, Floor = 1;

    // What we play belongs within a few Hz of the hum. If a good part of it is anywhere else we are feeding back or echoing a bump: be silent at once.
    readonly Ring sent = new(256); readonly double[] near = Dsp.LowPass(81, 5.5, Fs / (double)Tick); double strayP, sentP, strayFor, lastStray = 1e9; bool forgiven;
    public int Strays { get; private set; } public int Forgiven { get; private set; } public bool Forgive = true;
    void WatchOutput()
    {
        sent.Push(uNow); double dt = Tick / (double)Fs, a = dt / 0.1;
        var good = sent.Fir(near); sentP += a * (Dsp.Abs2(good) - sentP); strayP += a * (Dsp.Abs2(sent[40] - good) - strayP);
        lastStray += dt; if (hold <= 0) forgiven = false;
        strayFor = strayP > 0.12 * sentP + 0.25 * Floor * Floor ?     // below the level we start at, the echo of a footstep looks like the wrong pitch but nobody can hear it
            strayFor + dt : 0;
        if (strayFor < 0.1 || hold > 0 || gain <= 0) return;
        strayFor = 0; gain = 0; hold = 3; badFor = howlFor = 0; howlCheck = false; tripP = tripW = 0; Strays++;
        if (bumpFor > 0) return;                                                    // just the echo of a bump
        // A bump is echoed a moment before the bump detector sees it. A real squeal comes straight back, a bump does not.
        bool again = lastStray < 10; lastStray = 0;
        if (Forgive && !again && older.Used) { Restore(older); hold = 0.6; learnRest = Math.Max(learnRest, 0.6); loud *= 0.5; forgiven = true; Forgiven++; return; }
        Array.Clear(R); Array.Clear(p); Array.Clear(w); jOn = jOff = 1e-20; open = false; older.Used = newer.Used = false;
        if (strayP > 0.5 * sentP) { Howls++; if (Often(howlAt)) Stopped = true; }                   // mostly the wrong pitch: a real squeal
    }
    double loud, steady, reach = 1;      // steady: the hum's power, allowed to grow only slowly. reach: how strongly the speaker arrives at the mic
    Complex Soften(Complex y)
    {
        double m = y.Magnitude, top = loud * (bumpFor > 0 && !Riding ? 1 : Math.Pow(10, MaxRise / 20 * Tick / Fs));
        if (MaxRise < 100) top = Math.Min(top, s.Headroom * Math.Sqrt(2 * steady) / reach);      // cancelling never needs to be much louder than the hum
        top = Math.Max(Floor / 2, top);
        if (m > top) { y *= top / m; m = top; }
        if (!forgiven) loud = Math.Max(m, loud * (1 - Tick / (double)Fs / (gain > 0.01 ? 6 : 0.3)));     // remembers the last few seconds, so two tones beating are not squashed; after a pause it starts softly again
        return y;
    }

    /// <summary>The speaker turned out to reach the mic k times what we thought (strength and timing, exact at 36 Hz).</summary>
    public void Adjust(Complex k)
    {
        int late = (int)Math.Round(Fs / (4 * s.Tone)); double th = 2 * Math.PI * s.Tone * late / Fs, b = -k.Imaginary / Math.Sin(th), a = k.Real - b * Math.Cos(th);
        int L = path.Length;
        for (int i = 0; i < L; i++) path[i] = (float)(a * path[i] + (i + late < L ? b * path[i + late] : 0));     // stored newest first at the end, so i + late is 14 samples earlier
        FillPathBb(); sinceProof = closedFor = 0;                    // it was just heard, no need to check that again
        older.Used = newer.Used = false;
        for (int i = 0; i < w.Length; i++) { w[i] /= k; p[i] *= Complex.Conjugate(k); for (int j = 0; j <= i; j++) R[i, j] *= Dsp.Abs2(k); }
    }

    /// <summary>The same while we are playing. The hum we think is there was worked out with the old strength, so what we remember of it is worked out again.</summary>
    public void AdjustPlaying(Complex k)
    {
        Adjust(k); double q = Dsp.Abs2(k);
        for (int i = 0; i < 2048; i++) dem[i] = micDem[i] - k * (micDem[i] - dem[i]);
        for (int i = 0; i < 1024; i++) { x[i] *= k; rf[i] *= k * k; }
        for (int i = 0; i < w.Length; i++) { p[i] *= q; for (int j = 0; j <= i; j++) R[i, j] *= q; }      // Adjust did the part for the path, this is the part for the hum
        jOn *= q; jOff *= q; spoilJ = spoilNext = (jOn, jOff); humP *= q; humW *= q; ownP *= q; ownW *= q; steady *= q; size2 *= q; miss2 *= q; bandP *= q;
        for (int i = 0; i < AN; i++) { aP[i] *= q; for (int j = 0; j <= i; j++) aR[i, j] *= q; }
    }
    public bool Full => gain > 0.99;

    void FillPathBb()
    {
        int L = path.Length; double om = 2 * Math.PI * s.Center / Fs;
        Complex at36 = 0; for (int i = 0; i < L; i++) at36 += path[L - 1 - i] * Complex.FromPolarCoordinates(1, -2 * Math.PI * s.Tone * i / Fs);
        reach = at36.Magnitude + 1e-9;
        for (int k = 0; k < pathBb.Length; k++)
        {
            pathBb[k] = 0;
            for (int i = Math.Max(0, Tick * k - 2 * Tick + 1); i < Math.Min(L, Tick * k); i++)
                pathBb[k] += path[L - 1 - i] * (1 - Math.Abs(i + Tick - Tick * k) / (double)Tick) * Complex.FromPolarCoordinates(1, -om * i);
        }
    }

    public Canceller(float[] measuredPath, Settings settings)
    {
        s = settings; mon = Dsp.LowPass(s.WatchLen, s.Watch, Fs); tick = s.Phase; QuietestDb = s.MinLevelDb;
        int L = (measuredPath.Length + 7) / 8 * 8;
        path = new float[L];
        for (int i = 0; i < measuredPath.Length; i++) path[L - 1 - i] = measuredPath[i];
        uHist = new float[2 * L];
        pathBb = new Complex[measuredPath.Length / Tick + 3]; FillPathBb();
        lp = Dsp.Sharp(s.InputLen, s.InputDelay, 3, s.InputEdge, Fs);
        g = Dsp.LowPass(801, s.TrainCut, Fs); gT = Thin(g);
        wide = Dsp.LowPass(801, s.Wide, Fs); wideT = Thin(wide);
        w = new Complex[s.Taps]; wNext = new Complex[s.Taps]; v = new Complex[s.Taps]; vw = new Complex[s.Taps];
        side = new Complex[s.Taps, s.Taps];
        var narrow = Dsp.LowPass(801, 1.8, Fs);                // 30.2-33.8 and 40.2-43.8 Hz
        sideBand = [.. new[] { s.Center - 4.75, s.Center + 5.25 }.Select(f => narrow.Select((h, i) => Complex.FromPolarCoordinates(h, 2 * Math.PI * (f - s.Center) * i / Fs)).ToArray())];
        double[] fs = [.. Enumerable.Range(0, 24).Select(i => s.Center - 8.75 + i * 0.25), .. Enumerable.Range(0, 24).Select(i => s.Center + 3.25 + i * 0.25)];
        for (int i = 0; i < s.Taps; i++) for (int j = 0; j <= i; j++) foreach (var f in fs)
            side[i, j] += Complex.FromPolarCoordinates(1.0 / fs.Length, 2 * Math.PI * (f - s.Center) * (i - j) * TicksPerUpdate * Tick / Fs);
        older = new(s.Taps); newer = new(s.Taps);
        R = new Complex[s.Taps, s.Taps]; p = new Complex[s.Taps];
    }

    static double[] Thin(double[] h)
    {
        var t = new double[(h.Length - 1) / Tick + 1]; double sum = 0;
        for (int i = 0; i < t.Length; i++) sum += t[i] = h[i * Tick];
        for (int i = 0; i < t.Length; i++) t[i] /= sum;
        return t;
    }

    public float Process(float mic) { float u = Next(mic); Sent(u); return u; }
    /// <summary>What really went out, together with other cancellers' sound.</summary>
    public void Sent(float u) { int L = path.Length; uHist[uPos] = u; uHist[uPos + L] = u; uPos = (uPos + 1) % L; }   // newest sample sits at the end of the window
    public float Next(float mic)
    {
        int L = path.Length;
        // the hum on its own: what the mic hears minus what we know we added
        float own = Dsp.Dot(path, uHist.AsSpan(uPos, L));
        var rot = Complex.FromPolarCoordinates(1, -2 * Math.PI * (s.Center / Fs * n % 1.0));
        Clean = (mic - own) * rot; dem.Push(Clean);
        micDem.Push(mic * rot);

        int ph = (int)(n % Tick);
        if (ph == 0) OnTick();
        n++;
        // glide from the last value to the new one over one tick
        var bb = uPrev + (uNow - uPrev) * ((ph + 1) / (double)Tick);
        var rot2 = Complex.FromPolarCoordinates(1, 2 * Math.PI * (s.Center / Fs * n % 1.0));
        double outp = 2 * (bb * rot2).Real + Extra;
        return (float)Math.Clamp(outp, -s.Cap, s.Cap);
    }

    // While something else is louder than the hum, what we react to is not the mic but the hum carried on: a predictor, 20 ms ahead,
    // that is fed with its own predictions. The hum wavers, so it is about half right after 1-2 s. After that it fades, and never makes things much louder.
    public bool UseWheel = true; public bool Riding { get; private set; } public int Rides { get; private set; } public double RideTime { get; private set; }
    public double OddLevel = 1.0; const int AN = 30; readonly Complex[,] aR = new Complex[AN, AN], none = new Complex[AN, AN]; readonly Complex[] aP = new Complex[AN], ahead = new Complex[AN], av = new Complex[AN];
    (double On, double Off) spoilJ, spoilNext; double spoilAge; bool spoiled; bool InTheWay => bumpFor > 0 || Riding || learnRest > 0;
    double size2, miss2, rideFor, rideRest, calm, learnRest, rawP, modP; int learned;
    Complex Ahead(int newest) { Complex y = 0; for (int k = 0; k < AN; k++) y += ahead[k] * x[newest + (k + 1) * TicksPerUpdate - 1]; return y; }
    void LearnAhead()       // 50 times a second, right after x[0] was added
    {
        if (Riding || learnRest > 0) return;
        for (int k = 0; k < AN; k++) av[k] = x[(k + 1) * TicksPerUpdate];
        for (int i = 0; i < AN; i++) { var c = Complex.Conjugate(av[i]); aP[i] = aP[i] * 0.998 + c * x[0]; for (int j = 0; j <= i; j++) aR[i, j] = aR[i, j] * 0.998 + c * av[j]; }
        if (++learned % 10 == 0) Dsp.Solve(aR, aP, 0.01, ahead, none, 0);
    }
    Complex Steady(Complex raw)
    {
        const double dt = Tick / (double)Fs; rideRest -= dt; learnRest -= dt; var m = Ahead(0); double e2 = Dsp.Abs2(raw - m);
        if (!Riding)
        {
            bool usable = learned > 250 && miss2 < 0.1 * size2;
            if (UseWheel && usable && rideRest <= 0 && e2 > OddLevel * size2)
            {
                Riding = true; Rides++; rideFor = calm = 0; rawP = modP = size2;
                for (int i = 11; i >= 0; i--) x[i] = Ahead(i + 1);           // it began a moment before we noticed
                m = Ahead(0);
            }
            else { size2 += (Math.Min(Dsp.Abs2(raw), 4 * size2 + 1e-9) - size2) * dt / 2; miss2 += (Math.Min(e2, 0.5 * size2 + 1e-12) - miss2) * dt / 2; return raw; }
        }
        rawP += (Dsp.Abs2(raw) - rawP) * dt / 0.4; modP += (Dsp.Abs2(m) - modP) * dt / 0.4;
        bool odd = Dsp.Abs2(raw - m) > 1.2 * size2; rideFor += dt; RideTime += dt; calm = odd ? 0 : calm + dt; learnRest = 0.6;
        bool gone = rideFor > 0.4 && rawP < 0.3 * modP, change = rideFor > 0.6 && bumpFor <= 0;       // the hum stopped, or it is the hum itself that changed
        if (calm > 0.25 || gone || change || rideFor > 25) { Riding = false; rideRest = calm > 0.25 ? 0 : 1; }
        return m;
    }
    public string Trace => $"gain {gain:F2} open {open} hold {hold:F1} probe {probe:F1} bump {bumpFor:F1} ride {Riding} size {10 * Math.Log10(2 * size2 + 1e-20):F0} miss {10 * Math.Log10(miss2 / (size2 + 1e-20) + 1e-9):F0} gainwanted {PredictedDb:F1} level {10 * Math.Log10(2 * jOff + 1e-20):F0} loud {loud * 1e3:F1} steady {10 * Math.Log10(2 * steady + 1e-20):F0} trips {Trips}/{Faults}/{Howls}/{Strays}/{Unheard} on {Enabled}";

    void OnTick()
    {
        x.Push(Steady(dem.Fir(lp)));
        if (tick % TicksPerUpdate == 0) LearnAhead();
        rf.Push(x.Fir(pathBb));
        if (++tick % TicksPerUpdate == 0) Learn();

        double step = 1.0 / (Fs / Tick) / 0.5;             // half a second to fade in
        gain = open && hold <= 0 && probe <= 0 && !Stopped && Enabled ? Math.Min(1, gain + step) : Math.Max(0, gain - 5 * step);
        Complex y = 0;
        for (int k = 0; k < w.Length; k++) y += w[k] * x[k * TicksPerUpdate];
        double a = y.Magnitude, lim = Math.Min(s.Cap / 2, 2 * yAvg + 1e-4);   // a bang must not be echoed
        if (a > lim) { y *= lim / a; a = lim; }
        if (bumpFor <= 0) yAvg += (a - yAvg) / (Fs / Tick * 1.0);
        uPrev = uNow; uNow = Soften(y * gain); WatchOutput();
    }

    void Learn()
    {
        const double dt = 0.02;
        if (Freeze) { badFor = playFor = howlFor = 0; return; }
        Complex d = dem.Fir(g), m = micDem.Fir(g);
        for (int k = 0; k < v.Length; k++) v[k] = rf.Fir(gT, k * TicksPerUpdate);
        Complex e = d; for (int k = 0; k < v.Length; k++) e += w[k] * v[k];
        double a = dt / 2.0;
        // the level beside the hum's band, and what it was while we were silent
        quietFor = gain < 0.01 ? Math.Max(0, quietFor) + dt : -1;
        for (int i = 0; i < 2; i++)
        {
            sideP[i] += dt * (Dsp.Abs2(micDem.Fir(sideBand[i])) - sideP[i]);
            if (quietFor > 2.5) sideRef[i] = sideRef[i] == 0 ? sideP[i] : sideRef[i] + (sideP[i] - sideRef[i]) * dt / (sideP[i] > sideRef[i] ? 8 : 1);   // a bump must not raise it for long
        }
        if (InTheWay) { spoiled = true; if (spoilJ.On > 0) (jOn, jOff) = (spoilJ.On, spoilJ.Off); }      // a bump says nothing about how well we cancel the hum: keep the opinion from before it
        else
        {
            spoiled = false; jOff += a * (Dsp.Abs2(d) - jOff); jOn += a * (Dsp.Abs2(e) - jOn);
            if ((spoilAge += dt) > 0.5) { spoilAge = 0; spoilJ = spoilNext; spoilNext = (jOn, jOff); }      // half a second to a second old, from before the bump got through the filters
        }
        double b = dt / 1.0;
        micP += b * (Dsp.Abs2(m) - micP); humP += b * (Dsp.Abs2(d) - humP);

        double mw = Dsp.Abs2(micDem.Fir(mon)), c = dt / 0.3;
        micW += b * (mw - micW); humW += b * (Dsp.Abs2(dem.Fir(mon)) - humW);
        ownP += b * (Dsp.Abs2(m - d) - ownP); ownW += b * (Dsp.Abs2(micDem.Fir(mon) - dem.Fir(mon)) - ownW);
        fastP += c * (Dsp.Abs2(m) - fastP); fastW += c * (mw - fastW);
        if (RideBumps && InBump(dt)) { badFor = howlFor = playFor = 0; if (hold > 0) hold = Math.Max(hold - dt, 0.02); return; }

        double heard = gain < 0.01 ? micP : humP;
        steady = heard < steady || gain < 0.01 ? steady + (heard - steady) * dt / 1.5 : Math.Min(heard, steady * Math.Pow(10, 0.1 * dt));

        if (learnRest > 0) return;
        Accumulate(d, v, 1, s.Forget);
        if (s.WideWeight > 0)
        {
            for (int k = 0; k < vw.Length; k++) vw[k] = rf.Fir(wideT, k * TicksPerUpdate);
            Accumulate(dem.Fir(wide), vw, s.WideWeight, 1);
        }
        if (tick % (TicksPerUpdate * 5) == 0) Dsp.Solve(R, p, s.Load, w, side, s.SideLoad);   // 10 times a second

        double level = 10 * Math.Log10(2 * jOff + 1e-30), benefit = -PredictedDb;
        bool was = open;
        open = open ? benefit > s.CloseDb && level > QuietestDb - 3 : benefit > s.OpenDb && level > QuietestDb;
        if ((open && !was) || (Enabled && !wasEnabled)) { refP = micP; refW = micW; }
        wasEnabled = Enabled;

        // If the speaker is silent, subtracting "our" sound invents a hum that is not there, and that feeds itself.
        // With Probe on: shortly after starting, and every 15 minutes, go quiet for a moment and see whether the hum is real.
        sinceProof += dt;
        closedFor = open ? 0 : closedFor + dt; if (closedFor > 10) sinceProof = 1e9;       // after a short interruption there is no need to ask again
        if (!open) playFor = 0;
        if (probe > 0)
        {
            probe -= dt;
            if (probe > 0) return;
            if (asking)
            {
                asking = false; if (micP < 1.4 * askP) { Useless++; hold = 1; }
                baseP = refP = micP; refW = micW; playFor = weakFor = 0; return;
            }
            if (micP < 0.25 * probeHum)
            {
                Unheard++; Lost = Often(unheardAt); hold = 5; open = false;
                Array.Clear(R); Array.Clear(p); Array.Clear(w); jOn = jOff = 1e-20;
                tripP = tripW = 0;
            }
            else sinceProof = 0;
            refP = micP; refW = micW; playFor = 0;
            return;
        }
        playFor = gain > 0.9 ? playFor + dt : 0;
        if (gain < 0.01) { baseP += (micP - baseP) * dt / 2; slowP = micP; weakFor = 0; }
        else { slowP += (micP - slowP) * dt / 3; weakFor = slowP > 0.63 * baseP ? weakFor + dt : 0; }
        // Faster when we play strongly enough to matter and it is no quieter than before we started: 5 s. Then the same check: does it get quieter without us?
        worseFor = FastCheck && gain > 0.9 && micP > baseP && ownP > 0.1 * micP ? worseFor + dt : 0;
        if (worseFor > 5) { worseFor = 0; weakFor = 21; playFor = Math.Max(playFor, 6); }
        if (weakFor > 20 && playFor > 5) { asking = true; askP = micP; probe = 2.5; badFor = 0; return; }
        if (s.Probe && playFor > 5 && sinceProof > 900) { probe = 2.5; probeHum = humP; badFor = 0; return; }

        sinceFault += dt;
        if (hold <= 0 && s.Guard && !Stopped && gain > 0.9 && quietFor < 0 && sideRef[0] > 0 && (sideP[0] > 4 * sideRef[0] + 1e-8 || sideP[1] > 4 * sideRef[1] + 1e-8)) howlFor += dt; else howlFor = 0;
        // Noise beside the hum is only ours if it is also in what we send out. Otherwise it is footsteps: carry on. (WatchOutput looks at every tick as well.)
        if (howlFor > 1.5 && strayP < 0.05 * sentP + 0.1 * Floor * Floor) howlFor = 0;
        if (howlFor > 1.5) { hold = 3; howlFor = badFor = 0; howlCheck = true; sideP.CopyTo(sideTrip, 0); tripP = tripW = 0; return; }
        if (hold > 0)
        {
            hold -= dt;
            if (hold > 0) return;
            if (howlCheck)
            {
                howlCheck = false;
                bool us = false; for (int i = 0; i < 2; i++) { us |= sideTrip[i] > 4 * sideRef[i] + 1e-8 && sideP[i] < 0.25 * sideTrip[i]; sideRef[i] = Math.Max(sideP[i], 1e-10); }
                if (us)
                {
                    Array.Clear(R); Array.Clear(p); Array.Clear(w); jOn = jOff = 1e-20; open = false;
                    Howls++; if (Often(howlAt)) Stopped = true;
                }
                refP = micP; refW = micW;
                return;
            }
            // silent for 3 s: if the noise dropped when we stopped, it was us
            // (a bang also goes away, but then our own part was small)
            if ((micP < s.Drop * tripP && tripOwnP > 0.1 * tripP) || (micW < s.Drop * tripW && tripOwnW > 0.1 * tripW))
            {
                Faults++;
                if (sinceFault < 600) Stopped = true;
                sinceFault = 0;
            }
            refP = micP; refW = micW;
            return;
        }
        if (!s.Guard || Stopped || gain < 0.5) { badFor = 0; return; }
        // louder than the hum we think is there, or louder than with the speaker off
        bool fast = fastP > 2 * s.Rise * refP || fastW > 2 * s.Rise * refW;
        bool slow = micP > 1.25 * humP || micP > s.Rise * refP || micW > 1.6 * humW || micW > s.Rise * refW;
        badFor = fast ? badFor + 4 * dt : slow ? badFor + dt : 0;
        if (badFor > 1.0) { Trips++; hold = 3; badFor = 0; tripP = Math.Max(micP, fastP); tripW = Math.Max(micW, fastW); tripOwnP = ownP; tripOwnW = ownW; }
    }
    void Accumulate(Complex d, Complex[] r, double weight, double forget)
    {
        int N = r.Length;
        for (int i = 0; i < N; i++)
        {
            var c = Complex.Conjugate(r[i]) * weight;
            p[i] = p[i] * forget - c * d;
            for (int j = 0; j <= i; j++) R[i, j] = R[i, j] * forget + c * r[j];
        }
    }
}

/// <summary>History buffer: [0] is the newest value.</summary>
public sealed class Ring(int size)
{
    readonly Complex[] b = new Complex[size]; int pos;
    public void Push(Complex v) { pos = (pos + 1) & (b.Length - 1); b[pos] = v; }
    public Complex this[int back] { get => b[(pos - back) & (b.Length - 1)]; set => b[(pos - back) & (b.Length - 1)] = value; }
    public Complex Fir(double[] h, int offset = 0)
    {
        double re = 0, im = 0; int m = b.Length - 1;
        for (int i = 0; i < h.Length; i++) { ref var z = ref b[(pos - offset - i) & m]; re += h[i] * z.Real; im += h[i] * z.Imaginary; }
        return new(re, im);
    }
    public Complex Fir(Complex[] h)
    {
        Complex y = 0; int m = b.Length - 1;
        for (int i = 0; i < h.Length; i++) y += h[i] * b[(pos - i) & m];
        return y;
    }
}

public static class Dsp
{
    public static double Abs2(Complex z) => z.Real * z.Real + z.Imaginary * z.Imaginary;

    public static double[] LowPass(int len, double cut, double fs)
    {
        var h = new double[len]; double sum = 0, c = (len - 1) / 2.0;
        for (int i = 0; i < len; i++)
        {
            double t = i - c, a = 2 * cut / fs;
            double sinc = t == 0 ? a : Math.Sin(Math.PI * a * t) / (Math.PI * t);
            sum += h[i] = sinc * (0.54 - 0.46 * Math.Cos(2 * Math.PI * i / (len - 1)));
        }
        for (int i = 0; i < len; i++) h[i] /= sum;
        return h;
    }

    /// <summary>Best filter with about this delay that passes +-pass Hz and keeps out everything beyond +-edge Hz, most of all above it.</summary>
    public static Complex[] Sharp(int len, double delay, double pass, double edge, double fs)
    {
        var r = new Complex[len]; var q = new Complex[len]; double tau = delay * fs;
        for (double f = -fs / 2; f < fs / 2; f += 0.5)
        {
            bool inside = Math.Abs(f) <= pass; double weight = inside ? 30 : f > edge ? 30 : f < -edge ? 3 : 0; if (weight == 0) continue;
            for (int i = 0; i < len; i++) { r[i] += Complex.FromPolarCoordinates(weight, 2 * Math.PI * f * i / fs); if (inside) q[i] += Complex.FromPolarCoordinates(weight, 2 * Math.PI * f * (i - tau) / fs); }
        }
        var A = new Complex[len, len]; for (int i = 0; i < len; i++) for (int j = 0; j <= i; j++) A[i, j] = r[i - j];
        var h = new Complex[len]; Solve(A, q, 1e-7, h, new Complex[len, len], 0); return h;
    }

    public static float Dot(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        var sum = Vector<float>.Zero; int W = Vector<float>.Count, i = 0;
        for (; i <= a.Length - W; i += W) sum += new Vector<float>(a[i..]) * new Vector<float>(b[i..]);
        float r = Vector.Sum(sum);
        for (; i < a.Length; i++) r += a[i] * b[i];
        return r;
    }

    [ThreadStatic] static Complex[,]? workL;
    [ThreadStatic] static Complex[]? workY;

    /// <summary>Solves (R + load) w = p for a Hermitian R given by its lower half.</summary>
    public static void Solve(Complex[,] R, Complex[] p, double load, Complex[] w, Complex[,] side, double sideLoad)
    {
        int N = p.Length; double tr = 0;
        for (int i = 0; i < N; i++) tr += R[i, i].Real;
        double add = load * tr / N + 1e-30, sl = sideLoad * tr / N;
        if (workL == null || workL.GetLength(0) != N) { workL = new Complex[N, N]; workY = new Complex[N]; }
        var L = workL;
        for (int j = 0; j < N; j++)
        {
            double dd = R[j, j].Real + add + sl * side[j, j].Real;
            for (int k = 0; k < j; k++) dd -= Abs2(L[j, k]);
            if (!(dd > 0)) return;                          // keep the old weights
            double q = Math.Sqrt(dd); L[j, j] = q;
            for (int i = j + 1; i < N; i++)
            {
                var t = R[i, j] + sl * side[i, j];
                for (int k = 0; k < j; k++) t -= L[i, k] * Complex.Conjugate(L[j, k]);
                L[i, j] = t / q;
            }
        }
        var y = workY!;
        for (int i = 0; i < N; i++) { var t = p[i]; for (int k = 0; k < i; k++) t -= L[i, k] * y[k]; y[i] = t / L[i, i].Real; }
        for (int i = N - 1; i >= 0; i--) { var t = y[i]; for (int k = i + 1; k < N; k++) t -= Complex.Conjugate(L[k, i]) * w[k]; w[i] = t / L[i, i].Real; }
    }
}
