namespace DoomsMagic;

/// The voice half of a session: one open microphone across turns, pauses, typed
/// corrections and the assistant's own voice. Used from the interface thread.
sealed class VoiceLoop
{
    readonly Dictation speech;
    readonly LocalSpeech localSpeech;
    readonly SoundMonitor sounds;
    readonly string? model;
    readonly string? file;
    readonly Func<CancellationToken, Task> prepare;

    public bool Listening { get; private set; }
    /// Set while the assistant's voice plays, so its words are not heard as a request.
    public bool Speaking { get; set; }
    /// Words of the sentence still being spoken.
    public string Partial => endpoint.Text;
    public double Level { get; private set; }

    /// A finished spoken request, ready to run.
    public Action<string>? OnCommand { get; set; }
    /// The spoken word for stopping everything.
    public Action? OnStop { get; set; }
    public Action<string>? OnStatus { get; set; }
    public Action<double>? OnLevel { get; set; }
    /// Listening began or resumed, so sound cues can be watched too.
    public Action? OnListen { get; set; }
    public Func<string, bool>? ShouldIgnoreHeardInput { get; set; }
    /// Whether words still being spoken may be shown as status.
    public Func<bool>? ShowsPartial { get; set; }
    /// Unfinished spoken words, held after a long quiet, for the command field. Nothing runs.
    public Action<string>? OnDraft { get; set; }
    /// Whether the session recognizes words as a command on its own, so they run without more words.
    public Func<string, bool>? RecognizesCommand { get; set; }

    public TimeSpan IdleDelay = TimeSpan.FromMilliseconds(150);
    public TimeSpan Renewal = TimeSpan.FromSeconds(45);
    /// When spoken words are judged, held and cut off.
    public VoiceEndpoint.Timing Timing { get => endpoint.Timings; set => endpoint.Timings = value; }

    Guid voiceTurn = Guid.NewGuid();
    CancellationTokenSource? voiceTask;
    CancellationTokenSource? silence;
    readonly VoiceEndpoint endpoint = new();
    // The recognizer already started a fresh task after a final, so a submit need not start another.
    bool freshTurn;

    /// Pass a Whisper model to listen with the local engine, and a voice file to hear it in place of the microphone.
    public VoiceLoop(Dictation speech, LocalSpeech localSpeech, SoundMonitor sounds,
                     string? model = null, string? file = null, Func<CancellationToken, Task>? prepare = null)
    {
        this.speech = speech;
        this.localSpeech = localSpeech;
        this.sounds = sounds;
        this.model = model;
        this.file = file;
        this.prepare = prepare ?? (token => LocalSpeech.Transcribe(new float[16000], 16000, model!, token));
        endpoint.Recognizes = words => TaskCompleteness.IsStopPhrase(words) || (RecognizesCommand?.Invoke(words) ?? false);
    }

    public void ToggleMic()
    {
        if (Listening)
        {
            StopVoice();
            return;
        }
        OnStatus?.Invoke("");
        Listening = true;
        OnListen?.Invoke();
        if (model == null)
        {
            StartDictation();
            return;
        }
        OnStatus?.Invoke("Preparing speech");
        voiceTask?.Cancel();
        var source = voiceTask = new CancellationTokenSource();
        _ = Run();

        async Task Run()
        {
            var token = source.Token;
            try
            {
                // Resolve model access and first-launch checks before starting the audio clock.
                await prepare(token);
                token.ThrowIfCancellationRequested();
                OnStatus?.Invoke("");
                // A decoded utterance goes through the endpoint like any final transcript.
                await localSpeech.Start(model, file, sounds, words => Heard(words, true), UpdateLevel, VoiceError, EndOfVoice, token);
            }
            catch (Exception error)
            {
                if (!token.IsCancellationRequested) VoiceError(error.Message);
            }
        }
    }

    public void StartDictation(bool afterIdle = false)
    {
        voiceTask?.Cancel();
        var turn = Guid.NewGuid();
        voiceTurn = turn;
        var source = voiceTask = new CancellationTokenSource();
        _ = Run();

        async Task Run()
        {
            var token = source.Token;
            try
            {
                if (afterIdle) await VoiceClock.Sleep(IdleDelay, token);
                else await Task.Yield();
                token.ThrowIfCancellationRequested();
                if (!Listening || Speaking) return;
                await speech.Start(
                    (words, final) => { if (voiceTurn == turn) Heard(words, final); },
                    level => { if (voiceTurn == turn) UpdateLevel(level); },
                    message => { if (voiceTurn == turn) VoiceError(message); },
                    token);
                // Renew an idle recognition task without disturbing a live utterance.
                await VoiceClock.Sleep(Renewal, token);
                while (endpoint.IsOpen || endpoint.HeardSound(TimeSpan.FromSeconds(1), VoiceClock.Now))
                    await VoiceClock.Sleep(TimeSpan.FromSeconds(1), token);
                if (Listening && !Speaking && !token.IsCancellationRequested) StartDictation();
            }
            catch (Exception error)
            {
                if (!token.IsCancellationRequested) VoiceError(error.Message);
            }
        }
    }

    void UpdateLevel(double input)
    {
        endpoint.HeardLevel(input, VoiceClock.Now);
        double next = Level + (input - Level) * (input > Level ? 0.48 : 0.16);
        if (Math.Abs(next - Level) <= 0.002) return;
        Level = next;
        OnLevel?.Invoke(next);
    }

    void Heard(string words, bool final)
    {
        if (!Listening || Speaking) return;
        var now = VoiceClock.Now;
        bool changed = endpoint.Heard(words, final, now);
        if (TaskCompleteness.IsStopListening(words) && !(ShouldIgnoreHeardInput?.Invoke(words) ?? false))
        {
            StopVoice();
            return;
        }
        if (changed && (ShowsPartial?.Invoke() ?? true)) OnStatus?.Invoke(endpoint.Text);
        if (final && model == null)
        {
            // A final ends the recognizer's task, not the request. Listening goes on in a new task.
            bool open = endpoint.IsOpen || endpoint.Draft.Length > 0;
            StartDictation(afterIdle: !open);
            freshTurn = true;
        }
        else if (changed) freshTurn = false;
        if (changed) WaitForEnd();
    }

    // Judges the words each time they stop changing, until they describe a task or are held as a draft.
    void WaitForEnd()
    {
        silence?.Cancel();
        var source = silence = new CancellationTokenSource();
        _ = Wait();

        async Task Wait()
        {
            var token = source.Token;
            try
            {
                while (endpoint.Deadline is { } due)
                {
                    var wait = due - VoiceClock.Now;
                    if (wait > TimeSpan.Zero)
                    {
                        await VoiceClock.Sleep(wait, token);
                        continue;
                    }
                    if (token.IsCancellationRequested) return;
                    if (Decide(endpoint.Evaluate(VoiceClock.Now))) return;
                }
            }
            catch (OperationCanceledException) { }
        }
    }

    // Acts on a decision. Returns false while the words stay open.
    bool Decide(VoiceEndpoint.Decision decision)
    {
        switch (decision)
        {
            case VoiceEndpoint.Decision.Submit submit:
                // A failing command is reported, and listening still goes on.
                try { VoiceCommand(submit.Text); }
                catch (Exception e) { OnStatus?.Invoke(e.Message); }
                finally
                {
                    if (Listening && model == null && !freshTurn) StartDictation();
                    freshTurn = false;
                }
                return true;
            case VoiceEndpoint.Decision.Drop:
                if (ShowsPartial?.Invoke() ?? true) OnStatus?.Invoke("");
                return true;
            case VoiceEndpoint.Decision.Hold hold:
                OnDraft?.Invoke(hold.Draft);
                OnStatus?.Invoke("Finish the request by voice or typing");
                return true;
            default:
                return false;
        }
    }

    // A voice file ran out: what was heard is decided now, then listening ends.
    void EndOfVoice()
    {
        silence?.Cancel();
        if (Listening && endpoint.IsOpen) Decide(endpoint.Conclude());
        StopVoice();
    }

    void VoiceCommand(string words)
    {
        if (ShouldIgnoreHeardInput?.Invoke(words) ?? false) return;
        string normalized = TrimPunctuation(words.ToLowerInvariant());
        if (TaskCompleteness.StopListening.Contains(normalized))
        {
            StopVoice();
            return;
        }
        if (TaskCompleteness.Stop.Contains(normalized))
        {
            OnStop?.Invoke();
            return;
        }
        OnCommand?.Invoke(words);
    }

    static string TrimPunctuation(string text)
    {
        var scalars = text.EnumerateRunes().ToList();
        int start = 0, end = scalars.Count;
        while (start < end && Rune.IsPunctuation(scalars[start])) start++;
        while (end > start && Rune.IsPunctuation(scalars[end - 1])) end--;
        return string.Concat(scalars.Skip(start).Take(end - start).Select(scalar => scalar.ToString()));
    }

    void VoiceError(string message)
    {
        StopVoice();
        OnStatus?.Invoke(message);
    }

    public void StopVoice()
    {
        voiceTurn = Guid.NewGuid();
        sounds.Stop();
        endpoint.Reset();
        freshTurn = false;
        voiceTask?.Cancel();
        silence?.Cancel();
        speech.Stop();
        localSpeech.Stop();
        if (Listening) OnStatus?.Invoke("");
        Listening = false;
        Level = 0;
        OnLevel?.Invoke(0);
    }

    /// Call for every typed request. A typed correction supersedes a recognition
    /// hypothesis still waiting for silence. Its late final must never execute too.
    public void TypedInput(string input)
    {
        if (string.IsNullOrWhiteSpace(input) || !Listening) return;
        speech.NotifyTypedInput(input);
        localSpeech.NotifyTypedInput(input);
        if (!endpoint.IsOpen && endpoint.Draft.Length == 0) return;
        silence?.Cancel();
        endpoint.Cancel();
        // A fresh recognizer task, so words it already heard do not come back.
        if (model == null) StartDictation();
    }

    public void SetLocale(Locale locale)
    {
        speech.SetLocale(locale);
        localSpeech.SetLocale(locale);
    }

    /// Closes the microphone while the assistant speaks and opens it again afterwards.
    public void GateMicrophone(bool gated)
    {
        if (!Listening) return;
        if (gated)
        {
            sounds.Stop();
            silence?.Cancel();
            endpoint.Cancel();
            if (model == null)
            {
                voiceTurn = Guid.NewGuid();
                voiceTask?.Cancel();
                speech.Stop();
            }
            else localSpeech.MuteMicrophone(true);
        }
        else
        {
            OnListen?.Invoke();
            if (model == null) StartDictation();
            else localSpeech.MuteMicrophone(false);
        }
    }
}
