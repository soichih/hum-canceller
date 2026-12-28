using System.Numerics;

namespace Hum;

public sealed class Settings
{
    public double Center = 36.75;      // Hz, middle of the band we work in
    public int Taps = 30;              // predictor memory, 20 ms per tap
    public double Forget = 0.997;      // per update, 50 updates a second
    public double InputCut = 9;        // Hz, width of the fast input filter
    public int InputLen = 121;         // samples at 2 kHz (121 = 30 ms delay)
    public double TrainCut = 2.5;      // Hz, width of the band we try to make quiet
    public double WideWeight = 0.05;    // how much the rest of the band counts while learning
    public double Load = 3e-2;         // keeps the solution small and stable
    public double SideLoad = 0.3;      // how strongly output outside 34-39.5 Hz is discouraged
    public double Cap = 0.7;           // hard limit on output, full scale = 1
    public double MinLevelDb = -68;    // don't act on anything quieter than this (dBFS, 34-39 Hz)
    public double OpenDb = 4, CloseDb = 2; // predicted benefit needed to start / keep playing
    public bool Guard = true;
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
    readonly double[] lp, g, gT, wide, wideT;
    readonly float[] uHist; int uPos;  // our own output, doubled buffer
    readonly Ring dem = new(2048), x = new(1024), rf = new(1024), micDem = new(2048);
    readonly Complex[] w, wNext, v, vw;
    readonly Complex[,] R; readonly Complex[] p;
    long n; int tick;
    Complex uPrev, uNow;
    double yAvg, ownP, ownW, tripOwnP, tripOwnW;
    double gain, jOn = 1e-20, jOff = 1e-20, micP, humP, refP;
    readonly double[] mon = Dsp.LowPass(401, 14, Fs);   // wider watch, about 22-51 Hz
    double micW, humW, refW, tripP, tripW, fastP, fastW, hold, badFor, sinceFault = 1e9;
    readonly Complex[,] side; readonly Complex[][] sideBand; readonly double[] sideP = new double[2], sideRef = new double[2], sideTrip = new double[2]; double howlFor, quietFor; bool howlCheck;
    double playFor, sinceProof = 1e9, probe, probeHum;
    bool open, wasEnabled = true;

    public int Trips { get; private set; }
    public int Faults { get; private set; }
    /// <summary>Times we went quiet to check and the hum was not there: the speaker is not reaching the mic.</summary>
    public int Unheard { get; private set; }
    /// <summary>Times a tone next to the hum's band grew while we played and vanished when we stopped: we were reacting to ourselves.</summary>
    public int Howls { get; private set; }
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
    public double HumDb => 10 * Math.Log10(2 * humP + 1e-20);
    public double PredictedDb => 10 * Math.Log10(jOn / jOff);

    // A thump (someone moving, a door) is loud on both sides of the hum at once. Then: go back to what we knew a second or two ago,
    // learn nothing until it has passed, and keep playing.
    public bool RideBumps = true; public bool Bump => bumpFor > 0; public int Bumps { get; private set; }
    readonly double[] sideF = new double[2], sideN = new double[2]; double bumpFor, bumpAge, bumpRest, snapAge;
    sealed class Snap(int n) { public readonly Complex[,] R = new Complex[n, n]; public readonly Complex[] P = new Complex[n], W = new Complex[n]; public double On = 1e-20, Off = 1e-20; public bool Used; }
    Snap older, newer;
    void Save(Snap z) { Array.Copy(R, z.R, R.Length); p.CopyTo(z.P, 0); w.CopyTo(z.W, 0); z.On = jOn; z.Off = jOff; z.Used = true; }
    void Restore(Snap z) { if (!z.Used) return; Array.Copy(z.R, R, R.Length); z.P.CopyTo(p, 0); z.W.CopyTo(w, 0); jOn = z.On; jOff = z.Off; }

    bool InBump(double dt)
    {
        bool up = true;
        for (int i = 0; i < 2; i++)
        {
            double now = Dsp.Abs2(dem.Fir(sideBand[i])); sideF[i] += (now - sideF[i]) * dt / 0.15;
            up &= sideN[i] > 0 && sideF[i] > 5 * sideN[i] + 2e-9;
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

    /// <summary>The speaker turned out to reach the mic k times what we thought (strength and timing, exact at 36 Hz).</summary>
    public void Adjust(Complex k)
    {
        const int late = 14; double th = 2 * Math.PI * 36 * late / Fs, b = -k.Imaginary / Math.Sin(th), a = k.Real - b * Math.Cos(th);
        int L = path.Length;
        for (int i = 0; i < L; i++) path[i] = (float)(a * path[i] + (i + late < L ? b * path[i + late] : 0));     // stored newest first at the end, so i + late is 14 samples earlier
        FillPathBb();
        older.Used = newer.Used = false;
        for (int i = 0; i < w.Length; i++) { w[i] /= k; p[i] *= Complex.Conjugate(k); for (int j = 0; j <= i; j++) R[i, j] *= Dsp.Abs2(k); }
    }

    void FillPathBb()
    {
        int L = path.Length; double om = 2 * Math.PI * s.Center / Fs;
        for (int k = 0; k < pathBb.Length; k++)
        {
            pathBb[k] = 0;
            for (int i = Math.Max(0, Tick * k - 2 * Tick + 1); i < Math.Min(L, Tick * k); i++)
                pathBb[k] += path[L - 1 - i] * (1 - Math.Abs(i + Tick - Tick * k) / (double)Tick) * Complex.FromPolarCoordinates(1, -om * i);
        }
    }

    public Canceller(float[] measuredPath, Settings settings)
    {
        s = settings; QuietestDb = s.MinLevelDb;
        int L = (measuredPath.Length + 7) / 8 * 8;
        path = new float[L];
        for (int i = 0; i < measuredPath.Length; i++) path[L - 1 - i] = measuredPath[i];
        uHist = new float[2 * L];
        pathBb = new Complex[measuredPath.Length / Tick + 3]; FillPathBb();
        lp = Dsp.LowPass(s.InputLen, s.InputCut, Fs);
        g = Dsp.LowPass(801, s.TrainCut, Fs); gT = Thin(g);
        wide = Dsp.LowPass(801, 9, Fs); wideT = Thin(wide);
        w = new Complex[s.Taps]; wNext = new Complex[s.Taps]; v = new Complex[s.Taps]; vw = new Complex[s.Taps];
        side = new Complex[s.Taps, s.Taps];
        var narrow = Dsp.LowPass(801, 1.8, Fs);                // 30.2-33.8 and 40.2-43.8 Hz
        sideBand = [.. new[] { 32.0, 42.0 }.Select(f => narrow.Select((h, i) => Complex.FromPolarCoordinates(h, 2 * Math.PI * (f - s.Center) * i / Fs)).ToArray())];
        double[] fs = [.. Enumerable.Range(0, 24).Select(i => 28 + i * 0.25), .. Enumerable.Range(0, 24).Select(i => 40 + i * 0.25)];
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

    public float Process(float mic)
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
        float u = (float)Math.Clamp(outp, -s.Cap, s.Cap);
        // newest sample sits at the end of the window
        uHist[uPos] = u; uHist[uPos + L] = u; uPos = (uPos + 1) % L;
        return u;
    }

    void OnTick()
    {
        x.Push(dem.Fir(lp));
        rf.Push(x.Fir(pathBb));
        if (++tick % TicksPerUpdate == 0) Learn();

        double step = 1.0 / (Fs / Tick) / 0.5;             // half a second to fade in
        gain = open && hold <= 0 && probe <= 0 && !Stopped && Enabled ? Math.Min(1, gain + step) : Math.Max(0, gain - 5 * step);
        Complex y = 0;
        for (int k = 0; k < w.Length; k++) y += w[k] * x[k * TicksPerUpdate];
        double a = y.Magnitude, lim = Math.Min(s.Cap / 2, 2 * yAvg + 1e-4);   // a bang must not be echoed
        if (a > lim) { y *= lim / a; a = lim; }
        if (bumpFor <= 0) yAvg += (a - yAvg) / (Fs / Tick * 1.0);
        uPrev = uNow; uNow = y * gain;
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
        jOff += a * (Dsp.Abs2(d) - jOff); jOn += a * (Dsp.Abs2(e) - jOn);
        double b = dt / 1.0;
        micP += b * (Dsp.Abs2(m) - micP); humP += b * (Dsp.Abs2(d) - humP);

        double mw = Dsp.Abs2(micDem.Fir(mon)), c = dt / 0.3;
        micW += b * (mw - micW); humW += b * (Dsp.Abs2(dem.Fir(mon)) - humW);
        ownP += b * (Dsp.Abs2(m - d) - ownP); ownW += b * (Dsp.Abs2(micDem.Fir(mon) - dem.Fir(mon)) - ownW);
        fastP += c * (Dsp.Abs2(m) - fastP); fastW += c * (mw - fastW);
        if (RideBumps && InBump(dt)) { badFor = howlFor = playFor = 0; if (hold > 0) hold = Math.Max(hold - dt, 0.02); return; }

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
        // So shortly after starting, and every 5 minutes, go quiet for a moment and see whether the hum is real.
        sinceProof += dt;
        if (!open) { sinceProof = 1e9; playFor = 0; }
        if (probe > 0)
        {
            probe -= dt;
            if (probe > 0) return;
            if (micP < 0.25 * probeHum)
            {
                Unheard++; hold = 5; open = false;
                Array.Clear(R); Array.Clear(p); Array.Clear(w); jOn = jOff = 1e-20;
                tripP = tripW = 0;
            }
            else sinceProof = 0;
            refP = micP; refW = micW; playFor = 0;
            return;
        }
        playFor = gain > 0.9 ? playFor + dt : 0;
        if (playFor > 5 && sinceProof > 300) { probe = 2.5; probeHum = humP; badFor = 0; return; }

        sinceFault += dt;
        if (hold <= 0 && s.Guard && !Stopped && gain > 0.9 && quietFor < 0 && sideRef[0] > 0 && (sideP[0] > 4 * sideRef[0] + 1e-8 || sideP[1] > 4 * sideRef[1] + 1e-8)) howlFor += dt; else howlFor = 0;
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
                    if (++Howls >= 3) Stopped = true;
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
    public Complex this[int back] => b[(pos - back) & (b.Length - 1)];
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
