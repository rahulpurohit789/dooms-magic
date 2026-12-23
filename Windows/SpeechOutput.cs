using NAudio.Wave;

namespace DoomsMagic;

// The Windows half of speech output: the real voices, the saved key and the selected model.
sealed partial class SpeechOutput
{
    static partial void Platform(ref SynthesizerLoader? synthesizerLoader,ref AudioPlaying? audioPlayer,
        ref LocalSpeechPlaying? localSpeech)
    {
        synthesizerLoader ??= async () => await Voice.Load();
        audioPlayer ??= new SystemAudioPlayer();
        localSpeech ??= new SystemLocalSpeech();
    }

    static partial void StoredKey(ref bool stored) => stored = Vault.Read(SpeechSettings.Account).Length > 0;
}

#if DEBUG
static class SpeechOutputChecks
{
    sealed class Fixture : HttpMessageHandler
    {
        public int Calls;
        public byte[] Clip=Array.Empty<byte>();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            Calls++;
            string body=await request.Content!.ReadAsStringAsync(token);
            if (request.Headers.GetValues("xi-api-key").Single()!="fixture" || !body.Contains("\"model_id\""))
                return new(System.Net.HttpStatusCode.Unauthorized);
            return new(Calls==1?System.Net.HttpStatusCode.TooManyRequests:System.Net.HttpStatusCode.OK)
                { Content=new ByteArrayContent(Calls==1?Array.Empty<byte>():Clip) };
        }
    }

    sealed class Recorder : AudioPlaying
    {
        public readonly List<int> Sizes=new();
        public Task Play(byte[] data,Action<double> onLevel,CancellationToken token=default)
        {
            Sizes.Add(data.Length);
            using var reader=Speaker.Decode(data);
            var meter=new Speaker.Meter(reader.ToSampleProvider());
            var buffer=new float[4096];
            double peak=0;
            while (meter.Read(buffer,0,buffer.Length)>0) peak=Math.Max(peak,meter.Level);
            onLevel(peak);
            onLevel(0);
            return Task.CompletedTask;
        }
    }

    /// Half a second of a 440 Hz tone as 16-bit mono WAV.
    static byte[] Tone(double seconds=.5,float gain=.25f)
    {
        var format=new WaveFormat(22050,16,1);
        using var stream=new MemoryStream();
        using (var writer=new WaveFileWriter(new NAudio.Utils.IgnoreDisposeStream(stream),format))
        {
            int count=(int)(format.SampleRate*seconds);
            for (int i=0;i<count;i++) writer.WriteSample(gain*(float)Math.Sin(2*Math.PI*440*i/format.SampleRate));
        }
        return stream.ToArray();
    }

    static void Note(string line)
    {
        string folder=Path.Combine(Environment.CurrentDirectory,"artifacts");
        Directory.CreateDirectory(folder);
        File.AppendAllText(Path.Combine(folder,"speech-output.txt"),line+"\n");
    }

    [Check]
    static async Task SpokenRepliesRunThroughTheWholePipeline()
    {
        var fixture=new Fixture { Clip=Tone() };
        var recorder=new Recorder();
        var gates=new List<bool>();
        var levels=new List<double>();
        var errors=new List<string>();
        var output=new SpeechOutput(new SpeechSettings { Enabled=true,VoiceID="fixture_voice" },new UserDefaults(),
            ()=>Task.FromResult<SpeechSynthesizing>(new Voice("fixture",new HttpClient(fixture))),recorder,
            cooldown:TimeSpan.FromMilliseconds(40),retryDelay:TimeSpan.Zero);
        output.OnListeningGateChange=gates.Add;
        output.OnLevel=levels.Add;
        output.OnError=errors.Add;
        Checks.Check(output.SpeakReply("I can read your message") && output.Synthesizing,"A final reply starts synthesizing on the interface thread");
        Checks.Check(output.SpeakSelected("Selected line",SpeechSource.Selection) && output.QueuedItems.Count==1,"Selected content queues behind the reply");
        await output.WaitUntilIdle().WaitAsync(TimeSpan.FromSeconds(10));
        Checks.Check(errors.Count==0 && fixture.Calls==3 && recorder.Sizes.Count==2,"A rate limit is retried once and both clips reach the player");
        Checks.Check(gates.SequenceEqual(new[]{true,false,true,false}),"The microphone gate closes for each clip and reopens after the cooldown");
        Checks.Check(levels.Max() is >.2 and <=1 && levels.Last()==0 && output.MeterLevel==0,"The tone drives the voice meter and the meter returns to rest");
        Checks.Check(output.ShouldIgnoreHeardInput("selected line!") && !output.ShouldIgnoreHeardInput("Open Notepad"),"Its own last words are ignored as input while a new request passes");
        output.SetSettings(new SpeechSettings { Enabled=true,VoiceID="fixture_voice",Mode=SpeechSelectionMode.SelectedOnly });
        Checks.Check(!output.SpeakReply("Background reply") && output.State is SpeechOutputState.Idle,"Selected content only leaves ordinary replies silent");
        output.Stop();
    }

    [Check]
    static async Task ElevenLabsAudioDecodesWithoutADevice()
    {
        // One silent MPEG-1 Layer III frame is 417 bytes at 128 kbps and 44.1 kHz.
        var frame=new byte[417];
        frame[0]=0xFF; frame[1]=0xFB; frame[2]=0x90; frame[3]=0x04;
        byte[] clip=Enumerable.Repeat(frame,12).SelectMany(bytes=>bytes).ToArray();
        try
        {
            using var reader=Speaker.Decode(clip);
            var samples=reader.ToSampleProvider();
            var buffer=new float[8192];
            int total=0;
            double loudest=0;
            for (int read;(read=samples.Read(buffer,0,buffer.Length))>0;total+=read)
                loudest=Math.Max(loudest,Speaker.Meter.LevelOf(buffer,0,read,reader.WaveFormat.Channels));
            Checks.Check(reader.WaveFormat.SampleRate==44100 && total>0 && loudest<.01,
                "MP3 speech audio decodes to 44.1 kHz PCM and silence reads as a resting meter");
        }
        catch (UserIssue e) { Checks.Skip("MP3 decoding: no MP3 codec on this machine · "+e.Message); }
        using var wave=Speaker.Decode(Tone());
        var tone=new float[4096];
        int count=wave.ToSampleProvider().Read(tone,0,tone.Length);
        double level=Speaker.Meter.LevelOf(tone,0,count,1);
        Checks.Check(Math.Abs(level-Math.Pow(.25/Math.Sqrt(2),2.0/3))<.02,$"A quarter-scale tone reads {level:F2} on the voice meter");
        Note($"Quarter-scale 440 Hz tone on the voice meter: {level:F3}");
        await Task.CompletedTask;
    }

    [Check]
    static async Task RealPlaybackReportsLevelAndStopsOnRequest()
    {
        if (!Speaker.HasOutput)
        {
            await RejectsWithoutOutput();
            Checks.Skip("Real playback: no audio output device on this machine");
            return;
        }
        var levels=new List<double>();
        var clock=Stopwatch.StartNew();
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try { await Speaker.Play(Tone(.4,.05f),levels.Add,limit.Token); }
        catch (UserIssue e) { Checks.Skip("Real playback: "+e.Message); return; }
        Checks.Check(levels.Count>3 && levels.Max()>.05 && levels.Last()==0 && clock.ElapsedMilliseconds>=300,
            "A clip plays on the default output, reports its level and ends at rest");
        using var stop=new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        clock.Restart();
        bool cancelled=false;
        try { await Speaker.Play(Tone(3,.05f),null,stop.Token); }
        catch (OperationCanceledException) { cancelled=true; }
        Checks.Check(cancelled && clock.ElapsedMilliseconds<1500,"Stopping cuts a long clip short");
    }

    static async Task RejectsWithoutOutput()
    {
        try { await Speaker.Play(Tone(.1)); }
        catch (UserIssue e) when (e.Message==Speaker.NoOutput)
        {
            Checks.Check(true,"Without an audio output, playback explains where to select one");
            return;
        }
        throw new Exception("Playback without an output did not explain itself");
    }

    [Check]
    static async Task WindowsVoiceSpeaksWhenTheKeyIsMissing()
    {
        byte[] clip;
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try { clip=await SystemLocalSpeech.Synthesize("Hello, this is Doom's Magic.",limit.Token); }
        catch (UserIssue e) { Checks.Skip("Windows voice: "+e.Message); return; }
        catch (OperationCanceledException) { Checks.Skip("Windows voice: synthesis did not finish in time"); return; }
        using (var reader=Speaker.Decode(clip))
            Checks.Check(reader.TotalTime>TimeSpan.FromMilliseconds(300) && reader.TotalTime<TimeSpan.FromSeconds(15),
                $"The Windows voice renders a {reader.TotalTime.TotalSeconds:F1} s clip without an audio device");
        using (var reader=Speaker.Decode(clip))
            Note($"Windows voice clip for \"Hello, this is Doom's Magic.\": {reader.TotalTime.TotalSeconds:F2} s, {reader.WaveFormat.SampleRate} Hz, {reader.WaveFormat.Channels} channel, {clip.Length} bytes");

        var recorder=new Recorder();
        var local=new Relay(recorder);
        var gates=new List<bool>();
        var output=new SpeechOutput(new SpeechSettings { Enabled=true,FallbackToLocalSpeech=true },new UserDefaults(),
            ()=>throw new UserIssue("Enter your ElevenLabs API key in Voice settings."),recorder,local,cooldown:TimeSpan.Zero);
        output.OnListeningGateChange=gates.Add;
        Checks.Check(output.SpeakReply("Speaking without a key"),"A reply is accepted with the Windows voice as fallback");
        await output.WaitUntilIdle().WaitAsync(TimeSpan.FromSeconds(20));
        Checks.Check(output.LastError==null && recorder.Sizes.Count==1 && gates.SequenceEqual(new[]{true,false}),
            "With no key saved, the reply is spoken by the Windows voice and the microphone gate reopens");

        using var early=new CancellationTokenSource();
        var pending=SystemLocalSpeech.Synthesize(string.Join(" ",Enumerable.Repeat("This sentence is long enough to be cut off.",40)),early.Token);
        early.Cancel();
        bool cancelled=false;
        try { await pending.WaitAsync(TimeSpan.FromSeconds(10)); }
        catch (OperationCanceledException) { cancelled=true; }
        Checks.Check(cancelled,"Stopping cancels the Windows voice while it renders");
    }

    [Check]
    static async Task SystemLocalSpeechIgnoresStaleUtteranceCallbacks()
    {
        // Long enough that both cancellations land while the voice is still rendering.
        string text=string.Join(" ",Enumerable.Repeat("This sentence is long enough to be cut off.",80));
        var speech=new SystemLocalSpeech();
        var staleLevels=new List<double>();
        var activeLevels=new List<double>();
        var stale=speech.Speak(text,staleLevels.Add);
        int before=staleLevels.Count;
        var active=speech.Speak(text,activeLevels.Add);

        static async Task<Exception?> Outcome(Task task)
        {
            try { await task.WaitAsync(TimeSpan.FromSeconds(10)); return null; }
            catch (Exception e) { return e; }
        }
        var superseded=await Outcome(stale);
        if (superseded is UserIssue { Message: SystemLocalSpeech.NoVoice })
        {
            speech.Stop();
            await Outcome(active);
            Checks.Skip("Stale Windows voice callbacks: "+superseded.Message);
            return;
        }
        Checks.Check(superseded is OperationCanceledException && !staleLevels.Skip(before).Contains(0) && !active.IsCompleted,
            "A superseded Windows voice clip ends as cancelled and leaves the current clip alone");

        var clock=Stopwatch.StartNew();
        speech.Stop();
        var stopped=await Outcome(active);
        if (stopped is UserIssue { Message: Speaker.NoOutput or SystemLocalSpeech.NoVoice })
        {
            Checks.Skip("Stopping the Windows voice: "+stopped.Message);
            return;
        }
        Checks.Check(stopped is OperationCanceledException && clock.ElapsedMilliseconds<3000,
            "Stopping cancels the current Windows voice clip promptly");
    }

    [Check]
    static async Task RecapPanelsShowAsStyledReplies()
    {
        var deck=new RecapDeck()
            .BuildPrimary(new[]{"Live portrait drawing","Bilingual translation","Spoken replies","Audience comments read aloud"})
            .RevisePrimary(append:new[]{"Dog photo edit"})
            .SetSecondary(new[]{"@alex","@peter"},largeText:false);
        var replies=deck.Replies();
        var stack=new StackPanel { Background=Ink("#D9DEE6"),HorizontalAlignment=HorizontalAlignment.Left,VerticalAlignment=VerticalAlignment.Top };
        var bubbles=replies.Select(_=>new Bubble { Margin=new(18),HorizontalAlignment=HorizontalAlignment.Left }).ToList();
        foreach (var bubble in bubbles) stack.Children.Add(bubble);
        var window=new Window { Content=stack,SizeToContent=SizeToContent.WidthAndHeight,WindowStartupLocation=WindowStartupLocation.CenterScreen,
            Topmost=true,ShowActivated=false,WindowStyle=WindowStyle.None,ResizeMode=ResizeMode.NoResize };
        window.Show();
        try
        {
            for (int i=0;i<replies.Count;i++) bubbles[i].Show(replies[i],new CGSize(1280,720));
            await Task.Delay(1500);
            Checks.Check(bubbles[0].Words.StartsWith("TODAY ON STREAM\n1. Live portrait drawing") && bubbles[0].Words.EndsWith("5. Dog photo edit") &&
                bubbles[1].Words=="FOLLOW ALONG\n1. @alex\n2. @peter","The recap and the follow along panel show as two numbered replies");
            Checks.Check(bubbles.All(bubble=>bubble.StyleInfo.Ink==0x58DBFF && bubble.StyleInfo.Fill==0x0B1220) &&
                bubbles[0].StyleInfo.Size==1.8 && bubbles[1].StyleInfo.Size==1.15 && bubbles[0].ActualHeight>bubbles[1].ActualHeight,
                "Recap panels are cyan on navy, with the large recap above the smaller follow along panel");
            VoicePreferences.Picture(stack,"speech-output-recap-deck.png");
            Note($"Recap panels in device-independent units: recap {bubbles[0].ActualWidth:F0} x {bubbles[0].ActualHeight:F0}, follow along {bubbles[1].ActualWidth:F0} x {bubbles[1].ActualHeight:F0}");
        }
        finally { window.Close(); }
    }

    /// Renders with the real Windows voice and hands the clip to a player that needs no device.
    sealed class Relay : LocalSpeechPlaying
    {
        readonly AudioPlaying player;
        public Relay(AudioPlaying player) { this.player=player; }
        public async Task Speak(string text,Action<double> onLevel,CancellationToken token=default) =>
            await player.Play(await SystemLocalSpeech.Synthesize(text,token),onLevel,token);
        public void Stop() { }
    }
}
#endif
