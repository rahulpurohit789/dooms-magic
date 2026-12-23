using System.Windows.Threading;
using NAudio.Wave;

namespace DoomsMagic;

// Times a launch from the moment Windows created the process. With --startup-report <file> Doom's Magic writes the
// stages and what preparing speech costs to that file once it is idle, then quits.
static class StartupTimer
{
    static readonly Stopwatch clock = Stopwatch.StartNew();
    static double offset;
    static bool drawn;
    public static readonly StartupReport Report = new();

    static string? File => Program.Option("--startup-report");

    /// Milliseconds since Windows created this process.
    public static double Now => offset + clock.Elapsed.TotalMilliseconds;

    public static void Begin()
    {
        try
        {
            using var self = Process.GetCurrentProcess();
            offset = (DateTime.Now - self.StartTime).TotalMilliseconds - clock.Elapsed.TotalMilliseconds;
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
        Mark("Main entered");
    }

    public static void Mark(string stage) => Report.Mark(stage, Now);

    /// Marks the first window Windows draws and the first idle moment after it.
    public static void Watch(Application app, Bar bar)
    {
        foreach (Window window in app.Windows) window.ContentRendered += Rendered;
        void Rendered(object? sender, EventArgs e)
        {
            if (drawn) return;
            drawn = true;
            Mark(sender is AccessSetup ? "first window drawn (first run)" : "mark drawn");
            app.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
            {
                Mark("idle");
                if (File is { } path) _ = Finish(app, bar, path);
            });
        }
    }

    static async Task<double> Time(Func<Task> step)
    {
        var watch = Stopwatch.StartNew();
        await step();
        return watch.Elapsed.TotalMilliseconds;
    }

    // What the first press of the microphone button waits for, one part at a time.
    static async Task Finish(Application app, Bar bar, string path)
    {
        try
        {
            var watch = Stopwatch.StartNew();
            string? model = LocalSpeech.Model();
            bool installed = model != null && System.IO.File.Exists(model) && LocalProcess.Whisper.Executable() != null;
            Report.Note("speech: find model and decoder", watch.Elapsed.TotalMilliseconds);
            if (installed)
            {
                // The same preparation the first press of the microphone button waits for, started now unless already running.
                double asked = Now;
                await bar.Session.WarmUpSpeech(model!);
                Mark("speech ready");
                Report.Note("speech: wait from idle to speech ready", Now - asked);
                try { Report.Note("speech: start and end whisper-cli -h", await Time(() => LocalProcess.Whisper.Run(new[] { "-h" }))); }
                catch (UserIssue issue) { Report.Note("speech: whisper-cli -h · " + issue.Message); }
                Report.Note("speech: one more decode, 1 s of silence", await Time(() => LocalSpeech.Transcribe(new float[16000], 16000, model!)));
            }
            else Report.Note("speech: Whisper is not installed beside this Doom's Magic");
            if (MicrophoneAccess.Live.HasCaptureDevice())
                Report.Note("speech: open and close the microphone", await Time(() => Task.Run(() =>
                {
                    using var input = new WaveInEvent { WaveFormat = new WaveFormat(16000, 16, 1), BufferMilliseconds = 30 };
                    input.StartRecording();
                    input.StopRecording();
                })));
            else Report.Note("speech: no capture device here");
            Report.Note($"microphone: {MicrophoneAccess.Current()} ({MicrophoneAccess.Read()})");
        }
        catch (Exception e) { Report.Note("report: " + e.Message); }
        System.IO.File.WriteAllText(path, Report.Format());
        app.Shutdown();
    }
}
