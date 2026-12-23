using System.Speech.Synthesis;
using NAudio.Wave;

namespace DoomsMagic;

// The Windows half of the ElevenLabs client: the saved key and the simple queue the bar uses.
sealed partial class Voice
{
    // Credential Manager reads can block. Keep them off the interface thread.
    public static Task<Voice> Load() => Task.Run(() => new Voice(Vault.Read(SpeechSettings.Account)));

    public bool Playing {get;private set;}
    public Action<string>? Failure;
    readonly SemaphoreSlim queue = new(1);
    CancellationTokenSource queued = new();

    public void Stop() { queued.Cancel(); queued = new(); }

    public async void Queue(string text,SpeechSettings settings,string? key=null,CancellationToken cancel=default)
    {
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(queued.Token,cancel);
        var token=linked.Token;
        try
        {
            await queue.WaitAsync(token);
            try
            {
                var bytes=await new Voice(key??Vault.Read(Account),session).Audio(text,settings,token);
                token.ThrowIfCancellationRequested();
                Playing=true;
                await Speaker.Play(bytes,null,token);
                await Task.Delay(280,token);
            }
            finally { Playing=false; queue.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e) { Failure?.Invoke("Voice · "+e.Message); }
    }
}

/// Plays a clip on the default output and reports how loud it is while it sounds.
static class Speaker
{
    public const string NoOutput = "Select an audio output in Windows Sound settings.";

    public static bool HasOutput
    {
        get
        {
            try { return WaveInterop.waveOutGetNumDevs() > 0; }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return false; }
        }
    }

    /// Opens MP3 audio from ElevenLabs, or WAV audio from the system voice, as PCM.
    public static WaveStream Decode(byte[] data)
    {
        if (data.Length >= 12 && data[0]=='R' && data[1]=='I' && data[2]=='F' && data[3]=='F')
            return new WaveFileReader(new MemoryStream(data));
        try { return new Mp3FileReader(new MemoryStream(data)); }
        catch (Exception first) when (first is not OutOfMemoryException)
        {
            // Without the MP3 codec of the audio compression manager, Media Foundation decodes instead.
            try { return new StreamMediaFoundationReader(new MemoryStream(data)); }
            catch (Exception) { throw new UserIssue("The speech audio could not be decoded.",first); }
        }
    }

    public static async Task Play(byte[] data,Action<double>? onLevel=null,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        if (!HasOutput) throw new UserIssue(NoOutput);
        using var reader=Decode(data);
        var meter=new Meter(reader.ToSampleProvider());
        using var output=new WaveOutEvent { DesiredLatency=120 };
        var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        output.PlaybackStopped+=(_,e)=>{ if (e.Exception!=null) done.TrySetException(e.Exception); else done.TrySetResult(); };
        try
        {
            output.Init(meter);
            output.Play();
        }
        catch (Exception e) when (e is NAudio.MmException or InvalidOperationException)
        {
            throw new UserIssue(NoOutput,e);
        }
        try
        {
            while (!done.Task.IsCompleted)
            {
                token.ThrowIfCancellationRequested();
                onLevel?.Invoke(meter.Level);
                await Task.WhenAny(done.Task,Task.Delay(32,token));
            }
            token.ThrowIfCancellationRequested();
            await done.Task;
        }
        finally
        {
            output.Stop();
            onLevel?.Invoke(0);
        }
    }

    /// Passes samples through and keeps the loudness of the buffer that was handed out last.
    public sealed class Meter : ISampleProvider
    {
        readonly ISampleProvider source;
        double level;
        public Meter(ISampleProvider source) { this.source=source; }
        public WaveFormat WaveFormat => source.WaveFormat;
        public double Level => Volatile.Read(ref level);

        public int Read(float[] buffer,int offset,int count)
        {
            int read=source.Read(buffer,offset,count);
            Volatile.Write(ref level,LevelOf(buffer,offset,read,WaveFormat.Channels));
            return read;
        }

        /// The first channel's average power on the scale the Mac meter uses, from 0 to 1.
        public static double LevelOf(float[] buffer,int offset,int count,int channels)
        {
            channels=Math.Max(1,channels);
            double sum=0;
            int frames=0;
            for (int i=offset;i<offset+count;i+=channels,frames++) sum+=buffer[i]*buffer[i];
            if (frames==0 || sum<=0) return 0;
            double decibels=20*Math.Log10(Math.Sqrt(sum/frames));
            return Math.Min(1,Math.Pow(10,decibels/30));
        }
    }
}

sealed class SystemAudioPlayer : AudioPlaying
{
    public Task Play(byte[] data,Action<double> onLevel,CancellationToken token=default) => Speaker.Play(data,onLevel,token);
}

/// Speaks with the voice that comes with Windows, rendered to a clip and played like any other.
sealed class SystemLocalSpeech : LocalSpeechPlaying
{
    public const string NoVoice = "Windows speech is unavailable. Add a voice in Settings under Time & language, Speech.";
    ulong activeGeneration;
    CancellationTokenSource? active;

    public async Task Speak(string text,Action<double> onLevel,CancellationToken token=default)
    {
        string trimmed=(text??"").Trim();
        if (trimmed.Length==0) throw new UserIssue("There is no text selected to speak.");
        token.ThrowIfCancellationRequested();
        Stop();
        ulong generation=++activeGeneration;
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(token);
        active=linked;
        onLevel(0.35);
        try
        {
            byte[] clip=await Synthesize(trimmed,linked.Token);
            linked.Token.ThrowIfCancellationRequested();
            await Speaker.Play(clip,onLevel,linked.Token);
        }
        finally
        {
            if (activeGeneration==generation)
            {
                activeGeneration++;
                active=null;
                onLevel(0);
            }
        }
    }

    public void Stop()
    {
        activeGeneration++;
        var running=active;
        active=null;
        try { running?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    /// Renders the text with the default Windows voice as WAV audio. It needs no audio device.
    public static async Task<byte[]> Synthesize(string text,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        SpeechSynthesizer synthesizer;
        try
        {
            synthesizer=new SpeechSynthesizer();
            if (!synthesizer.GetInstalledVoices().Any(voice=>voice.Enabled))
            {
                synthesizer.Dispose();
                throw new UserIssue(NoVoice);
            }
        }
        catch (Exception e) when (e is not UserIssue and not OutOfMemoryException) { throw new UserIssue(NoVoice,e); }
        var stream=new MemoryStream();
        try
        {
            var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            synthesizer.SpeakCompleted+=(_,e)=>
            {
                if (e.Cancelled) done.TrySetCanceled();
                else if (e.Error!=null) done.TrySetException(e.Error);
                else done.TrySetResult();
            };
            try
            {
                synthesizer.SetOutputToWaveStream(stream);
                synthesizer.SpeakAsync(text);
            }
            catch (Exception e) when (e is not OutOfMemoryException) { throw new UserIssue(NoVoice,e); }
            using (token.Register(()=>
            {
                try { synthesizer.SpeakAsyncCancelAll(); }
                catch (ObjectDisposedException) { }
                done.TrySetCanceled(token);
            }))
                await done.Task;
            token.ThrowIfCancellationRequested();
            synthesizer.SetOutputToNull();
            return stream.ToArray();
        }
        finally
        {
            // The clip's stream outlives the synthesizer, which may still write to it while it closes.
            try { synthesizer.Dispose(); }
            catch (Exception e) when (e is not OutOfMemoryException) { }
        }
    }
}
