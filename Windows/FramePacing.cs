using System.Windows.Threading;

namespace DoomsMagic;

/// Measures how evenly frames arrive, and how long the interface thread keeps a
/// waiting message, while one transition runs. Start it, let the motion play, stop it.
sealed class FramePacing
{
    readonly FrameProbe probe;
    readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    readonly Thread watchdog;
    TimeSpan shown = TimeSpan.MinValue;
    volatile bool running = true, paused;

    FramePacing(string name)
    {
        probe = new(name);
        CompositionTarget.Rendering += Frame;
        watchdog = new Thread(Watch) { IsBackground = true, Name = "Doom's Magic stall watchdog" };
        watchdog.Start();
    }

    public static FramePacing Start(string name) => new(name);

    void Frame(object? sender, EventArgs args)
    {
        // Rendering can be raised more than once for a frame. Count each frame once, at the time it arrived.
        var time = ((RenderingEventArgs)args).RenderingTime;
        if (time == shown || paused) return;
        shown = time;
        probe.Frame(Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);
    }

    // Posts a message every few milliseconds and times how long the interface thread takes to reach it.
    void Watch()
    {
        using var answered = new ManualResetEventSlim();
        while (running)
        {
            long asked = Stopwatch.GetTimestamp();
            answered.Reset();
            try { dispatcher.BeginInvoke(DispatcherPriority.Send, () => answered.Set()); }
            catch (InvalidOperationException) { return; }
            while (running && !answered.Wait(50)) { }
            if (answered.IsSet && !paused) lock (probe) probe.Stall(Stopwatch.GetElapsedTime(asked).TotalSeconds);
            Thread.Sleep(4);
        }
    }

    /// Stops counting while a check resets between two repetitions of the same transition.
    public void Pause() => paused = true;
    public void Resume()
    {
        lock (probe) probe.Gap();
        paused = false;
    }

    public FrameSummary Stop()
    {
        CompositionTarget.Rendering -= Frame;
        running = false;
        watchdog.Join(500);
        lock (probe) return probe.Summary;
    }

    /// Runs one transition for a fixed time, `repeat` times, and returns its pacing.
    /// `reset` runs unmeasured after each repetition and gets a moment to settle.
    public static async Task<FrameSummary> Measure(string name, double seconds, Action? begin = null, int repeat = 1, Action? reset = null)
    {
        var pacing = Start(name);
        try
        {
            for (int i = 0; i < repeat; i++)
            {
                if (i > 0) pacing.Resume();
                begin?.Invoke();
                await Task.Delay(TimeSpan.FromSeconds(seconds));
                pacing.Pause();
                if (reset == null) continue;
                reset();
                await Task.Delay(350);
            }
        }
        catch { pacing.Stop(); throw; }
        return pacing.Stop();
    }
}
