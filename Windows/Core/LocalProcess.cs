namespace DoomsMagic;

// Only invoke known executables, passing each filename as a separate argument.
sealed class LocalProcess
{
    public static readonly LocalProcess Ffmpeg = new("ffmpeg");
    public static readonly LocalProcess Whisper = new("whisper-cli");

    public string RawValue { get; }
    LocalProcess(string rawValue) => RawValue = rawValue;
    public override string ToString() => RawValue;

    /// Doom's Magic's own runtime folder comes first, then every folder on PATH.
    public static IEnumerable<string> Directories()
    {
        yield return Path.Combine(AppContext.BaseDirectory, "runtime");
        foreach (string entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            string folder = entry.Trim().Trim('"');
            if (folder.Length > 0 && Path.IsPathFullyQualified(folder)) yield return folder;
        }
    }

    /// The full path of the executable, or nothing when it is not installed.
    public string? Executable(IEnumerable<string>? directories = null)
    {
        string file = OperatingSystem.IsWindows() ? RawValue + ".exe" : RawValue;
        foreach (string folder in directories ?? Directories())
        {
            string full = Path.Combine(folder, file);
            if (File.Exists(full)) return full;
        }
        return null;
    }

    public Task<byte[]> Run(IReadOnlyList<string> arguments, CancellationToken token = default) =>
        Run(arguments, null, token);

    public async Task<byte[]> Run(IReadOnlyList<string> arguments, IEnumerable<string>? directories, CancellationToken token = default)
    {
        string executable = Executable(directories) ?? throw new UserIssue($"Install {RawValue} to use this feature.");
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true
        };
        foreach (string argument in arguments) info.ArgumentList.Add(argument);
        token.ThrowIfCancellationRequested();
        using var task = new Process { StartInfo = info };
        task.Start();
        using var stop = token.Register(() =>
        {
            try { if (!task.HasExited) task.Kill(true); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        });
        task.StandardInput.Close();
        // Drain both pipes while the process runs. A short-lived decoder can exit before its pipe is read.
        var errors = task.StandardError.BaseStream.CopyToAsync(Stream.Null);
        using var output = new MemoryStream();
        try
        {
            await task.StandardOutput.BaseStream.CopyToAsync(output).ConfigureAwait(false);
            await errors.ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        await task.WaitForExitAsync().ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (task.ExitCode != 0) throw new UserIssue($"{RawValue} could not process the media.");
        return output.ToArray();
    }
}
