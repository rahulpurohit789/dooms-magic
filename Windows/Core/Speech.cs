namespace DoomsMagic;

/// A source of spoken words. Used from the interface thread.
interface Dictation
{
    Task Start(Action<string, bool> onText, Action<double> onLevel, Action<string> onError,
               CancellationToken token = default);
    void Stop();

    void SetMuted(bool muted) { }
    void SetLocale(Locale? locale) { }
    void SetHostPlayback(HostPlaybackState state) { }
    void NotifyTypedInput(string text) { }
    void DiscardPartial() { }
}

abstract record SpeechRecognitionEvent
{
    public sealed record Result(string Transcript, bool IsFinal) : SpeechRecognitionEvent;
    public sealed record Error(Exception Failure) : SpeechRecognitionEvent;
}

/// The platform half of the listener. Every callback arrives on the interface thread.
interface SpeechBackend
{
    void CheckPermissions();
    bool HasMicrophone();
    IReadOnlySet<Locale> SupportedLocales();
    bool SupportsOnDeviceRecognition(Locale locale);
    void StartRecognition(Locale locale, Action<SpeechRecognitionEvent> onEvent);
    void CancelRecognition();
    void SetAudioMuted(bool muted);
    void EnsureEngineRunning(SoundMonitor sounds, Action<double> onLevel, Action onConfigurationChange);
    void RestartEngine(SoundMonitor sounds, Action<double> onLevel, Action onConfigurationChange);
    void StopAll();
}

sealed partial class Speech : Dictation
{
    readonly SoundMonitor sounds;
    readonly SpeechBackend backend;
    Locale? requestedLocale;
    public Locale ActiveLocale { get; private set; } = Locale.Current;
    public bool Muted { get; private set; }
    public VoiceInputChannel InputChannel { get; private set; } = VoiceInputChannel.Voice;

    VoiceChannelState state = new VoiceChannelState.Idle();
    public VoiceChannelState State
    {
        get => state;
        private set
        {
            if (state == value) return;
            state = value;
            OnStateChange?.Invoke(value);
        }
    }

    public Action<VoiceChannelState>? OnStateChange { get; set; }
    public Action<Locale>? OnLocaleChange { get; set; }

    readonly TranscriptDeduplicator deduplicator;
    readonly HostPlaybackGate playbackGate;
    readonly SpeechErrorPolicy errorPolicy;
    TimeSpan? typedGuardUntil;
    public TimeSpan TypedSwitchGuard = TimeSpan.FromMilliseconds(350);

    Guid generation = Guid.NewGuid();
    CancellationTokenSource? retryTask;
    (Action<string, bool> OnText, Action<double> OnLevel, Action<string> OnError)? callbacks;
    bool active;

    public Speech(SoundMonitor sounds,
                  SpeechBackend backend,
                  Locale? locale = null,
                  SpeechErrorPolicy? errorPolicy = null,
                  TranscriptDeduplicator? deduplicator = null,
                  HostPlaybackGate? playbackGate = null)
    {
        this.sounds = sounds;
        this.backend = backend;
        requestedLocale = locale;
        if (locale is { } chosen) ActiveLocale = chosen;
        this.errorPolicy = errorPolicy ?? new SpeechErrorPolicy();
        this.deduplicator = deduplicator ?? new TranscriptDeduplicator();
        this.playbackGate = playbackGate ?? new HostPlaybackGate();
    }

    public HostPlaybackState HostPlayback => playbackGate.State;

    public Task Start(Action<string, bool> onText, Action<double> onLevel, Action<string> onError,
                      CancellationToken token = default)
    {
        try
        {
            Begin(onText, onLevel, onError, token);
            return Task.CompletedTask;
        }
        catch (OperationCanceledException error)
        {
            return token.IsCancellationRequested ? Task.FromCanceled(token) : Task.FromException(error);
        }
        catch (Exception error) { return Task.FromException(error); }
    }

    void Begin(Action<string, bool> onText, Action<double> onLevel, Action<string> onError, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        backend.CheckPermissions();
        token.ThrowIfCancellationRequested();

        var resolved = ResolveActiveLocale();
        token.ThrowIfCancellationRequested();

        callbacks = (onText, onLevel, onError);
        active = true;
        CancelRetry();
        errorPolicy.Reset();
        deduplicator.BeginTurn();

        backend.EnsureEngineRunning(sounds, ReportLevel, HandleAudioConfigurationChange);

        UpdateBackendMuteState();
        if (Muted)
        {
            backend.CancelRecognition();
            State = new VoiceChannelState.MutedForTyping();
            return;
        }
        if (playbackGate.IsAudioGated())
        {
            backend.CancelRecognition();
            State = new VoiceChannelState.PausedForPlayback(playbackGate.State.Source);
            return;
        }

        BeginRecognitionTask(resolved);
        State = new VoiceChannelState.Listening();
    }

    public void Stop()
    {
        active = false;
        Muted = false;
        InputChannel = VoiceInputChannel.Voice;
        typedGuardUntil = null;
        generation = Guid.NewGuid();
        CancelRetry();
        callbacks = null;
        deduplicator.Reset();
        errorPolicy.Reset();
        backend.StopAll();
        State = new VoiceChannelState.Idle();
    }

    public void SetMuted(bool muted)
    {
        if (Muted == muted) return;
        Muted = muted;
        InputChannel = muted ? VoiceInputChannel.Typing : VoiceInputChannel.Voice;
        UpdateBackendMuteState();
        if (!active) return;
        CancelRetry();
        if (muted)
        {
            generation = Guid.NewGuid();
            deduplicator.DiscardPartial();
            backend.CancelRecognition();
            callbacks?.OnLevel(0);
            State = new VoiceChannelState.MutedForTyping();
        }
        else ResumeRecognitionIfReady();
    }

    public void NotifyTypedInput(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        typedGuardUntil = VoiceClock.Now + TypedSwitchGuard;
        DiscardPartial();
    }

    public void DiscardPartial()
    {
        deduplicator.DiscardPartial();
        if (!active || Muted || playbackGate.IsAudioGated()) return;
        RotateRecognitionTask();
    }

    public void SetLocale(Locale? locale)
    {
        requestedLocale = locale;
        if (!active)
        {
            if (locale is { } chosen) ActiveLocale = chosen;
            return;
        }
        try
        {
            var resolved = ResolveActiveLocale();
            if (!Muted && !playbackGate.IsAudioGated())
            {
                deduplicator.BeginTurn();
                BeginRecognitionTask(resolved);
                State = new VoiceChannelState.Listening();
            }
        }
        catch (Exception error)
        {
            string message = error.Message;
            State = new VoiceChannelState.Failed(message);
            callbacks?.OnError(message);
        }
    }

    public void SetHostPlayback(HostPlaybackState newState)
    {
        bool wasGated = playbackGate.IsAudioGated();
        playbackGate.Update(newState);
        bool nowGated = playbackGate.IsAudioGated();
        UpdateBackendMuteState();
        if (!active || Muted) return;
        if (nowGated)
        {
            generation = Guid.NewGuid();
            CancelRetry();
            deduplicator.DiscardPartial();
            backend.CancelRecognition();
            callbacks?.OnLevel(0);
            State = new VoiceChannelState.PausedForPlayback(newState.Active ? newState.Source : new PlaybackSource.None());
            if (!newState.Active) SchedulePostPlaybackResume();
        }
        else if (wasGated) ResumeRecognitionIfReady();
    }

    bool IsAudioSuppressed => Muted || playbackGate.IsAudioGated();

    void UpdateBackendMuteState() => backend.SetAudioMuted(IsAudioSuppressed);

    void ReportLevel(double level)
    {
        if (!active) return;
        callbacks?.OnLevel(IsAudioSuppressed ? 0 : level);
    }

    void CancelRetry()
    {
        retryTask?.Cancel();
        retryTask = null;
    }

    // Runs the step on the interface thread after the delay, unless something newer replaced it.
    void Schedule(TimeSpan delay, Action step)
    {
        retryTask?.Cancel();
        var source = retryTask = new CancellationTokenSource();
        _ = Wait();

        async Task Wait()
        {
            try { await VoiceClock.Sleep(delay, source.Token); }
            catch (OperationCanceledException) { return; }
            if (!source.IsCancellationRequested) step();
        }
    }

    Locale ResolveActiveLocale()
    {
        var supported = backend.SupportedLocales();
        if (SpeechLocale.Resolve(requestedLocale, supported, backend.SupportsOnDeviceRecognition) is not { } resolved)
        {
            string label = requestedLocale?.Identifier ?? Locale.Current.Identifier;
            throw new UserIssue($"On-device speech is unavailable for {label}. Check Speech Recognition access and your dictation language.");
        }
        if (resolved != ActiveLocale)
        {
            ActiveLocale = resolved;
            OnLocaleChange?.Invoke(resolved);
        }
        return resolved;
    }

    void BeginRecognitionTask(Locale locale)
    {
        var current = Guid.NewGuid();
        generation = current;
        backend.StartRecognition(locale, recognitionEvent => Handle(recognitionEvent, current));
    }

    void RotateRecognitionTask()
    {
        if (!active || Muted || playbackGate.IsAudioGated()) return;
        try
        {
            deduplicator.BeginTurn();
            BeginRecognitionTask(ActiveLocale);
            State = new VoiceChannelState.Listening();
        }
        catch (Exception error) { HandleRecognitionError(error); }
    }

    void ResumeRecognitionIfReady()
    {
        if (!active || Muted) return;
        if (playbackGate.IsAudioGated())
        {
            State = new VoiceChannelState.PausedForPlayback(playbackGate.State.Source);
            if (!playbackGate.State.Active) SchedulePostPlaybackResume();
            return;
        }
        UpdateBackendMuteState();
        RotateRecognitionTask();
    }

    void SchedulePostPlaybackResume()
    {
        var token = generation;
        Schedule(playbackGate.TailGuard, () =>
        {
            if (!active || Muted || generation != token) return;
            ResumeRecognitionIfReady();
        });
    }

    void Handle(SpeechRecognitionEvent recognitionEvent, Guid token)
    {
        if (!active || generation != token) return;
        switch (recognitionEvent)
        {
            case SpeechRecognitionEvent.Result result:
                HandleTranscript(result.Transcript, result.IsFinal);
                break;
            case SpeechRecognitionEvent.Error error:
                HandleRecognitionError(error.Failure);
                break;
        }
    }

    void HandleTranscript(string transcript, bool isFinal)
    {
        if (Muted) return;
        var now = VoiceClock.Now;
        if (typedGuardUntil is { } guardUntil && now < guardUntil)
        {
            if (isFinal) deduplicator.DiscardPartial();
            return;
        }
        string trimmed = transcript.Trim();
        if (trimmed.Length > 0)
        {
            switch (playbackGate.Evaluate(trimmed, now))
            {
                case PlaybackDecision.SuppressEcho or PlaybackDecision.SuppressHostPlayback:
                    if (isFinal) deduplicator.DiscardPartial();
                    return;
            }
        }

        if (deduplicator.Accept(transcript, isFinal, now) is not TranscriptDecision.Emit emit) return;
        errorPolicy.RecordSuccess();
        if (State is not VoiceChannelState.Listening) State = new VoiceChannelState.Listening();
        callbacks?.OnText(emit.Text, emit.Final);
    }

    void HandleRecognitionError(Exception error)
    {
        if (!active || Muted || deduplicator.IsTaskFinalized) return;
        switch (SpeechErrorPolicy.Classify(error))
        {
            case SpeechErrorClass.IdleNoSpeech:
                if (deduplicator.Accept("", true) is TranscriptDecision.Emit emit)
                    callbacks?.OnText(emit.Text, emit.Final);
                break;
            case SpeechErrorClass.Cancelled:
                return;
            case SpeechErrorClass.Transient:
                if (errorPolicy.NextRetryDelay() is { } delay)
                {
                    int attempt = errorPolicy.ConsecutiveFailures;
                    State = new VoiceChannelState.Recovering(attempt);
                    var token = Guid.NewGuid();
                    generation = token;
                    backend.CancelRecognition();
                    Schedule(delay, () =>
                    {
                        if (!active || Muted || generation != token) return;
                        RotateRecognitionTask();
                    });
                }
                else
                {
                    const string message = "Speech recognition paused after repeated errors. Tap the mic to retry.";
                    State = new VoiceChannelState.Failed(message);
                    callbacks?.OnError(message);
                }
                break;
            case SpeechErrorClass.Fatal fatal:
                State = new VoiceChannelState.Failed(fatal.Message);
                callbacks?.OnError(fatal.Message);
                break;
        }
    }

    void HandleAudioConfigurationChange()
    {
        if (!active) return;
        if (!backend.HasMicrophone())
        {
            const string message = "Microphone disconnected. Reconnect a mic and tap to retry.";
            var reportError = callbacks?.OnError;
            Stop();
            State = new VoiceChannelState.Failed(message);
            reportError?.Invoke(message);
            return;
        }
        try
        {
            backend.RestartEngine(sounds, ReportLevel, HandleAudioConfigurationChange);
            if (!Muted && !playbackGate.IsAudioGated()) RotateRecognitionTask();
        }
        catch (Exception)
        {
            const string message = "Audio input changed. Tap the mic to retry.";
            State = new VoiceChannelState.Failed(message);
            callbacks?.OnError(message);
        }
    }
}
