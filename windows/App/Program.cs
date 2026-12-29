// The window. It starts the canceller (Live.dll) as a separate program, shows what it reports and sends it commands.
// If this window closes or crashes, the canceller notices and goes silent.
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace HumApp;

static class Look
{
    public static SolidColorBrush B(string hex) { var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)); b.Freeze(); return b; }
    public static readonly Brush Back = B("#15181C"), Panel = B("#1F242A"), Line = B("#39414A"), Text = B("#E9EDF1"), Dim = B("#A3AEB9"),
        Go = B("#2F8F6B"), Stop = B("#C4473A"), Plain = B("#2C333B"), Mic = B("#F0B45A"), Without = B("#7FA6D6"), On = B("#24463C");
}

/// <summary>The last two minutes: what the mic hears, and the hum as it would be without us.</summary>
sealed class Chart : FrameworkElement
{
    const double Span = 120, Lo = -90, Hi = -40;
    public readonly List<(double T, double Mic, double Without, bool On)> Data = [];
    public void Add(double t, double mic, double without, bool on)
    {
        if (Data.Count > 0 && t < Data[^1].T) Data.Clear();
        Data.Add((t, mic, without, on)); Data.RemoveAll(d => d.T < t - Span); InvalidateVisual();
    }
    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight, end = Data.Count > 0 ? Data[^1].T : 0; const double left = 34;
        double X(double t) => left + (w - left) * (1 - (end - t) / Span); double Y(double v) => h * (Hi - Math.Clamp(v, Lo, Hi)) / (Hi - Lo);
        for (int i = 1; i < Data.Count; i++) if (Data[i].On) dc.DrawRectangle(Look.On, null, new Rect(X(Data[i - 1].T), 0, Math.Max(0.5, X(Data[i].T) - X(Data[i - 1].T) + 0.5), h));
        var pen = new Pen(Look.Line, 1); double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        for (int v = -80; v <= -50; v += 10)
        {
            dc.DrawLine(pen, new(left, Y(v)), new(w, Y(v)));
            var ft = new FormattedText(v.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 12, Look.Dim, dpi); dc.DrawText(ft, new(left - 8 - ft.Width, Y(v) - ft.Height / 2));
        }
        void Curve(Func<(double T, double Mic, double Without, bool On), double> f, Brush b, double thick)
        {
            if (Data.Count < 2) return;
            var g = new StreamGeometry(); using (var c = g.Open()) { c.BeginFigure(new(X(Data[0].T), Y(f(Data[0]))), false, false); foreach (var d in Data.Skip(1)) c.LineTo(new(X(d.T), Y(f(d))), true, false); }
            dc.PushClip(new RectangleGeometry(new Rect(left, 0, Math.Max(0, w - left), h))); dc.DrawGeometry(null, new Pen(b, thick), g); dc.Pop();
        }
        Curve(d => d.Without, Look.Without, 1.5); Curve(d => d.Mic, Look.Mic, 2);
    }
}

/// <summary>One line a minute in hum-log.csv: when, how warm it is outside, how loud the hum is without us, and its pitch.</summary>
sealed class HumLog(string file, string place)
{
    public const string Head = "time,outside_temp_F,hum_on,hum_dB_without_canceling,at_mic_dB,pitch_Hz,other_hums_Hz,note";
    readonly List<(double Without, double Mic, double Pitch, bool Hum)> min = []; readonly HashSet<string> others = []; readonly List<string> waiting = []; DateTime minute; double? temp; DateTime tempAt, asked;
    static readonly HttpClient web = new() { Timeout = TimeSpan.FromSeconds(20) };
    public void Add(double without, double mic, double pitch, bool hum, string also)
    {
        var now = DateTime.Now; var m = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0);
        if (m != minute) { if (min.Count > 100) Write(); min.Clear(); others.Clear(); minute = m; if (now - asked > TimeSpan.FromMinutes(10)) { asked = now; _ = Ask(); } }
        min.Add((without, mic, pitch, hum)); if (also != "") others.Add(also);
    }
    static string S(double v) => v.ToString("0.0", CultureInfo.InvariantCulture);
    void Write()
    {
        double Mid(Func<(double Without, double Mic, double Pitch, bool Hum), double> f) { var a = min.Select(f).Order().ToArray(); return a[a.Length / 2]; }      // the middle value: bumps do not count
        bool on = min.Count(v => v.Hum) * 2 > min.Count; string t = temp is { } c && DateTime.Now - tempAt < TimeSpan.FromMinutes(45) ? S(c) : "";
        waiting.Add($"{minute:yyyy-MM-dd HH:mm},{t},{(on ? "yes" : "no")},{S(Mid(v => v.Without))},{S(Mid(v => v.Mic))},{(on ? S(Mid(v => v.Pitch)) : "")},{string.Join(" / ", others.Take(3))},");
        try { bool fresh = !File.Exists(file); File.AppendAllText(file, (fresh ? Head + "\n" : "") + string.Join("\n", waiting) + "\n"); waiting.Clear(); }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }         // open in Excel: try again next minute
    }
    async Task Ask()       // only when weather.json gives a place
    {
        try
        {
            if (!File.Exists(place)) return; var j = JsonDocument.Parse(File.ReadAllText(place)).RootElement; FormattableString q = $"https://api.open-meteo.com/v1/forecast?latitude={j.GetProperty("latitude").GetDouble()}&longitude={j.GetProperty("longitude").GetDouble()}&current=temperature_2m&temperature_unit=fahrenheit";
            var a = JsonDocument.Parse(await web.GetStringAsync(FormattableString.Invariant(q))).RootElement; temp = a.GetProperty("current").GetProperty("temperature_2m").GetDouble(); tempAt = DateTime.Now;
        }
        catch (Exception) { }          // no internet: leave it empty, the rest of the log goes on
    }
}

sealed class MainWindow : Window
{
    HumLog? humLog;
    readonly string root; readonly string[] demo; Process? live; string stoppedWhy = ""; bool paused, listenOnly, stopping;
    readonly TextBlock title = T(30, Look.Text, FontWeights.SemiBold), detail = T(15, Look.Dim), micText = T(15, Look.Mic), withoutText = T(15, Look.Without), left = T(13, Look.Dim), saved = T(13, Look.Dim);
    readonly Button main = Btn("Start", Look.Go, 22), pause = Btn("Pause", Look.Plain, 16);
    readonly CheckBox only = new() { Content = "Listen only, never play sound", Foreground = Look.Text, FontSize = 14, VerticalContentAlignment = VerticalAlignment.Center, MinHeight = 32 };
    readonly Chart chart = new() { Height = 170 }; readonly DispatcherTimer save = new() { Interval = TimeSpan.FromMilliseconds(500) };
    readonly List<(string Key, Slider S)> sliders = []; double micAvg = double.NaN, withoutAvg = double.NaN;

    static TextBlock T(double size, Brush b, FontWeight? w = null) => new() { FontSize = size, Foreground = b, FontWeight = w ?? FontWeights.Normal, TextWrapping = TextWrapping.Wrap };
    static Button Btn(string text, Brush back, double size)
    {
        var border = new FrameworkElementFactory(typeof(Border), "b"); border.SetValue(Border.CornerRadiusProperty, new CornerRadius(8)); border.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding("Background") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent }); border.SetValue(Border.BorderThicknessProperty, new Thickness(2)); border.SetValue(Border.BorderBrushProperty, Brushes.Transparent);
        var c = new FrameworkElementFactory(typeof(ContentPresenter)); c.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center); c.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center); border.AppendChild(c);
        var tpl = new ControlTemplate(typeof(Button)) { VisualTree = border };
        var over = new Trigger { Property = IsMouseOverProperty, Value = true }; over.Setters.Add(new Setter(OpacityProperty, 0.88)); tpl.Triggers.Add(over);
        var focus = new Trigger { Property = IsKeyboardFocusedProperty, Value = true }; focus.Setters.Add(new Setter(Border.BorderBrushProperty, Look.Text, "b")); tpl.Triggers.Add(focus);
        var off = new Trigger { Property = IsEnabledProperty, Value = false }; off.Setters.Add(new Setter(OpacityProperty, 0.4)); tpl.Triggers.Add(off);
        return new() { Content = text, Background = back, Foreground = Brushes.White, FontSize = size, FontWeight = FontWeights.SemiBold, Template = tpl, FocusVisualStyle = null, Cursor = Cursors.Hand };
    }

    public MainWindow(string root, string[] demo)
    {
        if (demo.Length == 0) humLog = new(Path.Combine(root, "hum-log.csv"), Path.Combine(root, "weather.json"));
        this.root = root; this.demo = demo; Title = demo.Length > 0 ? "Hum canceller (demo, no sound)" : "Hum canceller"; Width = 600; Height = Math.Min(850, SystemParameters.WorkArea.Height); MinWidth = 480; MinHeight = 560; Background = Look.Back; FontFamily = new("Segoe UI"); WindowStartupLocation = WindowStartupLocation.CenterScreen; UseLayoutRounding = true;
        var page = new StackPanel { Margin = new Thickness(24, 20, 24, 20) };
        title.SetValue(AutomationProperties.LiveSettingProperty, AutomationLiveSetting.Polite); page.Children.Add(title); detail.Margin = new(0, 4, 0, 16); detail.MinHeight = 42; page.Children.Add(detail);
        var row = new Grid(); row.ColumnDefinitions.Add(new() { Width = new(2, GridUnitType.Star) }); row.ColumnDefinitions.Add(new() { Width = new(12) }); row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        main.Height = pause.Height = 72; Grid.SetColumn(pause, 2); row.Children.Add(main); row.Children.Add(pause); page.Children.Add(row);
        only.Margin = new(0, 8, 0, 12); page.Children.Add(only);
        var legend = new WrapPanel { Margin = new(0, 4, 0, 6) }; micText.Margin = new(0, 0, 24, 0); legend.Children.Add(micText); legend.Children.Add(withoutText); page.Children.Add(legend); page.Children.Add(chart);
        var cap = T(13, Look.Dim); cap.Text = "Hum level in dB over the last two minutes. Green background: canceling."; cap.Margin = new(0, 6, 0, 2); page.Children.Add(cap); page.Children.Add(left);
        var set = new StackPanel { Margin = new(16, 12, 16, 12) }; page.Children.Add(new Border { Background = Look.Panel, CornerRadius = new(8), Margin = new(0, 14, 0, 0), Child = set });
        AddSlider(set, "loudestDb", "Loudest it may play", -62, -44, 1, -48, v => v <= -58 ? "very soft" : v <= -53 ? "soft" : v <= -48 ? "normal" : "strong");
        AddSlider(set, "maxRiseDbPerSecond", "How fast it may get louder", 1, 12, 1, 4, v => $"{v:0} dB per second");
        AddSlider(set, "waitSeconds", "Hear the hum this long before starting", 2, 15, 1, 3, v => $"{v:0} seconds");
        AddSlider(set, "offSeconds", "Pause for comparing, each minute", 0, 15, 5, 15, v => v == 0 ? "off" : $"{v:0} seconds");
        saved.MinHeight = 18; set.Children.Add(saved);
        Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = page };
        main.Click += (_, _) => { if (again.IsEnabled) { again.Stop(); stoppedWhy = ""; Idle(); } else if (live == null) Start(); else StopLive(); }; again.Tick += (_, _) => { again.Stop(); bool pz = againPaused; Start(); if (pz && live != null && !listenOnly) { paused = true; Send("pause"); pause.Content = "Resume"; } }; pause.Click += (_, _) => { paused = !paused; Send(paused ? "pause" : "resume"); pause.Content = paused ? "Resume" : "Pause"; };
        save.Tick += (_, _) => { save.Stop(); SaveSettings(); };
        PreviewKeyDown += (_, a) => { if (a.Key != Key.Escape) return; if (again.IsEnabled) { again.Stop(); stoppedWhy = ""; Idle(); a.Handled = true; } else if (live != null) { StopLive(); a.Handled = true; } };
        Closed += (_, _) => { again.Stop(); Kill(); }; Idle();
    }

    void AddSlider(Panel p, string key, string name, double lo, double hi, double step, double def, Func<double, string> show)
    {
        double v = def; try { var m = Regex.Match(File.ReadAllText(Path.Combine(root, "settings.json")), $"\"{key}\"\\s*:\\s*(-?[\\d.]+)"); if (m.Success) v = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture); } catch (IOException) { }
        var g = new Grid { Margin = new(0, 2, 0, 2) }; g.ColumnDefinitions.Add(new()); g.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); g.RowDefinitions.Add(new()); g.RowDefinitions.Add(new());
        var a = T(14, Look.Text); a.Text = name; var b = T(14, Look.Dim); Grid.SetColumn(b, 1);
        var s = new Slider { Minimum = lo, Maximum = hi, TickFrequency = step, IsSnapToTickEnabled = true, SmallChange = step, LargeChange = step, Value = v, Margin = new(0, 4, 0, 6) }; AutomationProperties.SetName(s, name); Grid.SetRow(s, 1); Grid.SetColumnSpan(s, 2);
        b.Text = show(s.Value); s.ValueChanged += (_, _) => { b.Text = show(s.Value); saved.Text = ""; save.Stop(); save.Start(); };
        g.Children.Add(a); g.Children.Add(b); g.Children.Add(s); p.Children.Add(g); sliders.Add((key, s));
    }
    void SaveSettings()     // changes only the numbers, so the explanations in the file stay
    {
        try
        {
            string f = Path.Combine(root, "settings.json"), text = File.ReadAllText(f);
            foreach (var (key, s) in sliders) text = Regex.Replace(text, $"(\"{key}\"\\s*:\\s*)-?[\\d.]+", m => m.Groups[1].Value + s.Value.ToString("0.##", CultureInfo.InvariantCulture));
            File.WriteAllText(f, text); saved.Text = "Saved.";
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { saved.Text = "Could not save: " + x.Message; }
    }

    void Idle()
    {
        live = null; paused = stopping = false; main.Content = "Start"; main.Background = Look.Go; main.IsEnabled = true; pause.Content = "Pause"; pause.IsEnabled = false; only.IsEnabled = true; micText.Text = withoutText.Text = left.Text = "";
        title.Text = "Off"; detail.Text = stoppedWhy.Length > 0 ? stoppedWhy : "Nothing is playing. Press Start to listen for the hum.";
    }
    // A hiccup of the sound card, or one very loud moment, should not end the night: start again, softly as always. Three times an hour at most.
    static readonly string[] Passing = ["sound was dropped", "the driver settings changed", "the sound card lost its timing", "too loud at the pillow", "the subwoofer is not reaching the mic", "safety check: it was making things louder"];
    readonly DispatcherTimer again = new(); readonly List<DateTime> restarts = []; string ended = ""; bool againPaused;
    void Ended(bool wasPaused)
    {
        Idle(); restarts.RemoveAll(x => x < DateTime.Now.AddHours(-1)); if (ended.StartsWith("it could not make")) title.Text = "Could not reduce the hum"; if (!Passing.Contains(ended) || restarts.Count >= 3) return;
        restarts.Add(DateTime.Now); againPaused = wasPaused; int wait = ended.StartsWith("too loud") || ended.StartsWith("the subwoofer") || ended.StartsWith("safety") ? 60 : 5; again.Interval = TimeSpan.FromSeconds(wait); again.Start();
        title.Text = "Starting again"; detail.Text = $"It stopped for a moment: {ended}. It continues in {wait} seconds."; main.Content = "Stop"; main.Background = Look.Stop; only.IsEnabled = false;
    }
    static string FindDotnet()
    {
        foreach (var d in new[] { Environment.GetEnvironmentVariable("DOTNET_ROOT"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet") }) if (d != null && File.Exists(Path.Combine(d, "dotnet.exe"))) return Path.Combine(d, "dotnet.exe");
        return "dotnet";
    }
    static string? Newest(string root, params string[] names) => names.Select(n => Path.Combine(root, n)).FirstOrDefault(File.Exists);
    void Start()
    {
        stoppedWhy = ended = ""; listenOnly = only.IsChecked == true; chart.Data.Clear(); chart.InvalidateVisual(); micAvg = withoutAvg = double.NaN;
        string? dll = Newest(root, @"HumCanceller\Live\bin\Release\net10.0-windows\Live.dll", @"Live\bin\Release\net10.0-windows\Live.dll"), path = Newest(root, "path4-all.f32", "path-all.f32");
        if (dll == null || path == null) { stoppedWhy = dll == null ? "The canceller program is missing. Build it first." : "The subwoofer has not been measured yet."; Idle(); return; }
        var si = new ProcessStartInfo(FindDotnet()) { WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        string[] args = demo.Length > 0 ? [dll, "demo", path, "0", "0.5", .. demo] : [dll, listenOnly ? "muted" : "play", path, "0", "0.5"]; foreach (var a in args) si.ArgumentList.Add(a);
        si.Environment["HUM_UI"] = "1";
        Process p; try { p = Process.Start(si)!; } catch (Exception x) { stoppedWhy = "Could not start: " + x.Message; Idle(); return; }
        live = p; string lastError = ""; var log = Path.Combine(root, $"live-window-{DateTime.Now:yyyy-MM-dd-HHmm}.txt");
        p.OutputDataReceived += (_, a) => { if (a.Data == null) return; if (a.Data.StartsWith('@')) Dispatcher.BeginInvoke(() => { if (live == p) Show(a.Data[1..]); }); else try { File.AppendAllText(log, a.Data + "\n"); } catch (IOException) { } };
        p.ErrorDataReceived += (_, a) => { if (!string.IsNullOrWhiteSpace(a.Data) && lastError == "") lastError = a.Data; };
        p.EnableRaisingEvents = true; p.Exited += (_, _) => Dispatcher.BeginInvoke(() => { if (live != p) return; if (stoppedWhy == "") stoppedWhy = lastError != "" ? "It stopped: " + lastError : "It stopped."; Ended(paused); });
        p.BeginOutputReadLine(); p.BeginErrorReadLine();
        main.Content = "Stop"; main.Background = Look.Stop; pause.IsEnabled = !listenOnly; only.IsEnabled = false; title.Text = "Starting"; detail.Text = "Opening the sound card.";
    }
    void Send(string s) { try { live?.StandardInput.WriteLine(s); live?.StandardInput.Flush(); } catch (Exception x) when (x is IOException or InvalidOperationException) { } }
    async void StopLive()
    {
        if (live is not { } p || stopping) return; stopping = true; main.IsEnabled = pause.IsEnabled = false; title.Text = "Stopping"; Send("stop");
        await Task.Delay(3000); if (live == p) { try { p.Kill(); } catch (InvalidOperationException) { } }       // it did not listen: end it
    }
    void Kill() { if (live is not { } p) return; Send("stop"); try { if (!p.WaitForExit(2500)) p.Kill(); } catch (InvalidOperationException) { } }

    void Show(string json)
    {
        JsonElement j; try { j = JsonDocument.Parse(json).RootElement; } catch (JsonException) { return; }
        if (j.TryGetProperty("ended", out var why)) { string w = ended = why.GetString()!; stoppedWhy = w == "stopped by you" ? "You stopped it. Nothing is playing." : $"It stopped by itself: {w}."; return; }
        if (stopping) return;
        double N(string k) => j.GetProperty(k).GetDouble(); double mic = N("mic"), without = N("without"); bool playing = j.GetProperty("playing").GetBoolean(); string state = j.GetProperty("state").GetString()!;
        chart.Add(N("t"), mic, without, playing);
        double k = 0.08; if (playing) { micAvg = double.IsNaN(micAvg) ? mic : micAvg + k * (mic - micAvg); withoutAvg = double.IsNaN(withoutAvg) ? without : withoutAvg + k * (without - withoutAvg); } else micAvg = withoutAvg = double.NaN;
        micText.Text = $"At the mic: {mic:0} dB"; withoutText.Text = $"Hum without canceling: {without:0} dB"; left.Text = "Runs until you press Stop.";
        double less = withoutAvg - micAvg; string pitch = $"{N("pitch"):0.0} Hz", also = j.TryGetProperty("also", out var al) ? al.GetString() ?? "" : "";
        if (N("t") > 12) humLog?.Add(without, mic, N("pitch"), j.GetProperty("hum").GetBoolean(), also);
        (title.Text, detail.Text) = state switch
        {
            "learning" => ("Getting ready", "Getting to know the room. This takes 5 seconds."),
            "listening" when also != "" => ("Canceling", $"Canceling a hum at {also} Hz. The main hum is off."),
            "listening" => ("Noise cancellation on", "No hum right now, so nothing is playing. It starts by itself."),
            "hum" => ("Hum heard", $"Around {pitch}. Getting ready to cancel it."),
            "measuring" => ("Checking the subwoofer", "Playing one short, soft low tone."),
            "canceling" => ("Canceling", less >= 1 ? $"About {less:0} dB quieter at the mic (estimate). Hum around {pitch}{(also != "" ? $", also canceling {also} Hz" : "")}." : $"Starting softly. Hum around {pitch}."),
            "comparing" => ("Noise cancellation on", "Silent for a moment, for a check or until a loud noise is over."),
            "paused" => ("Paused", "Still listening, but nothing is playing."),
            "muted" => ("Listening only", j.GetProperty("hum").GetBoolean() ? $"Hum heard, around {pitch}. Nothing is playing." : "No hum right now. Nothing is playing."),
            _ => ("Stopping", "")
        };
    }
}

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        using var one = new Mutex(true, "HumCancellerWindow" + (args.Length > 0 ? "Demo" : ""), out bool first); if (!first) { MessageBox.Show("The hum canceller is already open."); return; }
        string root = AppContext.BaseDirectory; while (!File.Exists(Path.Combine(root, "settings.json"))) { var up = Directory.GetParent(root); if (up == null) { MessageBox.Show("settings.json was not found."); return; } root = up.FullName; }
        new Application().Run(new MainWindow(root, args));      // with arguments (room.f32 hum.f32 startSec) it is a demo without sound
    }
}
