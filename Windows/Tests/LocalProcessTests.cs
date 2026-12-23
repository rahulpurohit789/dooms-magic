namespace DoomsMagic;

public class LocalProcessTests
{
    // A stand-in executable so the test never depends on installed media tools.
    static string Fixture(string body)
    {
        string folder = Path.Combine(Path.GetTempPath(), "doomsmagic-process-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, LocalProcess.Whisper.RawValue);
        File.WriteAllText(file, "#!/bin/sh\n" + body + "\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return folder;
    }

    [Fact]
    public async Task MissingExecutableAsksForInstall()
    {
        var issue = await Assert.ThrowsAsync<UserIssue>(() => LocalProcess.Whisper.Run(new[] { "-h" }, Array.Empty<string>()));
        Assert.Equal("Install whisper-cli to use this feature.", issue.Message);
        Assert.Equal("ffmpeg", LocalProcess.Ffmpeg.RawValue);
    }

    [Fact]
    public async Task ArgumentsStaySeparateAndOutputIsReturned()
    {
        if (OperatingSystem.IsWindows()) return;
        string folder = Fixture("printf '%s|' \"$@\"");
        try
        {
            var output = await LocalProcess.Whisper.Run(new[] { "-f", "two words.wav", "回车" }, new[] { folder });
            Assert.Equal("-f|two words.wav|回车|", Encoding.UTF8.GetString(output));
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public async Task FailureAndCancellationAreReported()
    {
        if (OperatingSystem.IsWindows()) return;
        string failing = Fixture("echo noise >&2\nexit 3");
        string slow = Fixture("sleep 30");
        try
        {
            var issue = await Assert.ThrowsAsync<UserIssue>(() => LocalProcess.Whisper.Run(Array.Empty<string>(), new[] { failing }));
            Assert.Equal("whisper-cli could not process the media.", issue.Message);
            using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            var clock = Stopwatch.StartNew();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => LocalProcess.Whisper.Run(Array.Empty<string>(), new[] { slow }, cancel.Token));
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10));
            using var already = new CancellationTokenSource();
            already.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => LocalProcess.Whisper.Run(Array.Empty<string>(), new[] { slow }, already.Token));
        }
        finally { Directory.Delete(failing, true); Directory.Delete(slow, true); }
    }
}
