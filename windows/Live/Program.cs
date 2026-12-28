// The live hum canceller.
//   Live offline path.f32 room.f32 hum.f32 startSec seconds [limit]   everything below except the sound card, no sound
//   Live muted   path.f32 seconds                                     real mic, output held at zero
//   Live play    path.f32 seconds [limit]                             real mic, real sound
// Turns itself off regularly (15 s in every 60) to measure what it really achieves. Create a file called stop.txt to end it.
using System.Diagnostics;
using System.Numerics;
using System.Runtime;
using System.Runtime.InteropServices;
using Hum;
using NAudio.Wave;

/// <summary>What the user can change in settings.json, also while it runs.</summary>
sealed record Options(double WaitSeconds = 3, double QuietestHumDb = -67, double OnSeconds = 45, double OffSeconds = 15)
{
    static readonly System.Text.Json.JsonSerializerOptions Json = new() { ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true, PropertyNameCaseInsensitive = true };
    public static Options Read(string file)
    {
        var o = System.Text.Json.JsonSerializer.Deserialize<Options>(File.ReadAllText(file), Json) ?? new();
        return new(Math.Clamp(o.WaitSeconds, 2, 15), Math.Clamp(o.QuietestHumDb, -75, -50), Math.Clamp(o.OnSeconds, 10, 3600), Math.Clamp(o.OffSeconds, 0, 600));
    }
}

/// <summary>Quick test for the start of a hum: over the last few seconds, is nearly everything in one narrow pitch?</summary>
sealed class StartCheck
{
    const int Avg = 40, G = 79; readonly int W; readonly Complex[] z, t; readonly double half, need, quietest; int n, pos, since; Complex acc;
    public bool Heard;
    public StartCheck(double center, Options o)
    {
        double sec = o.WaitSeconds; W = (int)(sec * 50); z = new Complex[W]; t = new Complex[G * W]; quietest = o.QuietestHumDb;
        half = Math.Max(0.25, 1.6 / sec); need = sec <= 3 ? 0.9 : sec <= 5 ? 0.9 - (sec - 3) * 0.05 : Math.Max(0.7, 0.8 - (sec - 5) * 0.02);
        for (int g = 0; g < G; g++) for (int i = 0; i < W; i++) t[g * W + i] = Complex.FromPolarCoordinates(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (W - 1)), -2 * Math.PI * (34.3 + g * 0.05 - center) * i * Avg / Canceller.Fs);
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
    const int W = 500, Avg = 40; const double F0 = 34.3, Df = 0.05; const int G = 79;
    readonly Complex[] z = new Complex[W]; readonly Complex[] t = Table(center); int n, pos, since, run, miss; Complex acc;
    public bool On { get; private set; }
    public double Pitch, Share, LevelDb, QuietestDb = -67;
    public void Start() { if (!On) { On = true; miss = 0; } }
    static Complex[] Table(double c)
    {
        var t = new Complex[G * W];
        for (int g = 0; g < G; g++) for (int i = 0; i < W; i++) t[g * W + i] = Complex.FromPolarCoordinates(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (W - 1)), -2 * Math.PI * (F0 + g * Df - c) * i * Avg / Canceller.Fs);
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

/// <summary>48 kHz in and out around the 2 kHz canceller. Adds 2 samples at 2 kHz (1 ms) of delay.</summary>
sealed class Engine(float[] path, Settings s)
{
    /// <summary>Output that gives this level at the mic (dBFS rms), going by the pitch between 34.5 and 39 Hz the speaker plays strongest.</summary>
    public static double OutputFor(float[] path, double db)
    {
        double best = 1e-9;
        for (double f = 34.5; f <= 39; f += 0.25)
        {
            double re = 0, im = 0; for (int i = 0; i < path.Length; i++) { double a = 2 * Math.PI * f * i / Canceller.Fs; re += path[i] * Math.Cos(a); im -= path[i] * Math.Sin(a); }
            best = Math.Max(best, Math.Sqrt(re * re + im * im));
        }
        return Math.Pow(10, (db + 3.01) / 20) / best;
    }
    readonly double wakeLevel = Math.Min(0.25, OutputFor(path, -52));   // about as loud as the hum
    const int D = 24;
    public readonly Canceller Core = new([0f, .. path], s);     // the core itself accounts for one of the two samples
    readonly double[] a = new double[D], b = new double[D];
    double sa, sb; int k; float from, to;
    public readonly float[] MicLog = new float[2000 * 3700], OutLog = new float[2000 * 3700];
    public int Logged;

    // When to play. How the speaker reaches the mic changes within the hour, so before playing a 2 s tone about as loud as
    // the hum goes first. It wakes the subwoofer and shows its real strength and timing right now.
    public readonly HumCheck Hum = new(s.Center);
    volatile StartCheck start = new(s.Center, new Options()); double onFor = 45, offFor = 15;
    public void Use(Options o) { var c = new StartCheck(s.Center, o); start = c; Hum.QuietestDb = o.QuietestHumDb; Core.QuietestDb = o.QuietestHumDb - 1; onFor = o.OnSeconds; offFor = o.OffSeconds; }
    public bool KeepGoing { set => Core.RideBumps = value; }
    public bool Silent, Compare = true, NoMeasure; public int Wakes, Failed; public readonly List<string> Notes = [];
    int toneAt; double boost = 1, t, wanted, idle = 1e9, wake, rest; int trouble; bool known; Task<(Complex K, double Miss)>? job;
    readonly float[] now = [0f, 0f, .. path];                  // out log to mic log, kept up to date with what we measure
    readonly double cap0 = s.Cap; double total = 1; const double Tone = 2.0;

    (Complex, double) Measure(int start, float[] h)
    {
        const int Fs = Canceller.Fs, Pre = 6 * Fs, Len = 160, Hop = 40; int from = Math.Max(0, start - Pre), to = start + (int)((Tone + 0.4) * Fs);
        int L = (h.Length + 7) / 8 * 8; var rev = new float[L]; for (int i = 0; i < h.Length; i++) rev[L - 1 - i] = h[i];
        var own = new float[to - from]; for (int n = Math.Max(start, L); n < to; n++) own[n - from] = Dsp.Dot(rev, OutLog.AsSpan(n - L + 1, L));
        int N = (to - from - Len) / Hop; var tm = new double[N]; var M = new Complex[N]; var O = new Complex[N];
        for (int j = 0; j < N; j++)
        {
            tm[j] = (from + j * Hop + Len / 2 - start) / (double)Fs;
            for (int i = 0; i < Len; i++) { int n = from + j * Hop + i; var e = Complex.FromPolarCoordinates(1 - Math.Cos(2 * Math.PI * (i + .5) / Len), -2 * Math.PI * 36 * (n - start) / Fs) / Len; M[j] += MicLog[n] * e; O[j] += own[n - from] * e; }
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
    void Direct()
    {
        const double dt = 1.0 / Canceller.Fs;
        t += dt; idle = Core.Playing ? 0 : idle + dt;
        int tr = Core.Unheard + Core.Faults + Core.Howls; if (tr > trouble) { trouble = tr; known = NoMeasure; idle = 1e9; }
        wanted = Core.Bump && wake <= 0 ? 0 : Core.Wants || wake > 0 || rest > 0 ? wanted + dt : 0;       // a bump does not last this long
        bool allow = !Silent && t > 20 && (!Compare || offFor <= 0 || (t - 20) % (onFor + offFor) < onFor);      // 20 s to learn, then 45 s on, 15 s off
        if (wake <= 0 && rest <= 0 && job == null && allow && Hum.On && wanted > 1 && Logged > 12000 && (idle > 300 || !known)) { wake = Tone + 0.5; toneAt = Logged; Wakes++; }
        Core.Extra = 0;
        if (wake > 0)
        {
            wake -= dt; allow = false; idle = 0;
            double q = Tone + 0.5 - wake;
            if (wake <= 0) { int st = toneAt; var h = now.ToArray(); job = Task.Run(() => Measure(st, h)); }
            if (q < Tone) Core.Extra = Math.Min(cap0, boost * wakeLevel / total) * Math.Min(1, Math.Min(q, Tone - q) / 0.2) * Math.Sin(2 * Math.PI * 36 * q);
            if (Silent) { Core.Extra = 0; wake = 0; }
        }
        if (job is { IsCompleted: true })
        {
            var (K, miss) = job.IsFaulted ? (Complex.Zero, 9) : job.Result; job = null; rest = 2;
            bool good = miss < 0.35 && K.Magnitude is > 0.15 and < 7;
            Notes.Add($"measured at {t:F0} s: strength x{K.Magnitude:F2}, timing {K.Phase * 180 / Math.PI:F0} deg, unexplained {miss:F2}{(good ? "" : " - not used")}");
            if (good || NoMeasure)
            {
                if (!NoMeasure)
                {
                    Core.Adjust(K); total *= K.Magnitude; s.Cap = Math.Min(cap0, cap0 / total);
                    const int late = 14; double th = 2 * Math.PI * 36 * late / Canceller.Fs, b = -K.Imaginary / Math.Sin(th), a = K.Real - b * Math.Cos(th);
                    for (int i = now.Length - 1; i >= 0; i--) now[i] = (float)(a * now[i] + (i >= late ? b * now[i - late] : 0));
                }
                known = true; Failed = 0; boost = 1;
            }
            else if (miss > 3 || Core.Bump) known = false;                  // something else was making noise: try again later
            else { Failed++; known = false; boost = Math.Min(3, boost * Math.Clamp(1 / (K.Magnitude + 0.1), 1, 2)); }   // too faint: a little louder next time
        }
        if (rest > 0) rest -= dt;
        Core.Freeze = wake > 0 || job != null || rest > 0;
        if (Core.Freeze || !known || !Hum.On) allow = false;
        Core.Enabled = allow;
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
            if (Logged < MicLog.Length) { MicLog[Logged] = x; OutLog[Logged] = to; Logged++; }
            Direct();
            from = to; to = Core.Process(x); Hum.Push(Core.Clean);
            if (!Core.Freeze && !Core.Bump) { start.Push(Core.Clean); if (start.Heard) { start.Heard = false; Hum.Start(); } }
        }
        return outp;
    }
}

static class Program
{
    const int Rate = 48000;
    const double MaxLimit = 0.5, MaxAtMicDb = -44;   // never more than a little above the loudest hum we have seen (-51)
    [DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint f);
    static float[] Load(string f) => MemoryMarshal.Cast<byte, float>(File.ReadAllBytes(f)).ToArray();
    static double Num(string[] a, int i, double d) => a.Length > i ? double.Parse(a[i], System.Globalization.CultureInfo.InvariantCulture) : d;

    static double EnvNum(string n, double d) => double.TryParse(Environment.GetEnvironmentVariable(n), System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : d;   // offline experiments only

    [STAThread]
    static int Main(string[] args)
    {
        string mode = args[0]; var path = Load(args[1]);
        double most = Math.Min(MaxLimit, Engine.OutputFor(path, MaxAtMicDb)); Console.WriteLine($"output limited to {most:F3} of full");
        if (mode == "offline") return Offline(path, Load(args[2]), Load(args[3]), Num(args, 4, 0), Num(args, 5, 60), Math.Min(most, Num(args, 6, 0.4)), Num(args, 7, 0) > 0);
        if (mode != "muted" && mode != "play") return 2;
        bool muted = mode == "muted"; double seconds = Math.Min(3600, Num(args, 2, 60)); float limit = muted ? 0f : (float)Math.Min(most, Num(args, 3, 0.4));
        var e = new Engine(path, new Settings { Cap = muted ? most : limit }); e.Silent = muted;
        SetThreadExecutionState(0x80000001); GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
        string stopFile = Path.GetFullPath("stop.txt"); if (File.Exists(stopFile)) { Console.WriteLine("stop.txt exists, not starting"); return 2; }

        // run a throwaway copy first, so nothing has to be loaded while sound is running
        var warm = new Engine(path, new Settings()); var rnd = new Random(1);
        for (int n = 0; n < 3 * Rate; n++) warm.Step((float)(0.01 * Math.Sin(2 * Math.PI * 36.5 * n / Rate) + 1e-4 * rnd.NextDouble()));
        GC.Collect();

        long samples = 0, next = -1; int jumps = 0, slow = 0; double worst = 0, loudFor = 0; bool tooLoud = false; string? why = null;
        using var dev = AsioDevice.Open("Focusrite USB ASIO");
        dev.InitDuplex(new AsioDuplexOptions
        {
            InputChannels = [0], OutputChannels = [0, 1], SampleRate = Rate,
            Processor = (in AsioProcessBuffers b) =>
            {
                long t0 = Stopwatch.GetTimestamp();
                if (next >= 0 && b.SamplePosition != next) jumps++;
                next = b.SamplePosition + b.Frames;
                var i = b.GetInput(0); var l = b.GetOutput(0); var r = b.GetOutput(1);
                for (int n = 0; n < i.Length; n++) l[n] = r[n] = Math.Clamp(e.Step(i[n]), -limit, limit);
                // whatever the reason, never keep playing into a very loud low tone
                loudFor = e.Core.Playing && e.Core.MicDb > -40 ? loudFor + (double)i.Length / Rate : 0;
                if (loudFor > 0.5) tooLoud = true;
                if (tooLoud) e.Silent = true;
                samples += i.Length; double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                if (samples > Rate) { worst = Math.Max(worst, ms); if (ms > 700.0 * i.Length / Rate) slow++; }   // the first second does not count
            }
        });
        dev.DriverResetRequest += (_, _) => why ??= "the driver settings changed";
        dev.ResyncOccurred += (_, _) => why ??= "the sound card lost its timing";
        dev.Stopped += (_, x) => { if (x.Exception != null) why ??= x.Exception.Message; };
        dev.Start();
        Console.WriteLine($"{DateTime.Now:HH:mm:ss} {(muted ? "MUTED" : "PLAYING, limit " + limit)}, block {dev.FramesPerBuffer}, {seconds} s");
        int noted = 0; DateTime seen = default; double lastLook = -9; bool everPlayed = false; double lastPrint = 0;
        while (why == null && samples < seconds * Rate)
        {
            Thread.Sleep(50); double t = samples / (double)Rate;
            everPlayed |= e.Core.Playing;
            if (jumps > 0) why = "sound was dropped";
            if (tooLoud) why = "too loud at the pillow";
            if (e.Core.Stopped) why = "safety check: it was making things louder";
            if (e.Core.Unheard >= 3) why = "the subwoofer is not reaching the mic";
            if (t - lastLook >= 1)
            {
                lastLook = t; var file = new FileInfo("settings.json");
                if (file.Exists && file.LastWriteTimeUtc != seen)
                    try { var o = Options.Read(file.FullName); e.Use(o); seen = file.LastWriteTimeUtc; Console.WriteLine($"        settings: wait {o.WaitSeconds} s, quietest {o.QuietestHumDb} dB, {o.OnSeconds} s on / {o.OffSeconds} s off"); }
                    catch (IOException) { }                                     // still being saved, look again in a second
                    catch (Exception x) { seen = file.LastWriteTimeUtc; Console.WriteLine($"        settings.json has a mistake, keeping the old settings: {x.Message}"); }
            }
            if (e.Failed >= 4) why = "could not measure the subwoofer";
            if (File.Exists(stopFile)) why = "stop.txt";
            while (noted < e.Notes.Count) Console.WriteLine("        " + e.Notes[noted++]);
            if (t - lastPrint >= 5)
            {
                lastPrint = t;
                Console.WriteLine($"{t,5:F0} s  {(e.Core.Playing ? "ON " : "off")}  at the mic {e.Core.MicDb,6:F1}  hum without us {e.Core.HumDb,6:F1}  expected change {e.Core.PredictedDb,6:F1} dB  trips {e.Core.Trips} faults {e.Core.Faults} unheard {e.Core.Unheard} howls {e.Core.Howls} bumps {e.Core.Bumps} wakes {e.Wakes} {(e.Hum.On ? "HUM" : "no hum")} {e.Hum.Pitch:F1} Hz {100 * e.Hum.Share:F0}%");
            }
        }
        e.Silent = true; Thread.Sleep(300); dev.Stop();
        Console.WriteLine($"{DateTime.Now:HH:mm:ss} ended: {why ?? "time is up"}. dropped {jumps}, slow blocks {slow}, slowest block {worst:F2} ms of {1000.0 * dev.FramesPerBuffer / Rate:F2}, played {everPlayed}");
        string tag = $"live-{DateTime.Now:yyyy-MM-dd-HHmm}-{mode}";
        File.WriteAllBytes(tag + "-mic.f32", MemoryMarshal.AsBytes(e.MicLog.AsSpan(0, e.Logged)).ToArray());
        File.WriteAllBytes(tag + "-out.f32", MemoryMarshal.AsBytes(e.OutLog.AsSpan(0, e.Logged)).ToArray());
        return why == null ? 0 : 1;
    }

    // With sleepy = 1 the subwoofer is asleep until it gets more than 18% for a moment.
    // The same engine at 48 kHz against the measured room: checks filters, delays and signs before any sound is made.
    static int Offline(float[] path, float[] room, float[] hum, double start, double seconds, double limit, bool sleepy)
    {
        var e = new Engine(path, new Settings { Cap = limit, Forget = EnvNum("HUM_FORGET", new Settings().Forget), Load = EnvNum("HUM_LOAD", new Settings().Load) }) { Compare = false, KeepGoing = Environment.GetEnvironmentVariable("HUM_NOBUMP") == null, NoMeasure = Environment.GetEnvironmentVariable("HUM_NOMEASURE") != null }; double strong = 0; bool awake = !sleepy; int N = (int)(seconds * Rate), s0 = (int)(start * 2000);
        if (Environment.GetEnvironmentVariable("HUM_WAIT") is { } hw) e.Use(new Options(double.Parse(hw)));
        var u = new float[N]; var clock = Stopwatch.StartNew(); double worst = 0, peak = 0; int loud = 0, wokeAt = 0;
        for (int n = 0; n < N; n++)
        {
            int q = s0 + n / 24; float f = n % 24 / 24f, x = hum[q] * (1 - f) + hum[q + 1] * f;
            if (!awake && n > 0) { strong = Math.Max(strong * 0.9999, Math.Abs(u[n - 1])); if (strong > 0.18 && ++loud > Rate / 2) { awake = true; wokeAt = n; Console.WriteLine($"subwoofer woke at {n / (double)Rate:F1} s"); } }
            for (int k = 1, j = n - 24; k < room.Length && j >= wokeAt && awake; k++, j -= 24) x += room[k] * u[j];
            long c0 = Stopwatch.GetTimestamp(); u[n] = e.Step(x);
            worst = Math.Max(worst, Stopwatch.GetElapsedTime(c0).TotalMilliseconds); peak = Math.Max(peak, Math.Abs(u[n]));
        }
        foreach (var z in e.Notes) Console.WriteLine("   " + z);
        File.WriteAllBytes("live-offline-mic.f32", MemoryMarshal.AsBytes(e.MicLog.AsSpan(0, e.Logged)).ToArray());
        Console.WriteLine($"offline {seconds} s took {clock.Elapsed.TotalSeconds:F1} s, slowest single step {worst:F2} ms, peak out {peak:F2}, trips {e.Core.Trips} faults {e.Core.Faults} unheard {e.Core.Unheard} howls {e.Core.Howls} bumps {e.Core.Bumps} wakes {e.Wakes} stopped {e.Core.Stopped}");
        return 0;
    }
}
