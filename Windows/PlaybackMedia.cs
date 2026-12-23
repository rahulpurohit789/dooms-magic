using System.Windows.Threading;

namespace DoomsMagic;

sealed partial class LocalAVMediaPlayer
{
    static partial void Platform(ref MediaTransport? transport) => transport = new WindowsMediaTransport();
}

/// Plays selected media with the media player built into Windows. Sound comes out of Doom's Magic's own audio
/// session. Where Windows cannot play the file, a clock keeps the seek and pause positions, so frame search
/// and markings still work, but nothing plays and Failure says why.
sealed class WindowsMediaTransport : MediaTransport
{
    readonly Dispatcher dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
    readonly ClockMediaTransport clock = new();
    MediaPlayer? player;
    bool playing, muted, attempted;
    double duration, restingAt;

    /// How long Windows gets to open a file before the clock takes over.
    public TimeSpan OpenTimeout { get; init; } = TimeSpan.FromSeconds(4);
    /// Whether Windows is really playing the file.
    public bool Rendering { get; private set; }
    /// Why Windows could not play the last file, if it could not.
    public string? Failure { get; private set; }

    public async Task Open(Uri url, double durationSeconds, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        Close();
        await clock.Open(url, durationSeconds, token);
        (duration, restingAt, playing, Failure) = (Math.Max(0, durationSeconds), 0, false, null);
        var opened = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            On(() =>
            {
                player = new MediaPlayer { ScrubbingEnabled = true, IsMuted = muted };
                player.MediaOpened += (_, _) => opened.TrySetResult(null);
                player.MediaFailed += (_, failed) => opened.TrySetResult(failed.ErrorException?.Message ?? "Windows could not play this file.");
                player.MediaEnded += (_, _) => { playing = false; restingAt = duration; };
                player.Open(url);
                player.Pause();
            });
            var first = await Task.WhenAny(opened.Task, Task.Delay(OpenTimeout, token));
            token.ThrowIfCancellationRequested();
            Failure = first == opened.Task ? opened.Task.Result : "Windows did not open the file in time.";
        }
        catch (Exception e) when (e is not OperationCanceledException) { Failure = e.Message; }
        Rendering = Failure == null;
        attempted = true;
        if (!Rendering) Close();
    }

    public void Play()
    {
        if (!Rendering) return;
        if (duration > 0 && restingAt >= duration) return;
        On(() => player!.Play());
        playing = true;
    }

    public void Pause()
    {
        if (!Rendering) { clock.Pause(); return; }
        if (playing) restingAt = Reported();
        On(() => player!.Pause());
        playing = false;
    }

    public async Task Seek(double seconds, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!Rendering) { await clock.Seek(seconds, token); return; }
        restingAt = duration > 0 ? Math.Min(Math.Max(0, seconds), duration) : Math.Max(0, seconds);
        On(() => player!.Position = TimeSpan.FromSeconds(restingAt));
        // Windows seeks in the background. A short wait lets a paused picture land on the new frame.
        await Task.Delay(30, token);
    }

    /// A paused player rests exactly where it was put, so markings stay locked to their frame.
    public double PositionSeconds => !Rendering ? clock.PositionSeconds : playing ? Reported() : restingAt;
    public bool IsPlaying => Rendering && playing;

    public bool IsMuted
    {
        // A file Windows cannot play makes no sound, so it is never reported as audible.
        get => muted || (attempted && !Rendering);
        set
        {
            muted = clock.IsMuted = value;
            if (Rendering) On(() => player!.IsMuted = value);
        }
    }

    double Reported()
    {
        double seconds = restingAt;
        On(() => seconds = player!.Position.TotalSeconds);
        return duration > 0 ? Math.Min(seconds, duration) : seconds;
    }

    void Close()
    {
        if (player == null) return;
        try { On(() => player.Close()); }
        catch (Exception e) when (e is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        player = null;
        Rendering = false;
    }

    void On(Action action)
    {
        if (dispatcher.CheckAccess()) action();
        else dispatcher.Invoke(action);
    }
}
