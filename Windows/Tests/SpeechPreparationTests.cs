namespace DoomsMagic;

sealed class HeldMicrophone : LocalSpeechMicrophone
{
    public Action<float[], double>? Chunk;
    public int Opened;
    public bool IsAuthorized() => true;
    public bool HasMicrophone() => true;
    public IDisposable Start(Action<float[], double> onChunk)
    {
        Opened++;
        Chunk = onChunk;
        return new Closing(() => Chunk = null);
    }

    sealed class Closing(Action close) : IDisposable { public void Dispose() => close(); }

    /// Half a second of a loud tone, then enough quiet to end the phrase.
    public void Say()
    {
        for (int i = 0; i < 25; i++) Chunk?.Invoke(Enumerable.Repeat(0.4f, 320).ToArray(), 16000);
        for (int i = 0; i < 60; i++) Chunk?.Invoke(new float[320], 16000);
    }
}

public class SpeechPreparationTests
{
    static (Session Session, HeldMicrophone Mic, List<string> Decoded, TaskCompletionSource Ready, FakeDesktop Desktop) Make()
    {
        var desktop = new FakeDesktop();
        var mic = new HeldMicrophone();
        var decoded = new List<string>();
        var ready = new TaskCompletionSource();
        var local = new LocalSpeech((samples, rate, model, language, token) =>
        {
            decoded.Add(model);
            return Task.FromResult("Can you hear me?");
        }, realtimeFilePlayback: false, microphone: mic);
        var session = new Session(desktop, new FakeSpeech(), new Preferences(), new UserDefaults(), localSpeech: local)
        {
            Sleep = desktop.Clock.Sleep,
            Now = () => desktop.Clock.Now,
            SpeechModel = () => "fixture.bin",
            PrepareSpeech = _ => ready.Task
        };
        return (session, mic, decoded, ready, desktop);
    }

    // Words said while the model loads wait for it, then run: nothing said after pressing the button is lost.
    [Fact]
    public void SpeechWhileTheModelLoadsIsKept() => MainActor.Run(async () =>
    {
        var (session, mic, decoded, ready, desktop) = Make();
        session.ToggleMic();
        await Task.Yield();
        Assert.True(session.Listening);
        Assert.Equal(1, mic.Opened);
        Assert.Equal(Session.PreparingSpeech, session.Status);
        mic.Say();
        await Task.Delay(20);
        Assert.Empty(decoded);
        Assert.Null(session.Reply);
        // The status moves while it waits, a second at a time.
        desktop.Clock.Advance(1000);
        await Task.Delay(10);
        Assert.Equal(Session.PreparingSpeech + " · 1 s", session.Status);
        desktop.Clock.Advance(1000);
        await Task.Delay(10);
        Assert.Equal(Session.PreparingSpeech + " · 2 s", session.Status);
        ready.SetResult();
        for (int i = 0; i < 50 && session.Reply == null; i++) await Task.Delay(5);
        Assert.Equal(new[] { "fixture.bin" }, decoded);
        Assert.Equal("Yes, I can hear you", session.Reply?.Text);
        Assert.True(session.Listening);
        Assert.Equal("", session.Status);
        session.StopVoice();
    });

    [Fact]
    public void AModelLoadedAtLaunchIsReadyAtTheFirstPress() => MainActor.Run(async () =>
    {
        var (session, mic, decoded, ready, _) = Make();
        _ = session.WarmUpSpeech("fixture.bin");
        ready.SetResult();
        session.ToggleMic();
        await Task.Yield();
        Assert.Equal("", session.Status);
        mic.Say();
        for (int i = 0; i < 50 && session.Reply == null; i++) await Task.Delay(5);
        Assert.Equal("Yes, I can hear you", session.Reply?.Text);
        session.StopVoice();
    });

    [Fact]
    public void AModelThatFailsToLoadSaysWhyAndStopsListening() => MainActor.Run(async () =>
    {
        var (session, mic, decoded, ready, _) = Make();
        session.ToggleMic();
        mic.Say();
        ready.SetException(new UserIssue("Install whisper-cli to use this feature."));
        for (int i = 0; i < 50 && session.Listening; i++) await Task.Delay(5);
        Assert.False(session.Listening);
        Assert.Equal("Install whisper-cli to use this feature.", session.Status);
        Assert.Empty(decoded);
    });
}
