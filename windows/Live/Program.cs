// The live hum canceller.
//   Live offline path.f32 room.f32 hum.f32 startSec seconds [limit]   everything below except the sound card, no sound
//   Live muted   path.f32 seconds                                     real mic, output held at zero
//   Live demo    path.f32 seconds limit room.f32 hum.f32 startSec       like play, but from a recording: no sound card, no sound
//   Live play    path.f32 seconds [limit]                             real mic, real sound
// Turns itself off regularly (15 s in every 60) to measure what it really achieves. Create a file called stop.txt to end it.
using System.Diagnostics;
using System.Numerics;
using System.Runtime;
using System.Runtime.InteropServices;
using Hum;
using NAudio.Wave;

/// <summary>What the user can change in settings.json, also while it runs.</summary>
sealed record Options(double WaitSeconds = 3, double QuietestHumDb = -67, double OnSeconds = 45, double OffSeconds = 15, double MaxRiseDbPerSecond = 4, double LoudestDb = -48)
{
    public const double MaxAtMicDb = -44;                       // never more than a little above the loudest hum we have seen (-51)
    static readonly System.Text.Json.JsonSerializerOptions Json = new() { ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true, PropertyNameCaseInsensitive = true };
    public static Options Read(string file)
    {
        var o = System.Text.Json.JsonSerializer.Deserialize<Options>(File.ReadAllText(file), Json) ?? new();
        return new(Math.Clamp(o.WaitSeconds, 2, 15), Math.Clamp(o.QuietestHumDb, -75, -50), Math.Clamp(o.OnSeconds, 10, 3600), Math.Clamp(o.OffSeconds, 0, 600), Math.Clamp(o.MaxRiseDbPerSecond, 1, 20), Math.Clamp(o.LoudestDb, -62, MaxAtMicDb));
    }
}

/// <summary>Quick test for the start of a hum: over the last few seconds, is nearly everything in one narrow pitch?</summary>
sealed class StartCheck
{
    const int Avg = 40, G = 79; readonly int W; readonly Complex[] z, t; readonly double half, need, quietest; long n; int pos, since; Complex acc;
    public bool Heard;
    public StartCheck(double center, Options o)
    {
        double sec = o.WaitSeconds; W = (int)(sec * 50); z = new Complex[W]; t = new Complex[G * W]; quietest = o.QuietestHumDb;
        half = Math.Max(0.25, 1.6 / sec); need = sec <= 3 ? 0.9 : sec <= 5 ? 0.9 - (sec - 3) * 0.05 : Math.Max(0.7, 0.8 - (sec - 5) * 0.02);
        for (int g = 0; g < G; g++) for (int i = 0; i < W; i++) t[g * W + i] = Complex.FromPolarCoordinates(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (W - 1)), -2 * Math.PI * (g * 0.05 - 2.45) * i * Avg / Canceller.Fs);
    }
    public void Push(Complex v)
    {
        acc += v; if (++n % Avg != 0) return;
        z[pos] = acc / Avg; acc = 0; pos = (pos + 1) % W;
        if (++since < 50 || n < W * Avg) return;
        since = 0; Span<double> p = stackalloc double[G]; double sum = 0, one = 0; int a = 0;
        for (int g = 0; g < G; g++) { Complex s = 0; for (int i = 0, q = pos; i < W; i++) { s += z[q] * t[g * W + i]; if (++q == W) q = 0; } p[g] = Dsp.Abs2(s); sum += p[g]; if (p[g] > p[a]) a = g; }
        for (int g = 0; g < G; g++) if (Math.Abs(g - a) * 0.05 <= half + 1e-9) one += p[g];
        Heard = one > need * sum && 10 * Math.Log10(2 * sum * 0.05 * W / 50.0 / (W * (double)W * 0.375) + 1e-20) > quietest;
    }
}

/// <summary>Is it the real hum? It puts most of its energy into one or two narrow pitches for 10 seconds on end; footsteps and rumble do not.</summary>
sealed class HumCheck(double center)
{
    const int W = 500, Avg = 40; const double Df = 0.05; readonly double F0 = center - 2.45; const int G = 79;
    readonly Complex[] z = new Complex[W]; readonly Complex[] t = Table(center); long n; int pos, since, run, miss; Complex acc;
    public bool On { get; private set; }
    public double Pitch, Share, LevelDb, QuietestDb = -67;
    public void Start() { if (!On) { On = true; miss = 0; } }
    static Complex[] Table(double c)
    {
        var t = new Complex[G * W];
        for (int g = 0; g < G; g++) for (int i = 0; i < W; i++) t[g * W + i] = Complex.FromPolarCoordinates(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (W - 1)), -2 * Math.PI * (g * Df - 2.45) * i * Avg / Canceller.Fs);
        return t;
    }
    public void Push(Complex v)
    {
        acc += v; if (++n % Avg != 0) return;
        z[pos] = acc / Avg; acc = 0; pos = (pos + 1) % W;
        if (++since < 50 || n < W * Avg) return;
        since = 0; Span<double> p = stackalloc double[G]; double sum = 0; int a = 0, b = -1;
        for (int g = 0; g < G; g++) { Complex s = 0; for (int i = 0, q = pos; i < W; i++) { s += z[q] * t[g * W + i]; if (++q == W) q = 0; } p[g] = Dsp.Abs2(s); sum += p[g]; if (p[g] > p[a]) a = g; }
        for (int g = 0; g < G; g++) if (Math.Abs(g - a) >= 8 && (b < 0 || p[g] > p[b])) b = g;
        double one = 0, two = 0; for (int g = 0; g < G; g++) if (Math.Abs(g - a) <= 5) one += p[g]; else if (Math.Abs(g - b) <= 5) two += p[g];
        one /= sum + 1e-30; two = one + two / (sum + 1e-30); LevelDb = 10 * Math.Log10(2 * sum * Df * 10 / (W * (double)W * 0.375) + 1e-20); Pitch = F0 + a * Df; Share = one;
        run = (one > 0.55 || two > 0.85) && LevelDb > QuietestDb ? run + 1 : 0;
        miss = one < 0.35 && two < 0.6 || LevelDb < QuietestDb - 4 ? miss + 1 : 0;
        if (!On && run >= 10) On = true; else if (On && miss >= 12) On = false;
    }
}

/// <summary>The last hour or so of mic and output, in a circle. The first few samples are repeated after the end, so a short stretch can always be read in one piece.</summary>
sealed class Tape
{
    public static readonly int Keep = 2000 * (int)Program.EnvNum("HUM_LOG", 3700); const int Extra = 4096;
    public readonly float[] Mic = new float[Keep + Extra], Out = new float[Keep + Extra];
    public long Logged;
    public void Log(float mic, float sound)
    {
        int i = (int)(Logged % Keep); Mic[i] = mic; Out[i] = sound; if (i < Extra) { Mic[Keep + i] = mic; Out[Keep + i] = sound; }
        Logged++;
    }
    public float[] Recorded(bool mic)
    {
        var a = mic ? Mic : Out; int n = (int)Math.Min(Logged, Keep), i = (int)(Logged % Keep);
        return Logged <= Keep ? a[..n] : [.. a.AsSpan(i, Keep - i), .. a.AsSpan(0, i)];
    }
}

/// <summary>48 kHz in and out around the 2 kHz cancellers. Adds 2 samples at 2 kHz (1 ms) of delay.
/// The main one works at 34-39 Hz. For every other steady hum between 28 and 100 Hz another one joins, up to three.</summary>
sealed class Engine
{
    const int D = 24, Fs = Canceller.Fs; readonly Tape tape = new(); readonly Band main; readonly float[] path; readonly double cap;
    readonly double[] a = new double[D], b = new double[D]; double sa, sb; int k; float from, to;
    public static double OutputFor(float[] path, double db) => Band.OutputFor(path, db, 36.75);
    public Engine(float[] path, Settings s) { this.path = path; cap = s.Cap; main = new(tape, path, s, 0, ""); notes = main.Notes; }
    /// <summary>Several hums at once add up. Each canceller keeps its own limit; this one is for the sum, so that it is not cut off.</summary>
    public double Total => Math.Min(0.5, cap * 1.7);
    readonly List<string> notes; Options? options; bool silent, compare = true, noMeasure, keepGoing = true;
    public Canceller Core => main.Core; public HumCheck Hum => main.Hum; public Band[] Others => others; public string State => main.State; public List<string> Notes => notes;
    public bool TooLoud => main.TooLoud || others.Any(z => z.TooLoud); public bool Hopeless => main.Hopeless; public int Waits => main.Waits; public int Quick => main.Quick; public int Wakes => main.Wakes;
    public bool Silent { get => silent; set { silent = value; main.Silent = value; foreach (var z in others) z.Silent = value; } }
    public bool Compare { set { compare = value; main.Compare = value; } } public bool NoMeasure { set { noMeasure = value; main.NoMeasure = value; } } public bool KeepGoing { set { keepGoing = value; main.KeepGoing = value; } }
    public void Use(Options o) { options = o; main.Use(o); foreach (var z in others) z.Use(o); }
    public float[] Recorded(bool mic) => tape.Recorded(mic);

    // ---- the second hum ----
    volatile Band[] others = []; Task<(double Pitch, double Db)>? look; Task<Band>? build; long lookAt = 25 * Fs; double lastPitch; int seen; readonly List<(double Pitch, double Until)> avoid = []; const int Most = 3; const double High = 100; static readonly double Low = Program.EnvNum("HUM2_LOW", 32);       // lower ones are hardly audible, and their test tones upset the main canceller
    static readonly bool Two = Program.EnvNum("HUM_TWO", 1) > 0;
    /// <summary>How much quieter a hum of this pitch may be and still be heard as well as one of 36.75 Hz (hearing threshold, ISO 226).</summary>
    public static double Ear(double f)
    {
        double[] F = [25, 31.5, 40, 50, 63, 80, 100], T = [68.7, 59.5, 51.1, 44, 37.5, 31.5, 26.5]; int i = 1; while (i < 6 && f > F[i]) i++;
        return Math.Clamp(T[i - 1] + (T[i] - T[i - 1]) * Math.Log(f / F[i - 1]) / Math.Log(F[i] / F[i - 1]) - 54.2, -9, 6);
    }
    (double, double) Look(long end, double[] taken)
    {
        const int Avg = 10, W = 2000; int G = (int)((High - Low) * 20) + 1; var p = new double[G]; var z = new double[W];       // twice 10 s
        for (int part = 0; part < 2; part++)
        {
            long st = end - (part + 1) * W * Avg;
            for (int i = 0; i < W; i++) { double q = 0; for (int j = 0; j < Avg; j++) q += tape.Mic[(st + i * Avg + j) % Tape.Keep]; z[i] = q / Avg * (0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (W - 1))); }
            for (int g = 0; g < G; g++) { double th = 2 * Math.PI * (Low + g * 0.05) * Avg / Fs, c = 2 * Math.Cos(th), s1 = 0, s2 = 0; for (int i = 0; i < W; i++) { double s0 = z[i] + c * s1 - s2; s2 = s1; s1 = s0; } p[g] += (s1 * s1 + s2 * s2 - c * s1 * s2) / 2; }
        }
        double Db(double sum) => 10 * Math.Log10(2 * sum * 0.05 * 10 / (W * (double)W * 0.375) + 1e-20);
        double best = -99, bestF = 0, bestDb = 0; double quietest = options?.QuietestHumDb ?? -67;
        for (int g = 0; g < G; g++)
        {
            double f = Low + g * 0.05; if ((f > 33 && f < 42) || f > High - 0.5 || taken.Any(z => Math.Abs(z - f) < 8)) continue;
            double one = 0, all = 0; for (int h = Math.Max(0, g - 60); h <= Math.Min(G - 1, g + 60); h++) { double fh = Low + h * 0.05; if ((fh > 33.4 && fh < 40.5) || taken.Any(z => Math.Abs(z - fh) < 3)) continue; all += p[h]; if (Math.Abs(h - g) <= 9) one += p[h]; }
            double over = Db(one) - Ear(f) - quietest; if (one > 0.6 * all && over > 0 && over > best) { best = over; bestF = f; bestDb = Db(one); }
        }
        return (bestF, bestDb);
    }
    int heard; bool held; static readonly bool Hold = Program.EnvNum("HUM2_HOLD", 1) > 0;
    void Seek()
    {
        if (!Two) return;
        if (build is { IsCompleted: true }) { if (!build.IsFaulted) { var z = build.Result; if (options != null) z.Use(options); z.Silent = silent; z.Compare = compare; z.NoMeasure = noMeasure; z.KeepGoing = keepGoing; z.Notes = notes; others = [.. others, z]; } build = null; }
        // the main tone was just heard, so the subwoofer is awake now: extra hums that got no answer may ask again
        if (main.Heard > heard) { heard = main.Heard; foreach (var b in others) b.AskAgain(); }
        // No test tones close to the main hum while it is there. When it ends the subwoofer is still awake: a good moment to ask.
        // Tones from 44 Hz up did no harm in a real room
        bool hold = Hold && (main.Hum.On || main.Core.Playing); if (held && !hold) foreach (var b in others) b.AskAgain(); held = hold;
        foreach (var b in others)
        {
            b.Held = hold && b.Pitch < 43;
            b.Unused = b.Hum.On || b.Core.Playing ? 0 : b.Unused + 1.0 / Fs;
            b.Idle = b.Core.Playing ? 0 : b.Idle + 1.0 / Fs;
            bool failed = b.Hopeless || b.Core.Stopped || b.Core.Lost;
            if (failed) { bool again = Hold && avoid.Any(z => Math.Abs(z.Pitch - b.Pitch) < 3 && tape.Logged < z.Until + 6 * 3600.0 * Fs); Notes.Add($"hum near {b.Pitch:F1} Hz: could not make it quieter, leaving it alone for {(again ? "2 hours" : "30 minutes")}"); avoid.Add((b.Pitch, tape.Logged + (again ? 7200.0 : 1800.0) * Fs)); }
            if (failed || b.Unused > 180) { others = [.. others.Where(z => z != b)]; seen = 0; }        // the pitch is gone: make room for another
        }
        if (look is { IsCompleted: true })
        {
            var (f, db) = look.IsFaulted ? (0, 0) : look.Result; look = null;
            seen = f > 0 && Math.Abs(f - lastPitch) < 1 ? seen + 1 : f > 0 ? 1 : 0; lastPitch = f;
            if (others.Any(z => Math.Abs(z.Pitch + 1.25 - f) < 1.2)) seen = 0;                      // it has one already
            if (seen >= 3 && !avoid.Any(z => tape.Logged < z.Until && Math.Abs(f - z.Pitch) < 3) && build == null)
            {
                others = [.. others.Where(z => Math.Abs(z.Pitch - f) >= 8 || z.Idle < 15)]; if (others.Length == Most) others = [.. others.Where(z => z != others.MaxBy(q => q.Idle))];   // a stronger one nearby takes over
                seen = 0; double centre = f - 0.5;      // the test tone goes 1.25 Hz below the hum: at the same pitch the two cannot be told apart
                Notes.Add($"another hum at {f:F1} Hz, {db:F0} dB"); int phase = new[] { 25, 12, 37 }.First(q => others.All(z => z.Phase != q));
                double most = Band.OutputFor(path, Options.MaxAtMicDb + Ear(centre) / 2, centre);
                build = Task.Run(() => new Band(tape, path, new Settings { Center = centre, Cap = Math.Min(cap, most), Wide = 6, Watch = 6, WatchLen = 801, Phase = phase, InputEdge = Program.EnvNum("HUM2_EDGE", 7.5), SideLoad = Program.EnvNum("HUM2_SIDE", 0.3), Load = Program.EnvNum("HUM2_LOAD", 0.1), InputDelay = Program.EnvNum("HUM2_DELAY", 0.035) }, Ear(centre), $"{f:F0} Hz: "));
            }
        }
        if (look == null && build == null && tape.Logged >= lookAt && (others.Length < Most || others.Any(z => z.Idle >= 15))) { lookAt = tape.Logged + 5 * Fs; long end = tape.Logged; double[] taken = [.. others.Where(z => z.Idle < 15).Select(z => z.Pitch)]; look = Task.Run(() => Look(end, taken)); if (Program.Waiting) look.Wait(); }
        if (Program.Waiting) { build?.Wait(); }
    }

    public float Step(float mic)
    {
        float outp = from + (to - from) * (k + 1) / D;
        // Two running averages of 24: they remove exactly what would fold down onto the hum
        sa += mic - a[k]; a[k] = mic; double m = sa / D;
        sb += m - b[k]; b[k] = m;
        if (++k == D)
        {
            k = 0; sa = 0; sb = 0;
            for (int i = 0; i < D; i++) { sa += a[i]; sb += b[i]; }   // no slow build-up of rounding errors
            float x = (float)(sb / D);
            tape.Log(x, to); Seek(); var more = others;
            from = to; float u = main.Next(x); foreach (var z in more) u += z.Next(x);
            to = (float)Math.Clamp(u, -Total, Total); main.Sent(to); foreach (var z in more) z.Sent(to);
        }
        return outp;
    }
}

/// <summary>One canceller for one range of pitches, and when it may play.</summary>
sealed class Band(Tape tape, float[] path, Settings s, double ear, string name)
{
    static readonly int ToneLen = (int)Program.EnvNum("HUM_LEN", 400);      // 0.2 s: narrow enough to keep a second hum 10 Hz away out of it
    public double Pitch => s.Tone; public int Phase => s.Phase; public double Unused, Idle; public bool Held; bool Extra => name != ""; double Patience => Extra && Program.EnvNum("HUM2_HOLD", 1) > 0 ? 1800 : 600; public int Heard; public void AskAgain() { if (!known) { tonePause = 2; tries = 0; sumK = 0; sumW = 0; several.Clear(); } } static readonly bool Strict = Program.EnvNum("HUM2_STRICT", 1) > 0; readonly int late = (int)Math.Round(Canceller.Fs / (4 * s.Tone)); float[] micLog => tape.Mic; float[] outLog => tape.Out; long Logged => tape.Logged; static int Keep => Tape.Keep;
    /// <summary>Output that gives this level at the mic (dBFS rms), going by the pitch between 34.5 and 39 Hz the speaker plays strongest.</summary>
    public static double OutputFor(float[] path, double db, double centre)
    {
        double best = 1e-9;
        for (double f = centre - 2.25; f <= centre + 2.25; f += 0.25)
        {
            double re = 0, im = 0; for (int i = 0; i < path.Length; i++) { double a = 2 * Math.PI * f * i / Canceller.Fs; re += path[i] * Math.Cos(a); im -= path[i] * Math.Sin(a); }
            best = Math.Max(best, Math.Sqrt(re * re + im * im));
        }
        return Math.Pow(10, (db + 3.01) / 20) / best;
    }
    readonly double wakeLevel = Math.Min(0.25, OutputFor(path, -52 + ear, s.Center));   // about as loud as the hum
    public readonly Canceller Core = new([0f, .. path], s);     // the core itself accounts for one of the two samples

    // When to play. How the speaker reaches the mic changes within the hour, so before playing a 2 s tone about as loud as
    // the hum goes first. It wakes the subwoofer and shows its real strength and timing right now.
    public readonly HumCheck Hum = new(s.Center);
    volatile StartCheck start = new(s.Center, new Options()); double onFor = 45, offFor = 15;
    public void Use(Options o) { o = o with { QuietestHumDb = o.QuietestHumDb + ear }; var c = new StartCheck(s.Center, o); start = c; Hum.QuietestDb = o.QuietestHumDb; Core.QuietestDb = o.QuietestHumDb - 1; onFor = o.OnSeconds; offFor = o.OffSeconds; Core.MaxRise = o.MaxRiseDbPerSecond; Core.Floor = floor0 / total; loudest = Math.Pow(10, (o.LoudestDb - Options.MaxAtMicDb) / 20); SetCap(); }
    public static readonly double Settle = Program.EnvNum("HUM_START", 5);     // listen this long before playing anything
    static readonly double Sure = Program.EnvNum("HUM_SURE", 8), Clear = Program.EnvNum("HUM_CLEAR", 1); double sure; public int Quick;
    double loudest = 1; void SetCap() => s.Cap = Math.Min(cap0, cap0 * loudest / total);
    /// <summary>What it is doing, in one word for the window.</summary>
    public string State => Core.Stopped ? "stopped" : Silent ? "paused" : wake > 0 || job != null || rest > 0 ? "measuring" : Core.Playing ? "canceling" : t < Settle ? "learning" : Hum.On && known && Core.Wants ? "comparing" : Hum.On ? "hum" : "listening";
    /// <summary>Tried twice, measured again in between, and the hum does not get quieter.</summary>
    public bool Hopeless { get; private set; } double uselessAt = -1e9; int useless, tripsSeen, worse; readonly Queue<double> tripAt = new(); bool doubt;
    public string Line => FormattableString.Invariant($" | also {Hum.Pitch:F1} Hz {(Core.Playing ? "ON " : "off")} at the mic {Core.MicDb:F1} without us {Core.HumDb:F1} trips {Core.Trips} faults {Core.Faults} howls {Core.Howls} strays {Core.Strays} waits {Waits} useless {Core.Useless} tones {Wakes} bumps {Core.Bumps}");
    public bool KeepGoing { set => Core.RideBumps = value; }
    public bool Silent, Compare = true, NoMeasure; public int Wakes, Failed; public List<string> Notes = [];
    long toneAt; double boost = 1, t, wanted, idle = 1e9, wake, rest; int trouble; bool known; Task<(Complex K, double Miss)>? job; Complex sumK; double sumW; readonly List<Complex> several = [];
    readonly float[] now = [0f, 0f, .. path];                  // out log to mic log, kept up to date with what we measure
    readonly double cap0 = s.Cap; int tries; double tonePause; double total = 1; const double Tone = 2.0;
    readonly double floor0 = OutputFor(path, -68 + ear, s.Center);              // too quiet to notice

    (Complex, double) Measure(long start, float[] h)
    {
        const int Fs = Canceller.Fs, Pre = 6 * Fs, Hop = 40; int Len = ToneLen; long from = Math.Max(0, start - Pre), to = start + (int)((Tone + 0.4) * Fs);
        int L = (h.Length + 7) / 8 * 8; var rev = new float[L]; for (int i = 0; i < h.Length; i++) rev[L - 1 - i] = h[i];
        var own = new float[to - from]; for (long n = Math.Max(start, L); n < to; n++) own[n - from] = Dsp.Dot(rev, outLog.AsSpan((int)((n - L + 1) % Keep), L));
        int N = (int)(to - from - Len) / Hop; var tm = new double[N]; var M = new Complex[N]; var O = new Complex[N];
        for (int j = 0; j < N; j++)
        {
            tm[j] = (from + j * Hop + Len / 2 - start) / (double)Fs;
            for (int i = 0; i < Len; i++) { long n = from + j * Hop + i; var e = Complex.FromPolarCoordinates(1 - Math.Cos(2 * Math.PI * (i + .5) / Len), -2 * Math.PI * s.Tone * (n - start) / Fs) / Len; M[j] += micLog[n % Keep] * e; O[j] += own[n - from] * e; }
        }
        // the hum: its two strongest steady tones before ours started, carried on underneath
        int pre = tm.Count(v => v < -0.1); var left = M[..pre]; var X = new List<Complex[]> { O };
        for (int q = 0; q < 2; q++)
        {
            double bf = 0, bp = -1; Complex bc = 0;
            for (double f = -2; f <= 2.61; f += 0.05) { Complex c = 0; for (int j = 0; j < pre; j++) c += left[j] * Complex.FromPolarCoordinates(1.0 / pre, -2 * Math.PI * f * tm[j]); if (Dsp.Abs2(c) > bp) (bp, bf, bc) = (Dsp.Abs2(c), f, c); }
            X.Add([.. tm.Select(v => Complex.FromPolarCoordinates(1, 2 * Math.PI * bf * v))]);
            for (int j = 0; j < pre; j++) left[j] -= bc * X[^1][j];
        }
        int K = X.Count; var A = new Complex[K, K + 1];
        for (int r = 0; r < K; r++) for (int c = 0; c <= K; c++) for (int j = 0; j < N; j++) A[r, c] += Complex.Conjugate(X[r][j]) * (c < K ? X[c][j] : M[j]);
        for (int r = 0; r < K; r++) A[r, r] *= 1.0001;
        for (int c = 0; c < K; c++) for (int r = 0; r < K; r++) if (r != c) { var g = A[r, c] / A[c, c]; for (int z = c; z <= K; z++) A[r, z] -= g * A[c, z]; }
        var co = Enumerable.Range(0, K).Select(r => A[r, K] / A[r, r]).ToArray(); double miss = 0, tone = 0;
        for (int j = 0; j < N; j++) if (tm[j] > 0.2 && tm[j] < Tone) { Complex fit = 0; for (int r = 0; r < K; r++) fit += co[r] * X[r][j]; miss += Dsp.Abs2(M[j] - fit); tone += Dsp.Abs2(co[0] * O[j]); }
        return (co[0], miss / (tone + 1e-30));
    }
    /// <summary>Very loud at the mic, and it may be us.</summary>
    public bool TooLoud { get; private set; } public int Waits { get; private set; } double loudFor, calmFor, maybeAt = -1e9; bool waiting; static readonly double LoudTime = Program.EnvNum("HUM_LOUDTIME", 1);     // seconds without a break: most bumps are shorter
    void WatchLoud(double dt)
    {
        // whatever the reason, never keep playing into a very loud low tone
        loudFor = Core.Playing && Core.MicDb > -40 ? loudFor + dt : 0;
        if (loudFor > LoudTime && !waiting && (Core.OwnDb > Core.MicDb - 15 || !Core.FastCheck))          // clearly not us: going silent would not help, carry on
        {
            bool maybeUs = Core.OwnDb > Core.MicDb - 15; if (maybeUs && t - maybeAt < 60) TooLoud = true; if (maybeUs) maybeAt = t;     // a bump during a strong hum looks like us once, not again and again
            waiting = true; Waits++; calmFor = 0; Notes.Add($"{name}something very loud at {t:F0} s ({Core.MicDb:F0} dB, we were about {Core.OwnDb:F0}), silent until it is over");
        }
        if (waiting) { calmFor = Core.MicDb < -44 ? calmFor + dt : 0; if (calmFor > 0.7) waiting = false; }
    }
    void Direct()
    {
        const double dt = 1.0 / Canceller.Fs; WatchLoud(dt);
        t += dt; if (tonePause > 0) tonePause -= dt; idle = Core.Playing ? 0 : idle + dt;
        if (Core.Useless > useless) { useless = Core.Useless; if (t - uselessAt < Patience) Hopeless = true; uselessAt = t; doubt = true; Notes.Add($"{name}playing does not make it quieter at {t:F0} s, measuring the subwoofer again"); }
        // Louder with us than without, again and again: the measurement must be wrong
        if (Core.Trips > tripsSeen) { tripsSeen = Core.Trips; tripAt.Enqueue(t); while (tripAt.Peek() < t - 120) tripAt.Dequeue(); if (tripAt.Count >= (Extra && Strict ? 1 : 3)) { tripAt.Clear(); worse++; if (t - uselessAt < Patience) Hopeless = true; uselessAt = t; doubt = true; Notes.Add($"{name}louder instead of quieter, {(Extra ? "seen" : "three times by")} {t:F0} s, measuring the subwoofer again"); } }
        if (doubt && t - uselessAt > Patience) doubt = false;
        int tr = Core.Unheard + Core.Faults + Core.Howls + Core.Useless + worse; if (tr > trouble) { trouble = tr; known = NoMeasure; idle = 1e9; }
        wanted = Core.Bump && wake <= 0 ? 0 : Core.Wants || wake > 0 || rest > 0 ? wanted + dt : 0;       // a bump does not last this long
        bool allow = !Silent && t > Settle && (!Compare || offFor <= 0 || (t - Settle) % (onFor + offFor) < onFor);      // 20 s to learn, then 45 s on, 15 s off
        if (wake <= 0 && rest <= 0 && job == null && allow && !Held && Hum.On && wanted > 1 && Logged > 12000 && tonePause <= 0 && (idle > 300 || !known)) { wake = Tone + 0.5; toneAt = Logged; Wakes++; }
        // A hum that is already there: when canceling would clearly have worked for 4 s without a break, there is no need to study it for 20 s
        sure = !Core.Bump && !Core.Riding && !Core.Freeze && Core.PredictedDb < -Sure && Core.HumDb > Hum.QuietestDb + 5 ? sure + dt : 0;
        if (Sure > 0 && sure > 4 && !Extra) { sure = 0; if (!Hum.On) { Hum.Start(); Quick++; } }
        Core.Extra = 0; if (Follow > 0 && !Extra) FollowSpeaker(dt);
        if (wake > 0)
        {
            wake -= dt; allow = false; idle = 0;
            double q = Tone + 0.5 - wake;
            if (wake <= 0) { long st = toneAt; var h = now.ToArray(); job = Task.Run(() => Measure(st, h)); }
            if (q < Tone) Core.Extra = Math.Min(cap0, boost * wakeLevel / total) * Math.Pow(Math.Sin(Math.PI / 2 * Math.Min(1, Math.Min(q, Tone - q) / 0.4)), 2) * Math.Sin(2 * Math.PI * s.Tone * q);
            if (Silent) { Core.Extra = 0; wake = 0; }
        }
        if (job is { IsCompleted: true })
        {
            bool job0 = job.IsFaulted; var (K, miss) = job0 ? (Complex.Zero, 9) : job.Result; job = null; rest = 2; var raw = K;
            tries++; if (!job0) several.Add(K); string seen = $"strength x{K.Magnitude:F2}, timing {K.Phase * 180 / Math.PI:F0} deg, unexplained {miss:F2}";
            if (miss < 3) { sumW += 1 / miss; sumK += K / miss; if (tries > 1 && sumW > 0) { K = sumK / sumW; miss = 1 / sumW; seen += $"; all {tries} together: x{K.Magnitude:F2}, {K.Phase * 180 / Math.PI:F0} deg, {miss:F2}"; } }    // several unclear ones make a clear one
            // Noise can hide a tone, but it cannot make three tones in a row give the same answer
            if (miss >= 0.35 && several.Count >= 3)
            {
                Complex mean = 0; foreach (var z in several) mean += z / several.Count; double off = 0; foreach (var z in several) off = Math.Max(off, (z - mean).Magnitude);
                if (off < 0.25 * mean.Magnitude) { K = mean; miss = 0.3; seen += $"; {several.Count} agree: x{K.Magnitude:F2}, {K.Phase * 180 / Math.PI:F0} deg"; }
            }
            // Measured with replays: 40 degrees or half too strong costs about 1 dB. So one fairly clear tone is enough, unless we have reason for doubt
            bool good = miss < (doubt || Extra || Core.Howls > 0 ? 0.35 : Clear) && (Strict ? total * K.Magnitude is > 0.4 and < 7 : K.Magnitude is > 0.15 and < 7);
            // A sleeping subwoofer plays nothing, and then a hum of the same pitch looks like our tone, only weaker. So an extra hum needs two tones that agree, or three that are clear together
            if (Extra && Strict && good) { bool same = several.Count >= 3 || several.SkipLast(1).Any(z0 => (z0 - raw).Magnitude < 0.5 * Math.Max(z0.Magnitude, raw.Magnitude)); if (!same) { good = false; seen += several.Count < 2 ? " (asking once more to be sure)" : " (does not agree with the others)"; } }
            Notes.Add($"{name}measured at {t:F0} s: {seen}{(good ? "" : " - not used")}");
            if (good || NoMeasure)
            {
                if (!NoMeasure)
                {
                    Core.Adjust(K); total *= K.Magnitude; Core.Floor = floor0 / total; SetCap();
                    Reshape(K); version++;
                }
                known = true; Heard++; Failed = 0; boost = 1; tries = 0; sumK = 0; sumW = 0; several.Clear();
            }
            else if (miss > 3 || Core.Bump) known = false;                  // something else was making noise: try again later
            else { Failed++; known = false; boost = Math.Min(3, boost * Math.Clamp(1 / (K.Magnitude + 0.1), 1, 2)); }   // too faint: a little louder next time
        }
        if (Failed >= 12) { Failed = tries = 0; boost = 1; tonePause = 900; Notes.Add(name + "could not measure the subwoofer, trying again in 15 minutes"); }
        if (tries >= 4) { if (doubt) Hopeless = true; tries = 0; tonePause = Extra ? 300 : 120; sumK = 0; sumW = 0; several.Clear(); }                  // too noisy to measure: do not keep beeping
        if (rest > 0) rest -= dt;
        Core.Freeze = wake > 0 || job != null || rest > 0;
        if (Core.Freeze || !known || !Hum.On || waiting || TooLoud) allow = false;
        Core.Enabled = allow;
    }

    // How strongly the speaker reaches the mic drifts: in a real room by more than half within 20 minutes. So while we play,
    // two tones far too quiet to notice go along, 3 Hz to either side of the hum. Closer by, up to 2 Hz, there is often a second pitch (two machines?). What the mic
    // hears there, divided by what we sent out there, is the real strength, whatever the canceller does meanwhile.
    static readonly double Rest = Program.EnvNum("HUM_REST", 60), Follow = Program.EnvNum("HUM_FOLLOW", 1), QuietDb = Program.EnvNum("HUM_QUIETDB", -78), Beside = Program.EnvNum("HUM_BESIDE", 3), Span = Program.EnvNum("HUM_SPAN", 8), Aim = Program.EnvNum("HUM_AIM", 1.25), Weak = Program.EnvNum("HUM_WEAK", 0.75), Strong = Program.EnvNum("HUM_STRONG", 2.6), Late = Program.EnvNum("HUM_LATE", 45) * Math.PI / 180;
    int windows, badSteps, cutsSeen; double lastStep = -1e9, quietUntil, seenFor, env, fLow, fHigh, phLow, phHigh, undoAt = 1e9, micBefore, followRest, micSlow = -99; int version; Complex sumF, undo; double sumFW; Task<(Complex K, double Var, int Version)>? listen; public int Followed;
    void FollowSpeaker(double dt)
    {
        bool playing = Core.Playing && known && wake <= 0 && job == null && !Silent;
        env = playing && t > quietUntil ? Math.Min(1, env + dt / 0.5) : Math.Max(0, env - dt / 0.1);
        bool calm = playing && Core.Full && !Core.Bump && !Core.Riding && env >= 1;
        int cuts = Core.Strays + Core.Howls + Core.Trips + Core.Useless;
        if (cuts > cutsSeen && t - lastStep < 60) TakeBack("a safety check cut the sound soon after");
        cutsSeen = cuts;
        if (!playing) { sumF = 0; sumFW = 0; undoAt = 1e9; lastStep = -1e9; }
        if (playing && Core.Full && !Core.Bump && !Core.Riding) micSlow = micSlow < -98 ? Core.MicDb : micSlow + (Core.MicDb - micSlow) * dt / 4;
        if (!calm || seenFor == 0) { seenFor = 0; double f = Math.Clamp(Hum.Pitch, s.Center - 2, s.Center + 2); fLow = f - Beside; fHigh = f + Beside; }
        if (calm) seenFor += dt;
        if (env > 0)
        {
            phLow = (phLow + fLow * dt) % 1; phHigh = (phHigh + fHigh * dt) % 1;
            Core.Extra = env * floor0 / total * Math.Pow(10, (QuietDb + 68) / 20) * (Math.Sin(2 * Math.PI * phLow) + Math.Sin(2 * Math.PI * phHigh));
        }
        if (seenFor >= Span + 1 && listen == null) { long end = Logged; double a = fLow, b = fHigh; int v = version; var h = now.ToArray(); listen = Task.Run(() => Listen(end, a, b, h, v)); seenFor = 0; if (Program.Waiting) listen.Wait(); }
        if (listen is { IsCompleted: true })
        {
            var ok = !listen.IsFaulted; var (K, v2, ver) = ok ? listen.Result : default; listen = null;
            // We could not be this far off and still make it this much quieter: then the reading is wrong, not the speaker
            bool absurd = Math.Abs(K.Phase) > 1.3 && micSlow < Core.HumDb - 6 || K.Magnitude is < 0.15 or > 6;
            if (ok && ver == version && playing && v2 < 0.25 && !absurd)
            {
                if (sumFW > 0 && Dsp.Abs2(K - sumF / sumFW) > 9 * (v2 + 1 / sumFW) + 0.02) { sumF = 0; sumFW = 0; }        // it moved: start again from here
                sumF = sumF * 0.8 + K / (v2 + 0.002); sumFW = sumFW * 0.8 + 1 / (v2 + 0.002); var mean = sumF / sumFW; double sigma = Math.Sqrt(1 / sumFW), size = mean.Magnitude / Aim, off = size < 1 ? 1 / size - 1 : size - 1;
                // It cancels best when the speaker is a little stronger than assumed, and does not mind twice as strong. Weaker or badly timed costs most
                bool wrong = size < Weak - sigma || size > Strong + sigma || Math.Abs(mean.Phase) > Late + 2 * sigma;
                // all is well: no need to keep the tones on, it drifts over minutes
                if (!wrong && sigma < 0.15 && sumFW > 1.5 / (v2 + 0.002)) { quietUntil = t + Rest; sumF = 0; sumFW = 0; windows = 0; }
                else if (!wrong && ++windows >= 5) { quietUntil = t + Rest; sumF = 0; sumFW = 0; windows = 0; }        // too noisy to tell
                else if (t > followRest && wrong && Math.Max(off, Math.Abs(mean.Phase)) > 3 * sigma)
                {
                    var step = Complex.FromPolarCoordinates(Math.Clamp(Math.Pow(size, 0.8), 0.7, 1.4), Math.Clamp(0.8 * mean.Phase, -0.45, 0.45));
                    if (total * step.Magnitude is > 0.3 and < 7) { if (t - lastStep > 120) { micBefore = micSlow; undo = 1; } undo /= step; lastStep = t; undoAt = t + 10; followRest = t + 12; Correct(step); Followed++; Notes.Add(FormattableString.Invariant($"{name}while playing at {t:F0} s: the subwoofer arrives x{mean.Magnitude:F2}, {mean.Phase * 180 / Math.PI:F0} deg (+-{sigma:F2}), corrected, now x{total:F2} of the first measurement")); }
                }
            }
        }
        // Several steps in a row are judged against the level before the first one, and taken back together
        if (t > undoAt && playing && Core.Full && !Core.Bump && !Core.Riding) { undoAt = 1e9; if (micSlow > micBefore + 2.5) TakeBack(FormattableString.Invariant($"{micSlow - micBefore:F1} dB louder at the mic than before"));  else { badSteps = 0; Notes.Add(FormattableString.Invariant($"{name}checked at {t:F0} s: {micSlow - micBefore:+0.0;-0.0} dB at the mic, keeping it")); } }
    }
    void TakeBack(string because)
    {
        Correct(undo); undo = 1; lastStep = -1e9; undoAt = 1e9; badSteps++; followRest = t + Math.Min(1800, 120 * Math.Pow(2, badSteps)); Notes.Add($"{name}checked at {t:F0} s: {because}, taken back");
    }
    void Correct(Complex k)
    {
        Core.AdjustPlaying(k); total *= k.Magnitude; Core.Floor = floor0 / total; SetCap(); Reshape(k); version++; sumF = 0; sumFW = 0; seenFor = 0;
    }
    void Reshape(Complex K)
    {
        double th = 2 * Math.PI * s.Tone * late / Canceller.Fs, b = -K.Imaginary / Math.Sin(th), a = K.Real - b * Math.Cos(th);
        for (int i = now.Length - 1; i >= 0; i--) now[i] = (float)(a * now[i] + (i >= late ? b * now[i - late] : 0));
    }
    static readonly Complex Lie = Complex.FromPolarCoordinates(Program.EnvNum("HUM_LIE", 1), Program.EnvNum("HUM_LIEDEG", 0) * Math.PI / 180);      // for testing: a wrong measurement on purpose
    (Complex, double, int) Listen(long end, double low, double high, float[] h, int v)
    {
        const int Fs = Canceller.Fs; int N = (int)(Span * Fs), L = (h.Length + 7) / 8 * 8; var rev = new float[L]; for (int i = 0; i < h.Length; i++) rev[L - 1 - i] = h[i];
        var m = new double[N]; var o = new double[N];
        for (int i = 0; i < N; i++) { long n = end - N + i; double win = 0.5 - 0.5 * Math.Cos(2 * Math.PI * (i + .5) / N); m[i] = micLog[n % Keep] * win; o[i] = Dsp.Dot(rev, outLog.AsSpan((int)((n - L + 1) % Keep), L)) * win; }
        Complex At(double[] z, double f) { Complex y = 0, turn = Complex.FromPolarCoordinates(1, -2 * Math.PI * f / Fs), e = 1; for (int i = 0; i < N; i++) { y += z[i] * e; e *= turn; } return y; }
        Complex sum = 0; double w = 0; var ks = new List<Complex>(); double bin = 1.0 / Span;
        foreach (double f in new[] { low, high })
        {
            Complex O = At(o, f), k = At(m, f) / O; double noise = 0;
            foreach (int d in new[] { -5, -4, -3, 3, 4, 5 }) noise += Dsp.Abs2(At(m, f + d * bin) - k * At(o, f + d * bin)) / 6;
            double var = noise / Dsp.Abs2(O); sum += k / var; w += 1 / var; ks.Add(k);
        }
        return (Lie * sum / w, Math.Max(1 / w, Dsp.Abs2(ks[0] - ks[1]) / 8), v);
    }

    public float Next(float x)
    {
        Direct(); float u = Core.Next(x); Hum.Push(Core.Clean);
        if (!Core.Freeze && !Core.Bump) { start.Push(Core.Clean); if (start.Heard) { start.Heard = false; if (!Extra) Hum.Start(); } }
        return u;
    }
    public void Sent(float u) => Core.Sent(u);
}

static class Program
{
    const int Rate = 48000; internal static bool Waiting;      // offline: background work is waited for, so every run gives the same result
    const double MaxLimit = 0.5, MaxAtMicDb = Options.MaxAtMicDb;
    [DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint f);
    static float[] Load(string f) => MemoryMarshal.Cast<byte, float>(File.ReadAllBytes(f)).ToArray();
    static double Num(string[] a, int i, double d) => a.Length > i ? double.Parse(a[i], System.Globalization.CultureInfo.InvariantCulture) : d;

    internal static double EnvNum(string n, double d) => double.TryParse(Environment.GetEnvironmentVariable(n), System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : d;   // offline experiments only

    [STAThread]
    static int Main(string[] args)
    {
        string mode = args[0]; var path = Load(args[1]);
        double most = Math.Min(MaxLimit, Engine.OutputFor(path, MaxAtMicDb)); Console.WriteLine($"output limited to {most:F3} of full");
        if (mode == "offline") Waiting = Environment.GetEnvironmentVariable("HUM_TIME") == null; if (mode == "offline") return Offline(path, Load(args[2]), Load(args[3]), Num(args, 4, 0), Num(args, 5, 60), Math.Min(most, Num(args, 6, 0.4)), Num(args, 7, 0) > 0);
        if (mode != "muted" && mode != "play" && mode != "demo") return 2;
        bool demo = mode == "demo", ui = Environment.GetEnvironmentVariable("HUM_UI") == "1", paused = false, leave = false;
        bool muted = mode == "muted"; double seconds = Num(args, 2, 60); if (seconds <= 0) seconds = double.PositiveInfinity;    // 0: until someone stops it
        float limit = muted ? 0f : (float)Math.Min(most, Num(args, 3, 0.4));
        var e = new Engine(path, new Settings { Cap = muted ? most : limit }); e.Silent = muted; float all = muted ? 0f : (float)e.Total;
        SetThreadExecutionState(0x80000001); GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
        string stopFile = Path.GetFullPath("stop.txt"); if (File.Exists(stopFile)) { Console.WriteLine("stop.txt exists, not starting"); return 2; }

        // run a throwaway copy first, so nothing has to be loaded while sound is running
        var warm = new Engine(path, new Settings()); var rnd = new Random(1);
        for (int n = 0; n < 3 * Rate; n++) warm.Step((float)(0.01 * Math.Sin(2 * Math.PI * 36.5 * n / Rate) + 1e-4 * rnd.NextDouble()));
        foreach (var type in new[] { typeof(Engine), typeof(Band), typeof(Canceller), typeof(HumCheck), typeof(StartCheck), typeof(Ring), typeof(Dsp) })      // also what is seldom needed must be ready: nothing may be translated while sound is running
            foreach (var q in type.GetMethods((System.Reflection.BindingFlags)60 | System.Reflection.BindingFlags.DeclaredOnly)) if (!q.IsAbstract && !q.ContainsGenericParameters) System.Runtime.CompilerServices.RuntimeHelpers.PrepareMethod(q.MethodHandle);
        GC.Collect();

        long samples = 0, next = -1; int jumps = 0, slow = 0; double worst = 0; bool tooLoud = false; string? why = null;
        if (ui) new Thread(() =>                                    // the window talks to us here; if it goes away, stop
        {
            while (Console.In.ReadLine() is { } line) { if (line == "stop") break; if (line is "pause" or "resume") paused = line == "pause"; }
            leave = true;
        }) { IsBackground = true }.Start();
        if (demo)
        {
            float[] room = Load(args[4]), rec = Load(args[5]); int s0 = (int)(Num(args, 6, 0) * 2000); double speed = EnvNum("HUM_SPEED", 1);
            new Thread(() =>
            {
                double span = Math.Min(seconds, (rec.Length - s0) / 2000.0), drop = EnvNum("HUM_DROP", 1e9), dead = EnvNum("HUM_DIES", 1e9) * Rate; var u = new float[(int)(span * Rate) + 64]; var clock = Stopwatch.StartNew();
                for (int n = 0; n < span * Rate && !leave; n++)
                {
                    if (n > drop * Rate) jumps = 1;                                  // for testing: pretend the sound card hiccuped
                    int q = s0 + n / 24; if (q + 1 >= rec.Length) break; float f = n % 24 / 24f, x = rec[q] * (1 - f) + rec[q + 1] * f;
                    for (int k = 1, j = n - 24; k < room.Length && j >= 0; k++, j -= 24) if (j < dead) x += room[k] * u[j];
                    u[n] = Math.Clamp(e.Step(x), -all, all); samples = n;
                    if (n % 480 == 0) { double ahead = n / (double)Rate / speed - clock.Elapsed.TotalSeconds; if (ahead > 0.002) Thread.Sleep((int)(ahead * 1000)); }
                }
                if (seconds < 1e9) samples = (long)(seconds * Rate); else why ??= "the recording is over";
            }) { IsBackground = true }.Start();
        }
        using var dev = demo ? null : AsioDevice.Open("Focusrite USB ASIO");
        dev?.InitDuplex(new AsioDuplexOptions
        {
            InputChannels = [0], OutputChannels = [0, 1], SampleRate = Rate,
            Processor = (in AsioProcessBuffers b) =>
            {
                long t0 = Stopwatch.GetTimestamp();
                if (next >= 0 && b.SamplePosition != next) jumps++;
                next = b.SamplePosition + b.Frames;
                var i = b.GetInput(0); var l = b.GetOutput(0); var r = b.GetOutput(1);
                for (int n = 0; n < i.Length; n++) l[n] = r[n] = Math.Clamp(e.Step(i[n]), -all, all);
                if (e.TooLoud) tooLoud = true;
                if (tooLoud) e.Silent = true;
                samples += i.Length; double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                if (samples > Rate) { worst = Math.Max(worst, ms); if (ms > 700.0 * i.Length / Rate) slow++; }   // the first second does not count
            }
        });
        if (dev != null)
        {
            dev.DriverResetRequest += (_, _) => why ??= "the driver settings changed";
            dev.ResyncOccurred += (_, _) => why ??= "the sound card lost its timing";
            dev.Stopped += (_, x) => { if (x.Exception != null) why ??= x.Exception.Message; };
            dev.Start();
        }
        Console.WriteLine($"{DateTime.Now:HH:mm:ss} {(muted ? "MUTED" : "PLAYING, limit " + limit)}, block {dev?.FramesPerBuffer ?? 0}, {(seconds < 1e9 ? seconds + " s" : "no time limit")}");
        int noted = 0; DateTime seen = default; double lastLook = -9; bool everPlayed = false; double lastPrint = 0, lastTell = -1;
        while (why == null && samples < seconds * Rate)
        {
            Thread.Sleep(50); double t = samples / (double)Rate;
            everPlayed |= e.Core.Playing; e.Silent = muted || paused || tooLoud; if (leave) why = "stopped by you";
            if (ui && t - lastTell >= 0.25) { lastTell = t; Console.WriteLine(FormattableString.Invariant($"@{{\"t\":{t:F1},\"left\":{(seconds < 1e9 ? seconds - t : -1):F0},\"state\":\"{(paused ? "paused" : muted ? "muted" : e.State)}\",\"playing\":{(e.Core.Playing ? "true" : "false")},\"hum\":{(e.Hum.On ? "true" : "false")},\"mic\":{e.Core.MicDb:F1},\"without\":{e.Core.HumDb:F1},\"pitch\":{e.Hum.Pitch:F1},\"also\":\"{string.Join(" and ", e.Others.Where(o => o.Core.Playing).Select(o => FormattableString.Invariant($"{o.Hum.Pitch:F1}")))}\"}}")); }
            if (jumps > 0) why = "sound was dropped";
            if (tooLoud) why = "too loud at the pillow";
            if (e.Core.Stopped) why = "safety check: it was making things louder";
            if (e.Hopeless) why = "it could not make the hum quieter. Check that the subwoofer is on and that nothing was moved";
            if (e.Core.Lost) why = "the subwoofer is not reaching the mic";
            if (t - lastLook >= 1)
            {
                lastLook = t; var file = new FileInfo("settings.json");
                if (file.Exists && file.LastWriteTimeUtc != seen)
                    try { var o = Options.Read(file.FullName); e.Use(o); seen = file.LastWriteTimeUtc; Console.WriteLine($"        settings: wait {o.WaitSeconds} s, quietest {o.QuietestHumDb} dB, {o.OnSeconds} s on / {o.OffSeconds} s off, rises at most {o.MaxRiseDbPerSecond} dB a second, loudest {o.LoudestDb} dB"); }
                    catch (IOException) { }                                     // still being saved, look again in a second
                    catch (Exception x) { seen = file.LastWriteTimeUtc; Console.WriteLine($"        settings.json has a mistake, keeping the old settings: {x.Message}"); }
            }
            if (File.Exists(stopFile)) why = "stop.txt";
            while (noted < e.Notes.Count) Console.WriteLine("        " + e.Notes[noted++]);
            if (t - lastPrint >= 5)
            {
                lastPrint = t;
                Console.WriteLine($"{t,5:F0} s  {(e.Core.Playing ? "ON " : "off")}  at the mic {e.Core.MicDb,6:F1}  hum without us {e.Core.HumDb,6:F1}  expected change {e.Core.PredictedDb,6:F1} dB  trips {e.Core.Trips} faults {e.Core.Faults} unheard {e.Core.Unheard} howls {e.Core.Howls} strays {e.Core.Strays} ({e.Core.Forgiven} forgiven) waits {e.Waits} useless {e.Core.Useless} bumps {e.Core.Bumps} rides {e.Core.Rides} wakes {e.Wakes} {(e.Hum.On ? "HUM" : "no hum")} {e.Hum.Pitch:F1} Hz {100 * e.Hum.Share:F0}%{string.Concat(e.Others.Select(o => o.Line))}");
            }
        }
        e.Silent = true; Thread.Sleep(300); dev?.Stop();
        Console.WriteLine($"{DateTime.Now:HH:mm:ss} ended: {why ?? "time is up"}. dropped {jumps}, slow blocks {slow}, slowest block {worst:F2} ms of {1000.0 * (dev?.FramesPerBuffer ?? 0) / Rate:F2}, played {everPlayed}");
        if (ui) Console.WriteLine("@{\"ended\":" + System.Text.Json.JsonSerializer.Serialize(why ?? "the time is up") + "}");
        if (demo) return 0;
        string tag = $"live-{DateTime.Now:yyyy-MM-dd-HHmm}-{mode}";
        File.WriteAllBytes(tag + "-mic.f32", MemoryMarshal.AsBytes(e.Recorded(true).AsSpan()).ToArray());      // at most the last hour
        File.WriteAllBytes(tag + "-out.f32", MemoryMarshal.AsBytes(e.Recorded(false).AsSpan()).ToArray());
        return why == null ? 0 : 1;
    }

    // With sleepy = 1 the subwoofer is asleep until it gets more than 18% for a moment.
    // The same engine at 48 kHz against the measured room: checks filters, delays and signs before any sound is made.
    static int Offline(float[] path, float[] room, float[] hum, double start, double seconds, double limit, bool sleepy)
    {
        var e = new Engine(path, new Settings { Cap = limit, Forget = EnvNum("HUM_FORGET", new Settings().Forget), Load = EnvNum("HUM_LOAD", new Settings().Load), Probe = EnvNum("HUM_PROBE", new Settings().Probe ? 1 : 0) > 0, Headroom = EnvNum("HUM_HEAD", new Settings().Headroom), SideLoad = EnvNum("HUM_SIDE", new Settings().SideLoad), Taps = (int)EnvNum("HUM_TAPS", new Settings().Taps), InputLen = (int)EnvNum("HUM_FILTER", new Settings().InputLen) }) { Compare = false, KeepGoing = Environment.GetEnvironmentVariable("HUM_NOBUMP") == null, NoMeasure = Environment.GetEnvironmentVariable("HUM_NOMEASURE") != null }; double strong = 0; bool awake = !sleepy; int N = (int)(seconds * Rate), s0 = (int)(start * 2000);
        double tr = EnvNum("HUM_TRACE", 0); e.Core.UseWheel = EnvNum("HUM_WHEEL", 1) > 0; e.Core.Forgive = EnvNum("HUM_FORGIVE", 1) > 0; e.Core.FastCheck = EnvNum("HUM_FAST", 1) > 0; e.Core.OddLevel = EnvNum("HUM_ODD", e.Core.OddLevel);
        e.Use(new Options(EnvNum("HUM_WAIT", 3), MaxRiseDbPerSecond: EnvNum("HUM_RISE", 4), LoudestDb: EnvNum("HUM_LOUD", -48)));
        var u = new float[N]; var clock = Stopwatch.StartNew(); double worst = 0, peak = 0; int loud = 0, wokeAt = 0;
        var blocks = new List<double>(); double block = 0; double dies = EnvNum("HUM_DIES", 1e9) * Rate, lives = EnvNum("HUM_LIVES", 1e9) * Rate, flips = EnvNum("HUM_FLIPS", 1e9) * Rate, d0 = EnvNum("HUM_D0", 1e9) * Rate, d1 = EnvNum("HUM_D1", 1e9) * Rate; var dk = Complex.FromPolarCoordinates(EnvNum("HUM_DG", 1), EnvNum("HUM_DP", 0) * Math.PI / 180); double dth = 2 * Math.PI * 36 * 14 / 2000, db = -dk.Imaginary / Math.Sin(dth), da = dk.Real - db * Math.Cos(dth);     // for testing: the subwoofer goes dead for a while
        for (int n = 0; n < N; n++)
        {
            int q = s0 + n / 24; float f = n % 24 / 24f, x = hum[q] * (1 - f) + hum[q + 1] * f;
            if (!awake && n > 0) { strong = Math.Max(strong * 0.9999, Math.Abs(u[n - 1])); if (strong > 0.18 && ++loud > Rate / 2) { awake = true; wokeAt = n; Console.WriteLine($"subwoofer woke at {n / (double)Rate:F1} s"); } }
            for (int k = 1, j = n - 24; k < room.Length && j >= wokeAt && awake; k++, j -= 24) if (j < dies || j > lives) x += (j > flips ? -1.5f : 1) * room[k] * (j <= d0 ? u[j] : Drift(j));
            float Drift(int j) { double r = Math.Clamp((j - d0) / (d1 - d0), 0, 1); return (float)((1 + r * (da - 1)) * u[j] + r * db * u[Math.Max(0, j - 14 * 24)]); }      // the speaker slowly gets stronger or weaker
            long c0 = Stopwatch.GetTimestamp(); u[n] = e.Step(x);
            if (tr > 0 && n % (int)(tr * Rate) == 0) Console.WriteLine(FormattableString.Invariant($"{n / (double)Rate:F1} hum {e.Hum.On} {e.Core.Trace}"));
            if (e.Hopeless && !e.Silent) { e.Silent = true; Console.WriteLine($"   gave up at {n / (double)Rate:F0} s"); }
            block += Stopwatch.GetElapsedTime(c0).TotalMilliseconds; if (n % 64 == 63) { if (n > 30 * Rate) blocks.Add(block); block = 0; }
            worst = Math.Max(worst, Stopwatch.GetElapsedTime(c0).TotalMilliseconds); peak = Math.Max(peak, Math.Abs(u[n]));
        }
        if (!Waiting) { blocks.Sort(); Console.WriteLine(FormattableString.Invariant($"   blocks of 64 samples, 1.33 ms each: typical {blocks[blocks.Count / 2]:F2}, 1 in 1000 takes {blocks[(int)(blocks.Count * .999)]:F2}, 1 in 10000 {blocks[(int)(blocks.Count * .9999)]:F2}, slowest {blocks[^1]:F2} ms, over 1.33: {blocks.Count(v => v > 1.33)} of {blocks.Count}")); }
        foreach (var z in e.Notes) Console.WriteLine("   " + z);
        File.WriteAllBytes("live-offline-mic.f32", MemoryMarshal.AsBytes(e.Recorded(true).AsSpan()).ToArray());
        File.WriteAllBytes("live-offline-out.f32", MemoryMarshal.AsBytes(e.Recorded(false).AsSpan()).ToArray());
        Console.WriteLine($"offline {seconds} s took {clock.Elapsed.TotalSeconds:F1} s, slowest single step {worst:F2} ms, peak out {peak:F2}, trips {e.Core.Trips} faults {e.Core.Faults} unheard {e.Core.Unheard} howls {e.Core.Howls} strays {e.Core.Strays} ({e.Core.Forgiven} forgiven) waits {e.Waits} tooloud {e.TooLoud} useless {e.Core.Useless} hopeless {e.Hopeless} quick {e.Quick} bumps {e.Core.Bumps} rides {e.Core.Rides} ({e.Core.RideTime:F1} s) wakes {e.Wakes} stopped {e.Core.Stopped}{string.Concat(e.Others.Select(o => o.Line))}");
        return 0;
    }
}
