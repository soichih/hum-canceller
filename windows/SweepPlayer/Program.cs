// SweepPlayer in.f32 out.f32 [limit] : plays a mono 48 kHz float file through the Focusrite ASIO driver while recording input 1.
// out[n] was recorded in the same buffer in which in[n] was handed over. Output is capped at 10% unless a limit is given, never above 50%.
using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.Wave;

static class Program
{
    const int Rate = 48000;

    [STAThread]
    static int Main(string[] args)
    {
        float limit = args.Length > 2 ? Math.Min(0.5001f, float.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture)) : 0.1001f;
        float[] signal = MemoryMarshal.Cast<byte, float>(File.ReadAllBytes(args[0])).ToArray();
        if (signal.Any(v => !float.IsFinite(v) || Math.Abs(v) > limit)) { Console.Error.WriteLine("Signal is over the level limit."); return 2; }
        var recorded = new float[signal.Length];
        int pos = 0, calls = 0, jumps = 0, slow = 0, resync = 0; long next = -1; double worst = 0; bool reset = false; Exception? fault = null;
        using var done = new ManualResetEventSlim();
        using var dev = AsioDevice.Open("Focusrite USB ASIO");
        dev.InitDuplex(new AsioDuplexOptions
        {
            InputChannels = [0], OutputChannels = [0, 1], SampleRate = Rate,
            Processor = (in AsioProcessBuffers b) =>
            {
                long t0 = Stopwatch.GetTimestamp();
                if (next >= 0 && b.SamplePosition != next) jumps++;
                next = b.SamplePosition + b.Frames; calls++;
                int n = Math.Min(b.Frames, signal.Length - pos);
                if (n > 0)
                {
                    b.GetInput(0)[..n].CopyTo(recorded.AsSpan(pos));
                    signal.AsSpan(pos, n).CopyTo(b.GetOutput(0)); signal.AsSpan(pos, n).CopyTo(b.GetOutput(1));
                    pos += n;
                }
                else done.Set();
                double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds; worst = Math.Max(worst, ms); if (ms > 0.5 * 1000.0 * b.Frames / Rate) slow++;
            }
        });
        dev.ResyncOccurred += (_, _) => resync++;
        dev.DriverResetRequest += (_, _) => reset = true;
        dev.Stopped += (_, e) => { fault = e.Exception; done.Set(); };
        dev.Start();
        bool ok = done.Wait(TimeSpan.FromSeconds(signal.Length / (double)Rate + 5));
        dev.Stop();
        File.WriteAllBytes(args[1], MemoryMarshal.AsBytes(recorded.AsSpan(0, pos)).ToArray());
        Console.WriteLine($"rate={dev.CurrentSampleRate} block={dev.FramesPerBuffer} inlat={dev.InputLatencySamples} outlat={dev.OutputLatencySamples} calls={calls} jumps={jumps} slow={slow} worstms={worst:F2} resync={resync} reset={reset} played={pos}/{signal.Length}");
        if (fault != null) Console.Error.WriteLine(fault.Message);
        return ok && fault == null && pos == signal.Length ? 0 : 3;
    }
}
