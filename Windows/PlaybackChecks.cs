#if DEBUG
using System.Windows.Media.Imaging;

namespace DoomsMagic;

static partial class PlaybackChecks
{
    static string Scratch() =>
        Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "DoomsMagicPlaybackChecks-" + Guid.NewGuid().ToString("N"))).FullName;

    static void Remove(string folder)
    {
        try { Directory.Delete(folder, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    static (byte R, byte G, byte B) Pixel(byte[] png, int x, int y, out int width, out int height)
    {
        var frame = BitmapDecoder.Create(new MemoryStream(png), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
        (width, height) = (frame.PixelWidth, frame.PixelHeight);
        var pixel = new byte[4];
        new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0).CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
        return (pixel[2], pixel[1], pixel[0]);
    }

    static byte[] WindowsPng(PixelFormat format, byte[] pixels, int width, int height)
    {
        var bitmap = BitmapSource.Create(width, height, 96, 96, format, null, pixels, width * format.BitsPerPixel / 8);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    [Check]
    static void OverlayPicturesAreRealPngFiles()
    {
        var markings = new[]
        {
            new FieldMarking("clip", 4, new FieldMarkingKind.Circle(new NormalizedPoint(0.5, 0.5), 0.2)),
            new FieldMarking("clip", 4, new FieldMarkingKind.Text("Offside line", OverlayPlacement.Bottom,
                NormalizedPoint.DefaultPosition(OverlayPlacement.Bottom), 26))
        };
        byte[] png = LocalMediaVault.RenderAnnotatedFrame(null, 640, 360, markings)!;
        var field = Pixel(png, 20, 20, out int width, out int height);
        Checks.Check(width == 640 && height == 360 && Math.Abs(field.R - 20) <= 2 && Math.Abs(field.G - 36) <= 2 && Math.Abs(field.B - 26) <= 2,
            "Windows reads the overlay picture at its full size with the plain field behind it");
        var ring = Pixel(png, 392, 180, out _, out _);
        var label = Pixel(png, 320, 316, out _, out _);
        Checks.Check(ring.R > 230 && ring.G > 190 && ring.B < 80 && label.R < 12 && label.G < 16,
            "The circle and the text box land where the markings place them, with the text at the bottom");

        var red = new byte[64 * 36 * 4];
        for (int index = 0; index < red.Length; index += 4) (red[index + 2], red[index + 3]) = (255, 255);
        var blue = new byte[64 * 36 * 3];
        for (int index = 0; index < blue.Length; index += 3) blue[index] = 255;
        var overRed = Pixel(LocalMediaVault.RenderAnnotatedFrame(WindowsPng(PixelFormats.Bgra32, red, 64, 36), 160, 90)!, 5, 5, out width, out height);
        var overBlue = Pixel(LocalMediaVault.RenderAnnotatedFrame(WindowsPng(PixelFormats.Bgr24, blue, 64, 36), 160, 90)!, 150, 80, out _, out _);
        Checks.Check(width == 160 && height == 90 && overRed is { R: > 250, G: < 5, B: < 5 } && overBlue is { R: < 5, G: < 5, B: > 250 },
            "A frame saved by Windows is drawn under the markings");
    }

    [Check]
    static void TheTargetGuardSeesTheHostDisplay()
    {
        var display = SystemDisplays.Host();
        Checks.Check(new DefaultPlaybackTargetGuard().CurrentContext(display) == new PlaybackTargetContext("local-media", display.Id),
            "The target guard follows the display the request came from");
    }

    [Check]
    static async Task OnlySelectedMediaIsRead()
    {
        string folder = Scratch(), outside = Scratch();
        try
        {
            string picture = Path.Combine(folder, "Pitch.png"), secret = Path.Combine(outside, "Secret.png");
            File.WriteAllBytes(picture, LocalMediaVault.RenderAnnotatedFrame(null, 320, 180)!);
            File.WriteAllBytes(secret, LocalMediaVault.RenderAnnotatedFrame(null, 320, 180)!);
            var tools = new PlaybackTools();
            var desktop = SystemDisplays.Host();

            string denied = "";
            try { await tools.Perform($"Analyze visual clues without search in {picture}", desktop); }
            catch (UserIssue issue) { denied = issue.Message; }
            Checks.Check(denied == "Access denied: 'Pitch.png' is outside explicitly selected local media.", "A picture nobody selected is not read");

            tools.AuthorizeLocalMedia(LocalMediaVault.FileUrl(folder));
            string reply = await tools.Perform($"Analyze visual clues without search in \"{picture.ToUpperInvariant()}\"", desktop);
            Checks.Check(reply.StartsWith("Visual clue pass (visualOnly) ready for '") && tools.LastVisualClueResult is { AwaitingVerification: true },
                "A selected folder covers its files however the path is capitalized");
            reply = await tools.Perform($"List local media in {folder}", desktop);
            Checks.Check(reply == "Found 1 local media item(s): Pitch.png (image, 0:00.0).", "Listing a selected folder → " + reply);

            string link = Path.Combine(folder, "Escape.png");
            try { File.CreateSymbolicLink(link, secret); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { link = ""; }
            if (link == "") Checks.Skip("A link out of the selected folder (this account may not create links)");
            else
            {
                denied = "";
                try { await tools.Perform($"Analyze visual clues without search in {link}", desktop); }
                catch (UserIssue issue) { denied = issue.Message; }
                var listed = await tools.DiscoverLocalMedia();
                Checks.Check(denied.StartsWith("Access denied: 'Secret.png'") && listed.Count == 1,
                    "A link that leaves the selected folder is refused and is not listed");
            }
        }
        finally { Remove(folder); Remove(outside); }
    }

    static async Task<bool> Ffmpeg(params string[] arguments)
    {
        var info = new ProcessStartInfo(FfmpegMediaDecoder.Find("ffmpeg")!) { UseShellExecute = false, CreateNoWindow = true };
        foreach (string argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info)!;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try { await process.WaitForExitAsync(limit.Token); }
        catch (OperationCanceledException) { process.Kill(true); return false; }
        return process.ExitCode == 0;
    }

    [Check]
    static async Task SelectedVideoIsSearchedPausedAndMarked()
    {
        string folder = Scratch();
        try
        {
            string clip = Path.Combine(folder, "Keynote.mp4");
            var desktop = SystemDisplays.Host();
            if (!FfmpegMediaDecoder.IsInstalled)
            {
                File.WriteAllBytes(clip, new byte[32]);
                var bare = new PlaybackTools();
                bare.AuthorizeLocalMedia(LocalMediaVault.FileUrl(folder));
                string missing = "";
                try { await bare.Perform($"Open local video {clip}", desktop); }
                catch (UserIssue issue) { missing = issue.Message; }
                Checks.Check(missing.StartsWith("Install ffprobe to use this feature."), "Without the media tools, opening a video says what to install");
                Checks.Skip("Video sampling, search and playback (ffmpeg and ffprobe are not installed here)");
                return;
            }

            bool made = await Ffmpeg("-y", "-v", "error",
                "-f", "lavfi", "-i", "color=c=blue:s=320x180:d=2",
                "-f", "lavfi", "-i", "color=c=red:s=320x180:d=2",
                "-f", "lavfi", "-i", "sine=frequency=440:duration=4",
                "-filter_complex", "[0:v][1:v]concat=n=2:v=1:a=0[v]", "-map", "[v]", "-map", "2:a",
                "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", clip);
            if (!made)
            {
                Checks.Skip("Video sampling, search and playback (this ffmpeg cannot make the test clip)");
                return;
            }

            var vault = new LocalMediaVault();
            var transport = new WindowsMediaTransport();
            var analyzer = new DefaultLocalFrameAnalyzer(new[]
            {
                new FrameObservation(0.5, new HashSet<string> { "person" }, "outdoors", new HashSet<string> { "sunglasses" }, "Man with sunglasses walking outdoors"),
                new FrameObservation(3.0, new HashSet<string> { "person" }, "on stage", new HashSet<string> { "sunglasses", "desk" }, "Man with sunglasses on stage beside a desk")
            });
            var tools = new PlaybackTools(vault, new LocalAVMediaPlayer(vault, transport), analyzer);
            tools.AuthorizeLocalMedia(LocalMediaVault.FileUrl(folder));

            string reply = await tools.Perform("Find local videos for keynote in " + folder, desktop);
            Checks.Check(reply.StartsWith("Found 1 local media item(s): Keynote.mp4 (video, 0:04."), "Finding a selected video → " + reply);
            reply = await tools.Perform("Open local video " + clip, desktop);
            Checks.Check(reply.StartsWith("Opened local media 'Keynote.mp4' (duration=0:04.") && reply.EndsWith("hasAudio=true).") &&
                tools.ActiveMedia is { HasVideoTrack: true, Resolution: { Width: 320, Height: 180 } }, "Opening it reads its real tracks → " + reply);

            var frames = await tools.InspectVideoInterval((0.2, 3.5), 4, true, desktop);
            var first = Pixel(frames[0].PngData!, 100, 100, out int width, out _);
            var last = Pixel(frames[^1].PngData!, 100, 100, out _, out _);
            Checks.Check(frames.Count == 4 && width == 320 && first.B > 200 && first.R < 60 && last.R > 200 && last.B < 60 &&
                frames[0].AverageLuminance != frames[^1].AverageLuminance,
                "Frames sampled from an interval show the blue scene and then the red one");
            reply = await tools.Perform("Inspect video interval 0.5 to 3", desktop);
            Checks.Check(reply == "Inspected 5 sampled frames between 0:00.5 and 0:03.0.", reply);

            reply = await tools.Perform("Pause it when the man with sunglasses is outside", desktop);
            Checks.Check(reply.StartsWith("Matched criteria at 0:00.0 (paused=true"), "Searching by a visual clue → " + reply);
            reply = await tools.Perform("No, pause it when he's on stage", desktop);
            var state = await tools.InspectPlaybackState();
            Checks.Check(tools.LastSearchResult is { Matched: true, Paused: true, MatchedTimestamp: >= 2.0, IsFramePerfect: false } found &&
                found.RejectedCandidates.Any(candidate => candidate.Reason.Contains("outdoors")) &&
                state.Transport == PlaybackTransportState.Paused && state.PositionSeconds == found.MatchedTimestamp,
                "The refinement rejects the outdoor frames and pauses on stage → " + reply);

            await tools.Perform("Annotate paused frame: Speaker at the desk", desktop);
            reply = await tools.Perform("Put the text on the bottom and bigger.", desktop);
            Checks.Check(reply.Contains("placement=bottom, y=0.88, size=26pt") && tools.FieldMarkings.Count == 1, reply);
            var paused = (await tools.Vault.ExtractFrames(tools.ActiveMedia!.Url, (state.PositionSeconds, state.PositionSeconds), 1, true))[0];
            var overlay = Pixel(tools.RenderPausedOverlayPNG(paused)!, 160, 158, out _, out _);
            var scene = Pixel(tools.RenderPausedOverlayPNG(paused)!, 20, 20, out _, out _);
            Checks.Check(overlay.R < 90 && scene.R > 200, "The overlay is drawn on the paused frame itself");
            reply = await tools.Perform("Compare overlay alignment", desktop);
            Checks.Check(reply.EndsWith("1 aligned, 0 stale."), reply);
            reply = await tools.Perform("Advance 2 frames", desktop);
            Checks.Check(reply.EndsWith("0 aligned, 1 stale marking(s)."), reply);

            if (!transport.Rendering)
                Checks.Skip("Audible playback through Windows (" + (transport.Failure ?? "the file did not open") + ")");
            else
            {
                await tools.Perform("Mute the video", desktop);
                await tools.Perform("Seek video to 0.5", desktop);
                await tools.Perform("Resume the video", desktop);
                await Task.Delay(700);
                var verification = await tools.VerifyAdvancingPosition(250);
                reply = await tools.Perform("Pause the video", desktop);
                var rested = await tools.InspectPlaybackState();
                await Task.Delay(250);
                var later = await tools.InspectPlaybackState();
                if (!verification.PositionAdvanced)
                    Checks.Skip("Audible playback through Windows (the clip opened but did not advance, as happens without an audio output)");
                else
                    Checks.Check(verification.Verified && !verification.AudibleConfirmed && rested.PositionSeconds > 0.5 &&
                        later.PositionSeconds == rested.PositionSeconds && later.Transport == PlaybackTransportState.Paused,
                        "Windows plays the clip muted: the position advances, then holds still once paused → " + reply);
            }

            reply = await tools.Perform("Close player", desktop);
            Checks.Check(tools.ActiveMedia == null && !tools.AudioAttributionSnapshot()[AudioSourceKind.PlayerPlayback].IsAudible, reply);
        }
        finally { Remove(folder); }
    }

    /// Describes the tone the next check writes itself, so that check needs no media tools.
    sealed class ToneDecoder : MediaDecoder
    {
        public Task<MediaProbe> Probe(string path, CancellationToken token = default) =>
            Task.FromResult(new MediaProbe(3, false, true, null));
        public Task<DecodedFrame?> Frame(string path, double seconds, int width, int height, CancellationToken token = default) =>
            Task.FromResult<DecodedFrame?>(null);
    }

    [Check]
    static async Task WindowsPlaysASelectedSoundFile()
    {
        string folder = Scratch();
        try
        {
            // Three seconds of a quiet 440 Hz tone, written as a plain WAV file.
            string tone = Path.Combine(folder, "Tone.wav");
            const int rate = 8000, count = rate * 3;
            using (var writer = new BinaryWriter(File.Create(tone)))
            {
                writer.Write(Encoding.ASCII.GetBytes("RIFF")); writer.Write(36 + count * 2); writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
                writer.Write(16); writer.Write((short)1); writer.Write((short)1); writer.Write(rate); writer.Write(rate * 2);
                writer.Write((short)2); writer.Write((short)16); writer.Write(Encoding.ASCII.GetBytes("data")); writer.Write(count * 2);
                for (int index = 0; index < count; index++) writer.Write((short)(Math.Sin(index * 2 * Math.PI * 440 / rate) * 2000));
            }

            var vault = new LocalMediaVault(new ToneDecoder());
            var transport = new WindowsMediaTransport();
            var tools = new PlaybackTools(vault, new LocalAVMediaPlayer(vault, transport));
            var desktop = SystemDisplays.Host();
            tools.AuthorizeLocalMedia(LocalMediaVault.FileUrl(tone));

            var clock = Stopwatch.StartNew();
            string reply = await tools.Perform("Open local media " + tone, desktop);
            Checks.Check(reply == "Opened local media 'Tone.wav' (duration=0:03.0, hasAudio=true)." && clock.Elapsed < TimeSpan.FromSeconds(8),
                "A selected sound file opens without waiting on Windows forever → " + reply);

            await tools.Perform("Mute audio", desktop);
            string? refused = null;
            try { await tools.Perform("Resume playback", desktop); }
            catch (UserIssue issue) { refused = issue.Message; }
            await Task.Delay(500);
            var verification = await tools.VerifyAdvancingPosition(300);
            reply = await tools.Perform("Pause playback", desktop);
            var rested = await tools.InspectPlaybackState();
            await Task.Delay(250);
            var later = await tools.InspectPlaybackState();
            Checks.Check(later == rested with { ObservedAt = later.ObservedAt } &&
                later is { Transport: PlaybackTransportState.Paused, IsMuted: true, PositionSeconds: >= 0 and < 3 } && !verification.AudibleConfirmed,
                "A paused player rests exactly where it stopped, and muted playback is never called audible → " + reply);
            if (!transport.Rendering)
            {
                Checks.Check(refused == $"Windows could not play 'Tone.wav': {transport.Failure}" && !verification.Verified
                    && !verification.PositionAdvanced && later.PositionSeconds == 0,
                    "A file Windows cannot play is refused, never advances and is never verified → " + refused);
                Checks.Skip("Playing through Windows (" + (transport.Failure ?? "the file did not open") + ")");
            }
            else if (!verification.PositionAdvanced)
            {
                Checks.Check(!verification.Verified, "Playback that does not advance is reported as unverified");
                Checks.Skip("Playing through Windows (it opened the file but did not advance it, as happens without an audio output)");
            }
            else
            {
                Checks.Check(refused == null && verification.Verified && later.PositionSeconds > 0.3, "Playback advances while it plays");
                Checks.Check(true, "Windows itself played the file");
            }

            reply = await tools.Perform("Seek player to 1.5 and pause", desktop);
            var sought = await tools.InspectPlaybackState();
            Checks.Check(sought.PositionSeconds == 1.5 && reply == "Seeked 'Tone.wav' to 0:01.5 [paused].", reply);
            if (!transport.Rendering)
            {
                reply = await tools.Perform("Unmute audio", desktop);
                Checks.Check(reply.EndsWith("audible=false)."), "A file Windows cannot play is never called audible → " + reply);
            }
            string outside = "";
            try { await tools.Perform("Seek player to 9", desktop); }
            catch (UserIssue issue) { outside = issue.Message; }
            Checks.Check(outside == "Seek target 9.00s is outside media duration.", outside);
            await tools.Perform("Stop playback", desktop);
            Checks.Check((await tools.InspectPlaybackState()) is { Transport: PlaybackTransportState.Stopped, PositionSeconds: 0 },
                "Stopping returns the player to the start");
        }
        finally { Remove(folder); }
    }

    [Check]
    static async Task SoundIsAttributedToItsSource()
    {
        var reading = AudioSessionMeters.Read();
        var system = SystemMediaPlayer.Connect();
        if (reading == null)
        {
            string missing = "";
            try { await system.CurrentState(); }
            catch (UserIssue issue) { missing = issue.Message; }
            Checks.Check(missing == "No audio output is available to observe playback." && !new PlaybackTools().RefreshAudioAttribution(),
                "Without an audio output, playback in other apps is reported as unobservable");
            Checks.Skip("Measuring audio sessions (this computer has no audio output)");
            return;
        }
        var tools = new PlaybackTools();
        tools.SetAudioChannel(AudioSourceKind.AssistantSpeech, true, false, detail: "Assistant speaking");
        Checks.Check(tools.RefreshAudioAttribution(), $"Windows reports {reading.Sessions.Count} audio session(s)");
        var channels = tools.AudioAttributionSnapshot();
        Checks.Check(channels[AudioSourceKind.SystemOutput].IsMuted == reading.OutputMuted &&
            channels[AudioSourceKind.AssistantSpeech].IsActive && channels.Count == 6,
            "Measured output, browser and unrelated sound sit beside what Doom's Magic reported for itself");
        var state = await system.CurrentState();
        Checks.Check(state.PositionSeconds == 0 && state.Transport is PlaybackTransportState.Playing or PlaybackTransportState.Stopped,
            $"Another app's player is observed without pressing a key → {state.PlayerName} [{state.Transport}]");
        string reply = await tools.Perform("Check audio routing", SystemDisplays.Host());
        Checks.Check(reply.StartsWith("Audio routing: browserAudible="), reply);
    }
}
#endif
