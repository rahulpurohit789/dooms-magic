namespace DoomsMagic;

public sealed class PlaybackMediaTests
{
    [Fact]
    public void CommandsCarryTheirDetails()
    {
        Assert.Equal(new PlaybackCommand.StartPlaylist("morning"), PlaybackCommand.Parse("Could you play my Morning playlist?"));
        Assert.Equal(new PlaybackCommand.StartPlaylist("focus"), PlaybackCommand.Parse("start playlist focus"));
        Assert.Equal(new PlaybackCommand.SeekVideo(90.5, true), PlaybackCommand.Parse("Seek video to 1:30.5 and pause"));
        Assert.Equal(new PlaybackCommand.SeekVideo(12, false), PlaybackCommand.Parse("seek player to 12 seconds"));
        Assert.Equal(new PlaybackCommand.InspectVideoInterval(5, 65), PlaybackCommand.Parse("Inspect video interval 5 to 1:05"));
        Assert.Equal(new PlaybackCommand.DiscoverLocalMedia("keynote", @"C:\Users\me\Videos"),
            PlaybackCommand.Parse(@"Find local videos for keynote in ""C:\Users\me\Videos"""));
        Assert.Equal(new PlaybackCommand.DiscoverLocalMedia(null, "~/Movies"), PlaybackCommand.Parse("List local media in ~/Movies."));
        Assert.Equal(new PlaybackCommand.SelectLocalMedia(@"D:\Clips\Final Cut.mp4"), PlaybackCommand.Parse(@"Open local video D:\Clips\Final Cut.mp4"));
        Assert.Equal(new PlaybackCommand.HitKeys(new[] { "C4", "D4", "E4" }), PlaybackCommand.Parse("Press piano keys C4, D4 E4."));
        Assert.Equal(new PlaybackCommand.PlayInstrumentPiece("Für Elise", false), PlaybackCommand.Parse("Play Für Elise on virtual piano"));
        Assert.Equal(new PlaybackCommand.AnalyzeVisualClues("/tmp/street.png", ClueMethod.VisualOnly),
            PlaybackCommand.Parse("Analyze visual clues without search in /tmp/street.png"));
        Assert.Equal(new PlaybackCommand.AnalyzeVisualClues("/tmp/street.png", ClueMethod.VisualWithSearch),
            PlaybackCommand.Parse("Compare visual clues on /tmp/street.png"));
        Assert.Equal(new PlaybackCommand.UpdateTextOverlay(OverlayPlacement.Left, false, true), PlaybackCommand.Parse("Move the overlay text to the left and smaller"));
        Assert.Equal(new PlaybackCommand.UpdateTextOverlay(null, true, false), PlaybackCommand.Parse("Make the overlay text bigger"));
        Assert.Equal(new PlaybackCommand.AdvanceFrame(1), PlaybackCommand.Parse("Next frame"));
        Assert.Null(PlaybackCommand.Parse("Advance 601 frames"));
        Assert.Null(PlaybackCommand.Parse("Advance 0 frames"));
        Assert.Null(PlaybackCommand.Parse("Do not pause the video"));
        Assert.Null(PlaybackCommand.Parse("What happens when I pause playback"));
    }

    [Fact]
    public void SearchCriteriaCombineSettingPersonAndClues()
    {
        var command = Assert.IsType<PlaybackCommand.SearchVideoFrames>(PlaybackCommand.Parse("Pause it when the man with sunglasses is on stage"));
        Assert.False(command.Refinement);
        Assert.Equal(new FrameSearchQuery(new[] { "person" }, "on stage", null, new[] { "sunglasses" }, true), command.Query);

        var found = Assert.IsType<PlaybackCommand.SearchVideoFrames>(PlaybackCommand.Parse("Find the speaker at a desk in the video"));
        Assert.False(found.Query.MustPauseOnMatch);
        Assert.Equal("desk", found.Query.RequiredSetting);

        var onStage = new FrameObservation(3, new HashSet<string> { "Person" }, "On Stage", new HashSet<string> { "Sunglasses" }, "");
        Assert.Equal((true, null), command.Query.Evaluate(onStage));
        Assert.Equal((false, "setting 'outdoors' does not match required 'on stage'"), command.Query.Evaluate(onStage with { Setting = "outdoors" }));
        Assert.Equal((false, "missing subject 'person'"), command.Query.Evaluate(onStage with { Subjects = new HashSet<string>() }));
        Assert.Equal((false, "missing visual clue 'sunglasses'"), command.Query.Evaluate(onStage with { Tags = new HashSet<string>() }));
        var excluded = new FrameSearchQuery(excludedSettings: new[] { "Outdoors" });
        Assert.Equal((false, "setting 'Outdoors' is excluded"), excluded.Evaluate(onStage with { Setting = "Outdoors" }));
    }

    [Fact]
    public async Task UnsupportedRequestsAndMissingMediaAreUserIssues()
    {
        var tools = new PlaybackTools();
        var display = new DesktopDisplay(7, CGRect.Zero);
        Assert.Equal("Unsupported playback or media request: 'Open TextEdit'.",
            (await Assert.ThrowsAsync<UserIssue>(() => tools.Perform("Open TextEdit", display))).Message);
        Assert.Equal("No active media player session to pause.",
            (await Assert.ThrowsAsync<UserIssue>(() => tools.Perform("Pause the video", display))).Message);
        Assert.Equal("Open a local media file before seeking.",
            (await Assert.ThrowsAsync<UserIssue>(() => tools.Perform("Seek video to 3", display))).Message);
        Assert.Equal("Select and open a local video before searching frames.",
            (await Assert.ThrowsAsync<UserIssue>(() => tools.Perform("Pause it when he is on stage", display))).Message);
        Assert.Equal("No local media folder or file is selected. Select a local folder or file first.",
            (await Assert.ThrowsAsync<UserIssue>(() => tools.DiscoverLocalMedia())).Message);
        Assert.Equal("Closed media player session.", await tools.Perform("Close player", display));
        Assert.Equal("Recorded 0 tool switch(es).", await tools.Perform("Check tool switches", display));
        Assert.Equal("Audio routing: browserAudible=false, systemOutput=true, incomingMic=false, sharedAudio=unknown, midiPermission=ask.",
            await tools.Perform("Check audio routing", display));
    }

    [Fact]
    public async Task MissingMediaToolIsAClearIssue()
    {
        string folder = Path.Combine(Path.GetTempPath(), "DoomsMagicPlaybackTools-" + Guid.NewGuid());
        Directory.CreateDirectory(folder);
        try
        {
            string clip = Path.Combine(folder, "Clip One #1 100%.mp4");
            File.WriteAllBytes(clip, new byte[16]);
            var vault = new LocalMediaVault(new FfmpegMediaDecoder(Array.Empty<string>()));
            var tools = new PlaybackTools(vault: vault);
            tools.AuthorizeLocalMedia(LocalMediaVault.FileUrl(folder));
            Assert.Equal(clip, LocalMediaVault.PathOf(vault.ResolveAuthorized(clip)));

            var open = await Assert.ThrowsAsync<UserIssue>(() => tools.OpenLocalMedia(LocalMediaVault.FileUrl(clip)));
            Assert.StartsWith("Install ffprobe to use this feature.", open.Message);
            var find = await Assert.ThrowsAsync<UserIssue>(() => tools.DiscoverLocalMedia());
            Assert.StartsWith("Install ffprobe", find.Message);

            // Pictures and the selection itself need no media tool.
            File.WriteAllBytes(Path.Combine(folder, "field.png"), LocalMediaVault.RenderAnnotatedFrame(null, 200, 100)!);
            File.Delete(clip);
            var items = await tools.DiscoverLocalMedia();
            var picture = Assert.Single(items);
            Assert.Equal((LocalMediaKind.Image, new MediaResolution(200, 100)), (picture.Kind, picture.Resolution));

            vault.Revoke(LocalMediaVault.FileUrl(folder));
            Assert.False(vault.IsAuthorized(LocalMediaVault.FileUrl(Path.Combine(folder, "field.png"))));
            Assert.Contains("outside explicitly selected", Assert.Throws<UserIssue>(() => vault.ResolveAuthorized(clip)).Message);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public async Task HiddenFilesAndOtherFormatsAreLeftOut()
    {
        string folder = Path.Combine(Path.GetTempPath(), "DoomsMagicPlaybackTools-" + Guid.NewGuid());
        Directory.CreateDirectory(Path.Combine(folder, "nested"));
        Directory.CreateDirectory(Path.Combine(folder, ".cache"));
        try
        {
            byte[] png = LocalMediaVault.RenderAnnotatedFrame(null)!;
            File.WriteAllBytes(Path.Combine(folder, "nested", "Pitch.PNG"), png);
            File.WriteAllBytes(Path.Combine(folder, ".cache", "thumb.png"), png);
            File.WriteAllBytes(Path.Combine(folder, ".hidden.png"), png);
            File.WriteAllText(Path.Combine(folder, "notes.txt"), "not media");
            var vault = new LocalMediaVault();
            vault.Authorize(LocalMediaVault.FileUrl(folder));
            var items = await vault.Discover();
            Assert.Equal(new[] { "Pitch.PNG" }, items.Select(item => item.FileName));
            Assert.Equal(new MediaResolution(640, 360), items[0].Resolution);
            Assert.Empty(await vault.Discover("goal"));
            Assert.Equal("Unsupported media format: notes.txt",
                (await Assert.ThrowsAsync<UserIssue>(() => vault.Inspect(LocalMediaVault.FileUrl(Path.Combine(folder, "notes.txt"))))).Message);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public async Task ClockTransportAdvancesOnlyWhilePlaying()
    {
        double now = 100;
        var transport = new ClockMediaTransport(() => now);
        await transport.Open(new Uri("file:///clip.mp4"), 10);
        now += 5;
        Assert.Equal(0, transport.PositionSeconds);
        transport.Play();
        now += 2.5;
        Assert.True(transport.IsPlaying);
        Assert.Equal(2.5, transport.PositionSeconds);
        transport.Pause();
        now += 30;
        Assert.Equal(2.5, transport.PositionSeconds);
        await transport.Seek(9);
        transport.Play();
        now += 4;
        Assert.Equal(10, transport.PositionSeconds);
        Assert.False(transport.IsPlaying);
    }

    [Fact]
    public async Task LocalPlayerFollowsItsTransport()
    {
        string folder = Path.Combine(Path.GetTempPath(), "DoomsMagicPlaybackTools-" + Guid.NewGuid());
        Directory.CreateDirectory(folder);
        try
        {
            string clip = Path.Combine(folder, "Match.mp4");
            File.WriteAllBytes(clip, new byte[16]);
            double now = 0;
            var vault = new LocalMediaVault(new FixedDecoder());
            vault.Authorize(LocalMediaVault.FileUrl(clip));
            var player = new LocalAVMediaPlayer(vault, new ClockMediaTransport(() => now));
            var tools = new PlaybackTools(vault: vault, player: player);
            var display = new DesktopDisplay(1, CGRect.Zero);

            Assert.Contains("was not found", (await Assert.ThrowsAsync<UserIssue>(() => tools.Perform("Play my warmup playlist", display))).Message);
            player.RegisterPlaylist("Warmup", new[] { LocalMediaVault.FileUrl(clip) });
            Assert.Equal("Started 'warmup' in Local media player: Match.mp4 [playing, 0:00.0, audible=true].",
                await tools.Perform("Play my warmup playlist", display));

            now += 3;
            var verification = await tools.VerifyAdvancingPosition(0);
            Assert.False(verification.PositionAdvanced);
            tools.Sleep = (_, _) => { now += 1; return Task.CompletedTask; };
            Assert.True((await tools.VerifyAdvancingPosition(80)).Verified);

            Assert.Equal("Muted Local media player (transport=playing, audible=false).", await tools.Perform("Mute playback", display));
            Assert.Equal("Paused Local media player at 0:04.0. Player audible=false; unrelated audio audible=false.",
                await tools.Perform("Pause the video", display));
            Assert.Equal("Seeked 'Match.mp4' to 1:05.0 [paused].", await tools.Perform("Seek video to 1:05 and pause", display));
            // Times round as the Mac prints them.
            Assert.Equal("Seeked 'Match.mp4' to 0:01.2 [paused].", await tools.Perform("Seek video to 1.25", display));
            Assert.Equal("Seeked 'Match.mp4' to 0:00.3 [paused].", await tools.Perform("Seek video to 0.35", display));
            Assert.Equal("Seeked 'Match.mp4' to 0:09.9 [paused].", await tools.Perform("Seek video to 9.95", display));
            await tools.Perform("Seek video to 1:05 and pause", display);
            Assert.Contains("outside media duration", (await Assert.ThrowsAsync<UserIssue>(() => tools.Perform("Seek video to 500", display))).Message);
            Assert.Equal("Player Local media player: Match.mp4 [paused, icon=pause.fill, pos=1:05.0, muted=true, hasAudio=true, audible=false].",
                await tools.Perform("Playback status", display));

            now += 60;
            Assert.Equal(65, (await tools.InspectPlaybackState()).PositionSeconds);
            await tools.Perform("Resume playback", display);
            now += 100;
            var ended = await tools.InspectPlaybackState();
            Assert.Equal((PlaybackTransportState.Paused, 90.0), (ended.Transport, ended.PositionSeconds));
            Assert.Equal("Stopped host playback independently of assistant state.", await tools.Perform("Stop playback", display));
            Assert.Equal(PlaybackTransportState.Stopped, (await tools.InspectPlaybackState()).Transport);

            // Each opened file and each playlist starts with its sound on.
            await tools.Perform("Mute playback", display);
            Assert.False((await player.OpenMedia(LocalMediaVault.FileUrl(clip))).IsMuted);
            await tools.Perform("Mute playback", display);
            Assert.False((await player.StartPlaylist("Warmup")).IsMuted);
        }
        finally { Directory.Delete(folder, true); }
    }

    sealed class UnplayableTransport : MediaTransport
    {
        readonly ClockMediaTransport clock = new(() => 0);
        public Task Open(Uri url, double durationSeconds, CancellationToken token = default) => clock.Open(url, durationSeconds, token);
        public void Play() { }
        public void Pause() => clock.Pause();
        public Task Seek(double seconds, CancellationToken token = default) => clock.Seek(seconds, token);
        public double PositionSeconds => clock.PositionSeconds;
        public bool IsPlaying => false;
        public bool IsMuted { get => true; set { } }
        public string? Failure => "No decoder for this file.";
    }

    [Fact]
    public async Task AFileThatCannotPlayIsNeverReportedAsPlaying()
    {
        string folder = Path.Combine(Path.GetTempPath(), "DoomsMagicPlaybackTools-" + Guid.NewGuid());
        Directory.CreateDirectory(folder);
        try
        {
            string clip = Path.Combine(folder, "Match.mp4");
            File.WriteAllBytes(clip, new byte[16]);
            var vault = new LocalMediaVault(new FixedDecoder());
            vault.Authorize(LocalMediaVault.FileUrl(clip));
            var player = new LocalAVMediaPlayer(vault, new UnplayableTransport());
            await player.OpenMedia(LocalMediaVault.FileUrl(clip));
            Assert.Equal("Windows could not play 'Match.mp4': No decoder for this file.",
                (await Assert.ThrowsAsync<UserIssue>(() => player.Resume())).Message);
            player.RegisterPlaylist("Warmup", new[] { LocalMediaVault.FileUrl(clip) });
            await Assert.ThrowsAsync<UserIssue>(() => player.StartPlaylist("Warmup"));
            var state = await player.CurrentState();
            Assert.Equal((PlaybackTransportState.Paused, 0.0, true), (state.Transport, state.PositionSeconds, state.IsMuted));
            // Seeking still works, so frame search and markings keep their place.
            Assert.Equal(12, (await player.Seek(12, pause: true)).PositionSeconds);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public async Task NamesWithPercentSignsAreFoundAndStayInside()
    {
        string folder = Path.Combine(Path.GetTempPath(), "DoomsMagicPlaybackTools-" + Guid.NewGuid());
        Directory.CreateDirectory(Path.Combine(folder, "a%2F..%2Fb"));
        try
        {
            var names = new List<string> { "Movie%201.mp4", "50%25off.mp4", "a%41.mp4", "Clip #1 100%.mp4" };
            if (!OperatingSystem.IsWindows()) names.Add("x?y.mp4");
            foreach (string name in names) File.WriteAllBytes(Path.Combine(folder, name), new byte[16]);
            string planted = Path.Combine(folder, "a%2F..%2Fb", "c%2F..%2F..%2Fd.mp4");
            File.WriteAllBytes(planted, new byte[16]);
            var vault = new LocalMediaVault(new FixedDecoder());
            vault.Authorize(LocalMediaVault.FileUrl(folder));

            foreach (string name in names)
            {
                string path = Path.Combine(folder, name);
                Assert.Equal(path, LocalMediaVault.PathOf(LocalMediaVault.FileUrl(path)));
                Assert.Equal(name, (await vault.Inspect(LocalMediaVault.FileUrl(path))).FileName);
            }
            var found = (await vault.Discover()).Select(item => item.FileName).ToList();
            Assert.Equal(names.Append("c%2F..%2F..%2Fd.mp4").Order(StringComparer.Ordinal), found.Order(StringComparer.Ordinal));
            // A name that looks like an escaped way out of the folder is only a name inside it.
            Assert.Equal(planted, LocalMediaVault.PathOf(vault.ResolveAuthorized(planted)));
        }
        finally { Directory.Delete(folder, true); }
    }

    sealed class FixedDecoder : MediaDecoder
    {
        public Task<MediaProbe> Probe(string path, CancellationToken token = default) =>
            Task.FromResult(new MediaProbe(90, true, true, new MediaResolution(1920, 1080)));
        public Task<DecodedFrame?> Frame(string path, double seconds, int width, int height, CancellationToken token = default) =>
            Task.FromResult<DecodedFrame?>(new DecodedFrame(width, height, new byte[width * height * 3]));
    }

    [Fact]
    public async Task FramesAreSampledInsideTheIntervalAndScaled()
    {
        string folder = Path.Combine(Path.GetTempPath(), "DoomsMagicPlaybackTools-" + Guid.NewGuid());
        Directory.CreateDirectory(folder);
        try
        {
            string clip = Path.Combine(folder, "Match.mp4");
            File.WriteAllBytes(clip, new byte[16]);
            var vault = new LocalMediaVault(new FixedDecoder());
            var url = vault.Authorize(LocalMediaVault.FileUrl(clip));
            var frames = await vault.ExtractFrames(url, (10, 20), 3, includePNG: true);
            Assert.Equal(new[] { 10.0, 15.0, 20.0 }, frames.Select(frame => frame.TimestampSeconds));
            Assert.All(frames, frame => Assert.Equal((640, 360, 0.0), (frame.Width, frame.Height, frame.AverageLuminance)));
            Assert.Equal(0, frames[0].HammingDistance(frames[1]));
            Assert.Equal(new byte[] { 137, 80, 78, 71 }, frames[0].PngData![..4]);

            var end = await vault.ExtractFrames(url, (0, 500), 2);
            Assert.Equal(89.95, end[^1].TimestampSeconds, 6);
            Assert.Single(await vault.ExtractFrames(url, (30, 30), 9));
            Assert.Equal("Invalid video interval: end time must be at or after start time.",
                (await Assert.ThrowsAsync<UserIssue>(() => vault.ExtractFrames(url, (40, 20)))).Message);

            // The frame is drawn under the markings, and the result is a picture of the same size.
            var marked = LocalMediaVault.RenderAnnotatedFrame(frames[0].PngData, 640, 360, new[]
            {
                new FieldMarking("clip", 10, new FieldMarkingKind.Circle(new NormalizedPoint(0.5, 0.5), 0.2)),
                new FieldMarking("clip", 10, new FieldMarkingKind.Text("Offside", OverlayPlacement.Bottom, NormalizedPoint.DefaultPosition(OverlayPlacement.Bottom), 26))
            })!;
            var plain = LocalMediaVault.RenderAnnotatedFrame(frames[0].PngData, 640, 360)!;
            Assert.NotEqual(plain, marked);
            File.WriteAllBytes(Path.Combine(folder, "marked.png"), marked);
            vault.Authorize(LocalMediaVault.FileUrl(folder));
            Assert.Equal(new MediaResolution(640, 360), (await vault.Inspect(LocalMediaVault.FileUrl(Path.Combine(folder, "marked.png")))).Resolution);

            // Where ffmpeg is installed, it reads the picture too: the field, the ring and the dark text box.
            if (FfmpegMediaDecoder.IsInstalled)
            {
                var read = await new FfmpegMediaDecoder().Frame(Path.Combine(folder, "marked.png"), 0, 640, 360);
                Assert.NotNull(read);
                (int, int, int) At(int x, int y) => (read!.Rgb[(y * 640 + x) * 3], read.Rgb[(y * 640 + x) * 3 + 1], read.Rgb[(y * 640 + x) * 3 + 2]);
                Assert.Equal((0, 0, 0), At(20, 20));
                var ring = At(392, 180);
                Assert.True(ring is ( > 230, > 190, < 60), ring.ToString());
                Assert.Equal((0, 0, 0), At(320, 316));
                var edge = At(320, 296);
                Assert.True(edge is ( > 150, > 150, > 150), edge.ToString());
            }
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public void MeasuredSoundIsSortedByWhoMakesIt()
    {
        Assert.Equal(AudioSourceKind.PlayerPlayback, AudioAttribution.Classify(new("Doom's Magic", 10, 0.4, false), 10));
        Assert.Equal(AudioSourceKind.BrowserAudio, AudioAttribution.Classify(new("msedge.exe", 11, 0.4, false), 10));
        Assert.Equal(AudioSourceKind.UnrelatedAudio, AudioAttribution.Classify(new("Spotify", 12, 0.4, false), 10));
        Assert.Equal(AudioSourceKind.SystemOutput, AudioAttribution.Classify(new("", 0, 0.4, false, true), 10));

        var tools = new PlaybackTools();
        tools.SetAudioChannel(AudioSourceKind.AssistantSpeech, true, false, detail: "Assistant speaking");
        tools.SetAudioChannel(AudioSourceKind.PlayerPlayback, true, false, detail: "Local media player: Match.mp4 [playing]");
        tools.ApplyAudioReading(new AudioAttributionReading(new AudioSessionSample[]
        {
            new("Doom's Magic", 10, 0.3, false),
            new("chrome", 11, 0, false),
            new("Spotify", 12, 0.2, false),
            new("vlc", 13, 0.1, true)
        }, false, 0.5, true), 10);
        var channels = tools.AudioAttributionSnapshot();
        Assert.True(channels[AudioSourceKind.AssistantSpeech].IsAudible);
        Assert.True(channels[AudioSourceKind.PlayerPlayback].IsAudible);
        Assert.EndsWith("measured audible", channels[AudioSourceKind.PlayerPlayback].Detail);
        Assert.False(channels[AudioSourceKind.BrowserAudio].IsActive);
        Assert.True(channels[AudioSourceKind.UnrelatedAudio].IsAudible);
        Assert.Equal("Sounding: Spotify, vlc", channels[AudioSourceKind.UnrelatedAudio].Detail);
        Assert.True(channels[AudioSourceKind.SystemOutput].IsAudible);
        Assert.True(channels[AudioSourceKind.IncomingMicrophone].IsActive);

        // The player muted in the mixer and a muted output are both silence, however the transport reads.
        tools.ApplyAudioReading(new AudioAttributionReading(new AudioSessionSample[]
        {
            new("Doom's Magic", 10, 0, true),
            new("vlc", 13, 0.1, true)
        }, true, 0, false), 10);
        channels = tools.AudioAttributionSnapshot();
        Assert.False(channels[AudioSourceKind.PlayerPlayback].IsAudible);
        Assert.Equal("Local media player: Match.mp4 [playing] · measured silent", channels[AudioSourceKind.PlayerPlayback].Detail);
        Assert.False(channels[AudioSourceKind.UnrelatedAudio].IsAudible);
        Assert.True(channels[AudioSourceKind.UnrelatedAudio].IsActive);
        Assert.False(channels[AudioSourceKind.SystemOutput].IsAudible);
    }

    [Fact]
    public async Task AudioIsMeasuredOffTheCallersThreadAndAppliedAfter()
    {
        int measured = 0;
        var tools = new PlaybackTools();
        tools.MeasureAudio = token => Task.Run<AudioAttributionReading?>(() =>
        {
            measured++;
            return new AudioAttributionReading(new List<AudioSessionSample> { new("Spotify", 12, 0.4, false) }, false, 0.4, false);
        }, token);
        await tools.Perform("Check audio routing", new DesktopDisplay(1, CGRect.Zero));
        Assert.Equal(1, measured);
        Assert.True(tools.AudioChannels.Values.Any(channel => channel.IsAudible));
    }

    [Fact]
    public async Task SystemPlayerPressesAKeyOnlyWhenItCanVerifyTheResult()
    {
        var sessions = new List<AudioSessionSample> { new("Doom's Magic", 10, 0.6, false), new("Spotify", 12, 0.3, false) };
        var pressed = new List<MediaKey>();
        bool responds = true;
        var player = new SystemMediaPlayer(
            _ => Task.FromResult<AudioAttributionReading?>(new AudioAttributionReading(sessions.ToList(), false, 0.5, false)),
            key =>
            {
                pressed.Add(key);
                if (!responds) return;
                var spotify = sessions[1];
                sessions[1] = spotify with { Peak = key == MediaKey.PlayPause && spotify.Peak == 0 ? 0.3 : 0 };
            },
            ownProcessId: 10,
            title: process => process == 12 ? "Morning Sun - Lo-Fi Collective" : null,
            mute: (process, muted) => sessions[1] = sessions[1] with { IsMuted = muted })
        { Sleep = (_, _) => Task.CompletedTask };
        var tools = new PlaybackTools(player: player) { Sleep = (_, _) => Task.CompletedTask };
        var display = new DesktopDisplay(1, CGRect.Zero);

        var playing = await tools.InspectPlaybackState();
        Assert.Equal(("Spotify", "Morning Sun - Lo-Fi Collective", PlaybackTransportState.Playing), (playing.PlayerName, playing.TrackTitle, playing.Transport));
        // Without a position to read, playback is never reported as verified.
        Assert.False((await tools.VerifyAdvancingPosition(0)).Verified);

        Assert.StartsWith("Paused Spotify at 0:00.0.", await tools.Perform("Pause Spotify", display));
        Assert.Equal(new[] { MediaKey.PlayPause }, pressed);
        Assert.Equal("No audible player to pause.", (await Assert.ThrowsAsync<UserIssue>(() => tools.Perform("Pause music", display))).Message);
        Assert.Equal(new[] { MediaKey.PlayPause }, pressed);

        Assert.StartsWith("Resumed Spotify", await tools.Perform("Resume music", display));
        Assert.StartsWith("Muted Spotify (transport=playing, audible=false)", await tools.Perform("Mute audio", display));
        Assert.True(sessions[1].IsMuted);
        await tools.Perform("Unmute audio", display);

        // A player that ignores the key is reported, and the key is not pressed again.
        responds = false;
        var ignored = await Assert.ThrowsAsync<UserIssue>(() => tools.Perform("Pause music", display));
        Assert.Equal("Spotify kept playing and did not respond to the media key. Pause it in the player.", ignored.Message);
        Assert.Equal(3, pressed.Count);

        responds = true;
        await tools.Perform("Stop music", display);
        Assert.Equal(MediaKey.Stop, pressed[^1]);
        Assert.Equal(PlaybackTransportState.Stopped, (await tools.InspectPlaybackState()).Transport);
        Assert.Contains("cannot seek", (await Assert.ThrowsAsync<UserIssue>(() => tools.Perform("Seek player to 5", display))).Message);
    }
}
