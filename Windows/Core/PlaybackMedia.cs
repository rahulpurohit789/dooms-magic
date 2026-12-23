using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;

namespace DoomsMagic;

/// What a media file contains, as read from the file itself.
sealed record MediaProbe(double DurationSeconds, bool HasVideoTrack, bool HasAudioTrack, MediaResolution? Resolution);

/// One decoded picture as rows of red, green and blue bytes from the top left.
sealed record DecodedFrame(int Width, int Height, byte[] Rgb);

/// Reads metadata and pictures out of media files.
interface MediaDecoder
{
    Task<MediaProbe> Probe(string path, CancellationToken token = default);
    /// The picture nearest to a time, scaled to the given size, or nothing when there is no picture there.
    Task<DecodedFrame?> Frame(string path, double seconds, int width, int height, CancellationToken token = default);
}

/// Reads media with ffprobe and ffmpeg from Doom's Magic's runtime folder or PATH.
sealed class FfmpegMediaDecoder : MediaDecoder
{
    /// A media tool that runs longer than this is stopped, so a damaged file cannot hold up the conversation.
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(45);
    readonly IReadOnlyList<string>? directories;

    public FfmpegMediaDecoder(IReadOnlyList<string>? directories = null) => this.directories = directories;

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

    /// The full path of a media tool, or nothing when it is not installed.
    public static string? Find(string tool, IEnumerable<string>? directories = null)
    {
        string file = OperatingSystem.IsWindows() ? tool + ".exe" : tool;
        foreach (string folder in directories ?? Directories())
        {
            string full = Path.Combine(folder, file);
            if (File.Exists(full)) return full;
        }
        return null;
    }

    public static bool IsInstalled => Find("ffmpeg") != null && Find("ffprobe") != null;

    public async Task<MediaProbe> Probe(string path, CancellationToken token = default)
    {
        byte[] output = await Run("ffprobe", new[]
        {
            "-v", "error", "-show_entries",
            "format=duration:stream=codec_type,width,height,duration:stream_disposition=attached_pic:stream_side_data=rotation:stream_tags=rotate",
            "-of", "json", path
        }, token);
        JsonNode? root;
        try { root = JsonNode.Parse(output); }
        catch (JsonException) { root = null; }
        if (root == null) throw new UserIssue("ffprobe could not process the media.");

        double duration = Number(root["format"]?["duration"]);
        MediaResolution? resolution = null;
        bool video = false, audio = false;
        foreach (var stream in root["streams"] as JsonArray ?? new JsonArray())
        {
            string? type = Text(stream?["codec_type"]);
            if (type == "audio") audio = true;
            // Cover art is a picture attached to a song, not a video track.
            if (type != "video" || Number(stream?["disposition"]?["attached_pic"]) == 1) continue;
            if (duration <= 0) duration = Number(stream?["duration"]);
            if (video) continue;
            video = true;
            int width = (int)Number(stream?["width"]), height = (int)Number(stream?["height"]);
            double rotation = Number(stream?["tags"]?["rotate"]);
            foreach (var side in stream?["side_data_list"] as JsonArray ?? new JsonArray())
                if (side?["rotation"] != null) rotation = Number(side["rotation"]);
            if (Math.Abs(Math.Round(rotation / 90)) % 2 == 1) (width, height) = (height, width);
            if (width > 0 && height > 0) resolution = new MediaResolution(width, height);
        }
        if (!double.IsFinite(duration)) duration = 0;
        return new MediaProbe(Math.Max(0, duration), video, audio, resolution);
    }

    public async Task<DecodedFrame?> Frame(string path, double seconds, int width, int height, CancellationToken token = default)
    {
        byte[] pixels = await Run("ffmpeg", new[]
        {
            "-v", "error", "-nostdin", "-ss", seconds.ToString("0.###", CultureInfo.InvariantCulture), "-i", path,
            "-map", "0:v:0", "-frames:v", "1", "-vf", $"scale={width}:{height}", "-f", "rawvideo", "-pix_fmt", "rgb24", "-"
        }, token);
        return pixels.Length == width * height * 3 ? new DecodedFrame(width, height, pixels) : null;
    }

    // Only invoke known executables, passing each filename as a separate argument.
    async Task<byte[]> Run(string tool, IReadOnlyList<string> arguments, CancellationToken token)
    {
        string executable = Find(tool, directories) ?? throw new UserIssue(
            $"Install {tool} to use this feature. Run Get-Media.ps1 -Movie to add it to Doom's Magic's runtime folder.");
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true
        };
        foreach (string argument in arguments) info.ArgumentList.Add(argument);
        token.ThrowIfCancellationRequested();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(Timeout);
        using var task = new Process { StartInfo = info };
        try { task.Start(); }
        catch (System.ComponentModel.Win32Exception) { throw new UserIssue($"{tool} could not be started."); }
        using var stop = limit.Token.Register(() =>
        {
            try { if (!task.HasExited) task.Kill(true); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        });
        using var output = new MemoryStream();
        try
        {
            task.StandardInput.Close();
            // Drain both pipes while the process runs. A short-lived decoder can exit before its pipe is read.
            var errors = task.StandardError.BaseStream.CopyToAsync(Stream.Null);
            await task.StandardOutput.BaseStream.CopyToAsync(output).ConfigureAwait(false);
            await errors.ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        await task.WaitForExitAsync().ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (limit.IsCancellationRequested) throw new UserIssue($"{tool} took too long to process the media.");
        if (task.ExitCode != 0) throw new UserIssue($"{tool} could not process the media.");
        return output.ToArray();
    }

    static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    static double Number(JsonNode? node)
    {
        if (node is not JsonValue value) return 0;
        if (value.TryGetValue(out double number)) return number;
        return value.TryGetValue(out string? text) &&
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number) ? number : 0;
    }
}

/// The media a person explicitly selected. Nothing outside these files and folders is ever read.
sealed class LocalMediaVault
{
    readonly List<string> authorizedRoots = new();
    readonly HashSet<string> authorizedFiles = new(PathComparer);
    readonly MediaDecoder decoder;

    public IReadOnlyList<Uri> AuthorizedRoots => authorizedRoots.Select(root => new Uri(root)).ToList();
    public IReadOnlySet<Uri> AuthorizedFiles => authorizedFiles.Select(file => new Uri(file)).ToHashSet();

    public static readonly IReadOnlySet<string> SupportedVideoExtensions = new HashSet<string> { "mp4", "mov", "m4v", "mkv", "webm" };
    public static readonly IReadOnlySet<string> SupportedAudioExtensions = new HashSet<string> { "mp3", "m4a", "wav", "aac", "aiff", "flac" };
    public static readonly IReadOnlySet<string> SupportedImageExtensions = new HashSet<string> { "png", "jpg", "jpeg", "heic", "webp", "tiff" };

    public LocalMediaVault(MediaDecoder? decoder = null) => this.decoder = decoder ?? new FfmpegMediaDecoder();

    static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// A file address for a path a person typed. A leading tilde means their own folder.
    public static Uri FileUrl(string path)
    {
        string expanded = path;
        if (path == "~" || path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
            expanded = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[1..].TrimStart('/', '\\'));
        // A literal percent sign in a file name stays one, as URL(fileURLWithPath:) keeps it on the Mac.
        return new UriBuilder { Scheme = Uri.UriSchemeFile, Host = "", Path = Path.GetFullPath(expanded).Replace("%", "%25") }.Uri;
    }

    /// The file path an address stands for.
    public static string PathOf(Uri url) => url.IsAbsoluteUri && url.IsFile ? url.LocalPath : url.OriginalString;

    public Uri Authorize(Uri url)
    {
        string canonical = Canonicalize(PathOf(url));
        bool isDirectory = Directory.Exists(canonical);
        if (!isDirectory && !File.Exists(canonical))
            throw new UserIssue($"Selected local media path does not exist: {Path.GetFileName(canonical)}");
        if (!IsReadable(canonical))
            throw new UserIssue($"Access denied reading {Path.GetFileName(canonical)}. Grant read permission and retry.");
        if (isDirectory)
        {
            if (!authorizedRoots.Contains(canonical, PathComparer)) authorizedRoots.Add(canonical);
        }
        else authorizedFiles.Add(canonical);
        return FileUrl(canonical);
    }

    public void Revoke(Uri url)
    {
        string canonical = Canonicalize(PathOf(url));
        authorizedRoots.RemoveAll(root => PathComparer.Equals(root, canonical));
        authorizedFiles.Remove(canonical);
    }

    public void ClearAuthorizations()
    {
        authorizedRoots.Clear();
        authorizedFiles.Clear();
    }

    public bool IsAuthorized(Uri url) => IsAuthorizedPath(Canonicalize(PathOf(url)));

    bool IsAuthorizedPath(string canonical)
    {
        if (authorizedFiles.Contains(canonical)) return true;
        foreach (string root in authorizedRoots)
        {
            if (PathComparer.Equals(canonical, root)) return true;
            string rootPrefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
            if (canonical.StartsWith(rootPrefix, PathComparison)) return true;
        }
        return false;
    }

    public Uri ResolveAuthorized(string pathOrURL)
    {
        string trimmed = pathOrURL.Trim().Trim('"', '\'', '“', '”');
        if (trimmed.Length == 0) throw new UserIssue("Specify an explicit local media file or folder path.");
        string canonical = Canonicalize(PathOf(FileUrl(trimmed)));
        string name = Path.GetFileName(canonical);
        if (!IsAuthorizedPath(canonical))
            throw new UserIssue($"Access denied: '{name}' is outside explicitly selected local media.");
        if (!File.Exists(canonical) && !Directory.Exists(canonical))
            throw new UserIssue($"Local media file not found: {name}");
        if (!IsReadable(canonical))
            throw new UserIssue($"Access denied reading {name}. Check Windows file permissions.");
        // The address handed on must name the very path that was checked.
        var resolved = FileUrl(canonical);
        if (!PathComparer.Equals(Canonicalize(PathOf(resolved)), canonical))
            throw new UserIssue($"Access denied: '{name}' is outside explicitly selected local media.");
        return resolved;
    }

    public async Task<IReadOnlyList<LocalMediaItem>> Discover(string? matching = null, Uri? explicitRoot = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        List<string> searchRoots;
        if (explicitRoot != null) searchRoots = new() { PathOf(ResolveAuthorized(PathOf(explicitRoot))) };
        else
        {
            if (authorizedRoots.Count == 0 && authorizedFiles.Count == 0)
                throw new UserIssue("No local media folder or file is selected. Select a local folder or file first.");
            searchRoots = authorizedRoots.ToList();
        }

        string? needle = matching?.Trim().ToLowerInvariant();
        var candidates = new HashSet<string>(PathComparer);

        foreach (string root in searchRoots)
        {
            token.ThrowIfCancellationRequested();
            if (File.Exists(root))
            {
                candidates.Add(root);
                continue;
            }
            if (!Directory.Exists(root)) continue;
            if (!IsReadable(root)) throw new UserIssue($"Access denied reading folder '{Path.GetFileName(root)}'.");
            foreach (string file in VisibleFiles(root, token))
            {
                string canonical = Canonicalize(file);
                if (IsAuthorizedPath(canonical) && File.Exists(canonical)) candidates.Add(canonical);
            }
        }

        if (explicitRoot == null) candidates.UnionWith(authorizedFiles);

        var items = new List<LocalMediaItem>();
        foreach (string file in candidates.Order(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            if (MediaKind(file) == null) continue;
            if (!string.IsNullOrEmpty(needle) && !Path.GetFileName(file).ToLowerInvariant().Contains(needle)) continue;
            try { items.Add(await Inspect(FileUrl(file), token)); }
            // A missing media tool is something the person can fix, so it is not hidden as an empty result.
            catch (UserIssue issue) when (!issue.Message.StartsWith("Install ", StringComparison.Ordinal)) { }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return items;
    }

    public async Task<LocalMediaItem> Inspect(Uri url, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var canonical = ResolveAuthorized(PathOf(url));
        string path = PathOf(canonical), name = Path.GetFileName(path);
        var kind = MediaKind(path) ?? throw new UserIssue($"Unsupported media format: {name}");
        long size = File.Exists(path) ? new FileInfo(path).Length : 0;

        if (kind == LocalMediaKind.Image)
            return new LocalMediaItem(canonical, name, LocalMediaKind.Image, size, 0, false, false, await ImageResolution(path, token));

        var probe = await decoder.Probe(path, token);
        return new LocalMediaItem(
            canonical,
            name,
            probe.HasVideoTrack ? LocalMediaKind.Video : LocalMediaKind.Audio,
            size,
            probe.DurationSeconds,
            probe.HasVideoTrack,
            probe.HasAudioTrack,
            probe.Resolution);
    }

    public async Task<IReadOnlyList<ExtractedFrame>> ExtractFrames(
        Uri from,
        (double Start, double End)? interval = null,
        int sampleCount = 6,
        bool includePNG = false,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var item = await Inspect(from, token);
        if (!item.HasVideoTrack || item.DurationSeconds <= 0)
            throw new UserIssue($"Selected file '{item.FileName}' has no playable video track.");
        int clampedCount = Math.Min(Math.Max(sampleCount, 1), 60);
        double start = Math.Max(0, interval?.Start ?? 0);
        double end = Math.Min(item.DurationSeconds, interval?.End ?? item.DurationSeconds);
        if (!(end >= start)) throw new UserIssue("Invalid video interval: end time must be at or after start time.");

        var timestamps = new List<double>();
        if (clampedCount == 1 || end == start) timestamps.Add(Math.Min(start, Math.Max(0, item.DurationSeconds - 0.05)));
        else
        {
            double safeEnd = Math.Min(end, Math.Max(start, item.DurationSeconds - 0.05));
            double step = (safeEnd - start) / (clampedCount - 1);
            for (int index = 0; index < clampedCount; index++) timestamps.Add(start + index * step);
        }

        // Frames are sampled at no more than 640 by 360, keeping the shape of the picture.
        double sourceWidth = item.Resolution?.Width ?? 640, sourceHeight = item.Resolution?.Height ?? 360;
        double scale = Math.Min(1, Math.Min(640 / sourceWidth, 360 / sourceHeight));
        int width = Math.Max(1, (int)Math.Round(sourceWidth * scale)), height = Math.Max(1, (int)Math.Round(sourceHeight * scale));

        string path = PathOf(item.Url);
        var frames = new List<ExtractedFrame>();
        foreach (double seconds in timestamps)
        {
            token.ThrowIfCancellationRequested();
            DecodedFrame? decoded;
            try
            {
                // The same tolerance the Mac allows: a picture up to 0.15 seconds earlier still counts.
                decoded = await decoder.Frame(path, seconds, width, height, token)
                    ?? (seconds > 0 ? await decoder.Frame(path, Math.Max(0, seconds - 0.15), width, height, token) : null);
            }
            catch (UserIssue issue) when (!issue.Message.StartsWith("Install ", StringComparison.Ordinal)) { decoded = null; }
            if (decoded == null)
                throw new UserIssue($"Could not decode frame at {seconds.ToString("F2", CultureInfo.InvariantCulture)}s in {item.FileName}.");
            var (hash, luminance) = Fingerprint(decoded);
            frames.Add(new ExtractedFrame(seconds, decoded.Width, decoded.Height, luminance, hash,
                includePNG ? Png.Encode(Raster.FromRgb(decoded)) : null));
        }
        return frames;
    }

    /// Draws the markings over a frame, or over a plain field when there is no frame, and returns a PNG.
    public static byte[]? RenderAnnotatedFrame(byte[]? basePNG, int width = 640, int height = 360, IReadOnlyList<FieldMarking>? markings = null)
    {
        int targetWidth = Math.Max(width, 160), targetHeight = Math.Max(height, 90);
        if ((long)targetWidth * targetHeight > 64_000_000) return null;
        var canvas = new Raster(targetWidth, targetHeight);
        var image = basePNG == null ? null : Png.Decode(basePNG);
        if (image != null) canvas.Draw(image);
        else canvas.Fill(0, 0, targetWidth, targetHeight, 0.08, 0.14, 0.10, 1);

        double w = targetWidth, h = targetHeight;
        foreach (var marking in markings ?? Array.Empty<FieldMarking>())
        {
            switch (marking.Kind)
            {
                case FieldMarkingKind.Circle(var center, var radius):
                    canvas.StrokeCircle(center.X * w, center.Y * h, Math.Max(8, radius * Math.Min(w, h)), 3, 1.0, 0.85, 0.15, 0.95);
                    break;
                case FieldMarkingKind.Arrow(var from, var to):
                    canvas.StrokeLine(from.X * w, from.Y * h, to.X * w, to.Y * h, 3, 0.25, 0.85, 1.0, 0.95);
                    break;
                case FieldMarkingKind.Text(var content, _, var position, var fontSize):
                {
                    double px = position.X * w, py = position.Y * h;
                    double boxWidth = Math.Min(w * 0.85, Math.Max(120, content.Length * fontSize * 0.55));
                    double boxHeight = Math.Max(24, fontSize * 1.6);
                    double x = Math.Min(Math.Max(8, px - boxWidth / 2), w - boxWidth - 8);
                    double y = Math.Min(Math.Max(8, py - boxHeight / 2), h - boxHeight - 8);
                    canvas.Fill(x, y, boxWidth, boxHeight, 0, 0, 0, 0.72);
                    canvas.StrokeBox(x, y, boxWidth, boxHeight, 1.5, 1, 1, 1, 0.85);
                    break;
                }
            }
        }
        return Png.Encode(canvas);
    }

    public static LocalMediaKind? MediaKind(Uri url) => MediaKind(PathOf(url));

    static LocalMediaKind? MediaKind(string path)
    {
        string ext = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        if (SupportedVideoExtensions.Contains(ext)) return LocalMediaKind.Video;
        if (SupportedAudioExtensions.Contains(ext)) return LocalMediaKind.Audio;
        if (SupportedImageExtensions.Contains(ext)) return LocalMediaKind.Image;
        return null;
    }

    /// The real location of a path: made absolute, with every link along the way followed.
    static string Canonicalize(string path, int depth = 0)
    {
        string full = Path.GetFullPath(path);
        string root = Path.GetPathRoot(full) ?? "";
        string current = root;
        foreach (string part in full[root.Length..].Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
        {
            string next = Path.Combine(current, part);
            try
            {
                FileSystemInfo info = Directory.Exists(next) ? new DirectoryInfo(next) : new FileInfo(next);
                if (info.LinkTarget != null && depth < 16 && info.ResolveLinkTarget(true) is { } target)
                    next = Canonicalize(target.FullName, depth + 1);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            current = next;
        }
        return current.Length > root.Length ? Path.TrimEndingDirectorySeparator(current) : current;
    }

    static bool IsReadable(string path)
    {
        try
        {
            if (Directory.Exists(path)) { using var entries = Directory.EnumerateFileSystemEntries(path).GetEnumerator(); entries.MoveNext(); }
            else { using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return false; }
    }

    /// Every file under a folder, leaving out hidden entries and never following a link into another folder.
    static IEnumerable<string> VisibleFiles(string root, CancellationToken token)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            string folder = pending.Pop();
            List<FileSystemInfo> entries;
            try { entries = new DirectoryInfo(folder).EnumerateFileSystemInfos().ToList(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            foreach (var entry in entries)
            {
                if (entry.Name.StartsWith('.') || entry.Attributes.HasFlag(FileAttributes.Hidden)) continue;
                if (entry is DirectoryInfo)
                {
                    if (entry.LinkTarget == null) pending.Push(entry.FullName);
                }
                else yield return entry.FullName;
            }
        }
    }

    async Task<MediaResolution?> ImageResolution(string path, CancellationToken token)
    {
        try
        {
            var header = new byte[32];
            int read;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                read = await stream.ReadAsync(header, token);
            if (read >= 24 && Png.HasSignature(header))
                return new MediaResolution(BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(16)), BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(20)));
            return (await decoder.Probe(path, token)).Resolution;
        }
        catch (Exception e) when (e is UserIssue or IOException or UnauthorizedAccessException) { return null; }
    }

    /// An eight by eight brightness pattern of the frame and its average brightness from 0 to 1.
    static (ulong Hash, double AverageLuminance) Fingerprint(DecodedFrame frame)
    {
        var cells = new double[64];
        var counts = new int[64];
        for (int y = 0; y < frame.Height; y++)
        {
            int row = Math.Min(7, y * 8 / frame.Height);
            for (int x = 0; x < frame.Width; x++)
            {
                int cell = row * 8 + Math.Min(7, x * 8 / frame.Width), at = (y * frame.Width + x) * 3;
                cells[cell] += 0.299 * frame.Rgb[at] + 0.587 * frame.Rgb[at + 1] + 0.114 * frame.Rgb[at + 2];
                counts[cell]++;
            }
        }
        var pixels = new byte[64];
        for (int index = 0; index < 64; index++)
            pixels[index] = counts[index] == 0 ? (byte)0 : (byte)Math.Round(cells[index] / counts[index]);
        // A frame smaller than the grid leaves cells empty. They take the value of the nearest filled one.
        for (int index = 0; index < 64; index++)
            if (counts[index] == 0)
                pixels[index] = pixels[Math.Min(frame.Height - 1, index / 8) * 8 + Math.Min(frame.Width - 1, index % 8)];
        double avg = pixels.Sum(value => (int)value) / 64.0;
        ulong hash = 0;
        for (int index = 0; index < 64; index++)
            if (pixels[index] >= avg) hash |= 1UL << index;
        return (hash, avg / 255.0);
    }
}

sealed class DefaultLocalFrameAnalyzer : FrameAnalyzer
{
    public IReadOnlyList<FrameObservation> SidecarObservations { get; }

    public DefaultLocalFrameAnalyzer(IReadOnlyList<FrameObservation>? sidecarObservations = null) =>
        SidecarObservations = sidecarObservations ?? Array.Empty<FrameObservation>();

    public Task<FrameObservation> Describe(ExtractedFrame frame, LocalMediaItem media, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var nearest = SidecarObservations.MinBy(item => Math.Abs(item.TimestampSeconds - frame.TimestampSeconds));
        if (nearest != null && Math.Abs(nearest.TimestampSeconds - frame.TimestampSeconds) <= 1.5)
            return Task.FromResult(nearest with { TimestampSeconds = frame.TimestampSeconds });
        string lighting = frame.AverageLuminance > 0.55 ? "bright" : frame.AverageLuminance < 0.25 ? "dark" : "midtone";
        string kind = JsonNamingPolicy.CamelCase.ConvertName(media.Kind.ToString());
        return Task.FromResult(new FrameObservation(
            frame.TimestampSeconds,
            new HashSet<string>(),
            lighting,
            new HashSet<string> { lighting, kind },
            $"Sampled frame at {frame.TimestampSeconds.ToString("F2", CultureInfo.InvariantCulture)}s ({lighting}, {frame.Width}x{frame.Height})"));
    }
}

/// What actually plays a file: the Windows media player in the app, or a clock where nothing can render.
interface MediaTransport
{
    Task Open(Uri url, double durationSeconds, CancellationToken token = default);
    void Play();
    void Pause();
    Task Seek(double seconds, CancellationToken token = default);
    /// Where playback is, or not a number while that is unknown.
    double PositionSeconds { get; }
    bool IsPlaying { get; }
    bool IsMuted { get; set; }
    /// Why the open file cannot be played, or null when it can. A clock that only keeps time has no such reason.
    string? Failure => null;
}

/// Keeps time for a file without rendering it. Position advances while playing and stops at the end.
sealed class ClockMediaTransport : MediaTransport
{
    readonly Func<double> now;
    double anchor, startedAt, duration;
    bool playing;

    /// The clock counts seconds. Tests pass their own so that time only moves when they say.
    public ClockMediaTransport(Func<double>? now = null) =>
        this.now = now ?? (() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);

    public Task Open(Uri url, double durationSeconds, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        (anchor, duration, playing) = (0, Math.Max(0, durationSeconds), false);
        return Task.CompletedTask;
    }

    public void Play()
    {
        if (IsPlaying) return;
        if (duration > 0 && anchor >= duration) return;
        (startedAt, playing) = (now(), true);
    }

    public void Pause() => (anchor, playing) = (PositionSeconds, false);

    public Task Seek(double seconds, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        bool resume = IsPlaying;
        anchor = duration > 0 ? Math.Min(Math.Max(0, seconds), duration) : Math.Max(0, seconds);
        startedAt = now();
        playing = resume;
        return Task.CompletedTask;
    }

    public double PositionSeconds
    {
        get
        {
            if (!playing) return anchor;
            double position = anchor + Math.Max(0, now() - startedAt);
            return duration > 0 ? Math.Min(position, duration) : position;
        }
    }

    public bool IsPlaying => playing && (duration <= 0 || PositionSeconds < duration);
    public bool IsMuted { get; set; }
}

/// The app's own player for selected local media.
sealed partial class LocalAVMediaPlayer : MediaPlayerBridge
{
    const string Name = "Local media player";
    readonly LocalMediaVault vault;
    readonly MediaTransport transport;
    readonly Dictionary<string, List<Uri>> playlists = new();
    bool opened;
    Uri? currentURL;
    PlaybackTrackState state;

    public string CurrentTargetID => currentURL == null ? state.PlayerName : LocalMediaVault.PathOf(currentURL);

    /// The transport's own state, which stops at a pause or at the end.
    public bool IsPlaying => transport.IsPlaying;

    public LocalAVMediaPlayer(LocalMediaVault vault, MediaTransport? transport = null)
    {
        this.vault = vault;
        if (transport == null) Platform(ref transport);
        this.transport = transport ?? new ClockMediaTransport();
        state = new PlaybackTrackState(Name, null, "None", null, PlaybackTransportState.Stopped, 0, 0, false, false, DateTimeOffset.Now);
    }

    /// The Windows half supplies the transport that renders sound. Elsewhere the clock keeps time.
    static partial void Platform(ref MediaTransport? transport);

    public void RegisterPlaylist(string name, IReadOnlyList<Uri> urls)
    {
        var authorized = urls.Select(url => vault.ResolveAuthorized(LocalMediaVault.PathOf(url))).ToList();
        if (authorized.Count == 0) throw new UserIssue($"Playlist '{name}' must contain at least one selected media item.");
        playlists[name.ToLowerInvariant()] = authorized;
    }

    public Task<PlaybackTrackState> CurrentState(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (opened)
        {
            double seconds = transport.PositionSeconds;
            if (double.IsFinite(seconds)) state = state with { PositionSeconds = Math.Max(0, seconds) };
            state = state with { IsMuted = transport.IsMuted };
            if (transport.IsPlaying) state = state with { Transport = PlaybackTransportState.Playing };
            else if (state.Transport == PlaybackTransportState.Playing) state = state with { Transport = PlaybackTransportState.Paused };
        }
        return Observed();
    }

    public async Task<PlaybackTrackState> StartPlaylist(string name, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        string key = name.Trim().ToLowerInvariant();
        if (!playlists.TryGetValue(key, out var tracks) || tracks.Count == 0)
            throw new UserIssue($"Playlist '{name}' was not found in selected local media or connected player.");
        await OpenMedia(tracks[0], token);
        Playable();
        transport.Play();
        state = state with { PlaylistName = name, Transport = PlaybackTransportState.Playing };
        return await Observed();
    }

    public async Task<PlaybackTrackState> OpenMedia(Uri url, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var item = await vault.Inspect(url, token);
        if (opened) transport.Pause();
        // Every file starts with its sound on, as a fresh player does on the Mac.
        transport.IsMuted = false;
        await transport.Open(item.Url, item.DurationSeconds, token);
        opened = true;
        currentURL = item.Url;
        state = new PlaybackTrackState(Name, state.PlaylistName, item.FileName, null, PlaybackTransportState.Paused,
            0, item.DurationSeconds, transport.IsMuted, item.HasAudioTrack, DateTimeOffset.Now);
        return state;
    }

    public Task<PlaybackTrackState> Pause(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!opened) throw new UserIssue("No active media player session to pause.");
        transport.Pause();
        state = state with { Transport = PlaybackTransportState.Paused };
        double seconds = transport.PositionSeconds;
        if (double.IsFinite(seconds)) state = state with { PositionSeconds = Math.Max(0, seconds) };
        return Observed();
    }

    public Task<PlaybackTrackState> Resume(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!opened) throw new UserIssue("No active media player session to resume.");
        Playable();
        transport.Play();
        state = state with { Transport = PlaybackTransportState.Playing };
        return Observed();
    }

    public async Task<PlaybackTrackState> Stop(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (opened)
        {
            transport.Pause();
            await transport.Seek(0, token);
        }
        state = state with { Transport = PlaybackTransportState.Stopped, PositionSeconds = 0 };
        return await Observed();
    }

    public Task<PlaybackTrackState> SetMuted(bool muted, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!opened) throw new UserIssue("No active media player session to mute or unmute.");
        transport.IsMuted = muted;
        // Read it back: a transport that cannot make sound stays muted whatever was asked.
        state = state with { IsMuted = transport.IsMuted };
        return Observed();
    }

    public async Task<PlaybackTrackState> Seek(double to, bool pause, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!opened) throw new UserIssue("Open a local media file before seeking.");
        if (!(to >= 0) || (state.DurationSeconds != 0 && to > state.DurationSeconds))
            throw new UserIssue($"Seek target {to.ToString("F2", CultureInfo.InvariantCulture)}s is outside media duration.");
        await transport.Seek(to, token);
        token.ThrowIfCancellationRequested();
        if (pause)
        {
            transport.Pause();
            state = state with { Transport = PlaybackTransportState.Paused };
        }
        state = state with { PositionSeconds = to };
        return await Observed();
    }

    // A file that cannot be played is never reported as playing.
    void Playable()
    {
        if (transport.Failure is string failure) throw new UserIssue($"Windows could not play '{state.TrackTitle}': {failure}");
    }

    Task<PlaybackTrackState> Observed()
    {
        state = state with { ObservedAt = DateTimeOffset.Now };
        return Task.FromResult(state);
    }
}

enum MediaKey { PlayPause, Stop, NextTrack, PreviousTrack }

/// Another app's player, driven with the system media keys and verified by listening to its audio session.
/// It cannot read a track's position, so it never claims that playback is advancing.
sealed partial class SystemMediaPlayer : MediaPlayerBridge
{
    readonly Func<CancellationToken, Task<AudioAttributionReading?>> meters;
    readonly Action<MediaKey> press;
    readonly int ownProcessId;
    readonly Func<int, string?>? title;
    readonly Action<int, bool>? mute;
    AudioSessionSample? last;
    PlaybackTransportState resting = PlaybackTransportState.Stopped;

    /// How long a player gets to react to a key before the result is called a failure.
    public int SettleMilliseconds { get; set; } = 1500;
    public int PollMilliseconds { get; set; } = 100;
    public Func<int, CancellationToken, Task> Sleep { get; set; } = (milliseconds, token) => Task.Delay(milliseconds, token);

    public SystemMediaPlayer(
        Func<CancellationToken, Task<AudioAttributionReading?>> meters,
        Action<MediaKey> press,
        int ownProcessId,
        Func<int, string?>? title = null,
        Action<int, bool>? mute = null)
    {
        (this.meters, this.press, this.ownProcessId, this.title, this.mute) = (meters, press, ownProcessId, title, mute);
    }

    public string CurrentTargetID => "system-media";

    public Task<PlaybackTrackState> CurrentState(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        return Observe(token);
    }

    public Task<PlaybackTrackState> StartPlaylist(string name, CancellationToken token = default) =>
        throw new UserIssue($"Playlist '{name}' was not found in selected local media or connected player.");

    public Task<PlaybackTrackState> OpenMedia(Uri url, CancellationToken token = default) =>
        throw new UserIssue("The system player cannot open local media. Select the file for the local media player instead.");

    public async Task<PlaybackTrackState> Pause(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var before = await Observe(token);
        if (before.Transport != PlaybackTransportState.Playing) throw new UserIssue("No audible player to pause.");
        press(MediaKey.PlayPause);
        if (!await Settles(false, token))
            throw new UserIssue($"{before.PlayerName} kept playing and did not respond to the media key. Pause it in the player.");
        resting = PlaybackTransportState.Paused;
        return await Observe(token);
    }

    public async Task<PlaybackTrackState> Resume(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var before = await Observe(token);
        if (before.Transport == PlaybackTransportState.Playing) return before;
        press(MediaKey.PlayPause);
        if (!await Settles(true, token))
            throw new UserIssue("Nothing started playing, so no player responded to the media key.");
        return await Observe(token);
    }

    public async Task<PlaybackTrackState> Stop(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var before = await Observe(token);
        if (before.Transport == PlaybackTransportState.Playing)
        {
            press(MediaKey.Stop);
            if (!await Settles(false, token))
                throw new UserIssue($"{before.PlayerName} kept playing and did not respond to the media key. Stop it in the player.");
        }
        resting = PlaybackTransportState.Stopped;
        return await Observe(token);
    }

    public async Task<PlaybackTrackState> SetMuted(bool muted, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        await Observe(token);
        if (mute == null || last is not { } target) throw new UserIssue("No active media player session to mute or unmute.");
        mute(target.ProcessId, muted);
        last = target with { IsMuted = muted };
        return await Observe(token);
    }

    public Task<PlaybackTrackState> Seek(double to, bool pause, CancellationToken token = default) =>
        throw new UserIssue("The system media keys cannot seek. Open a local media file before seeking.");

    /// The loudest session that belongs to another app's player, if any is sounding.
    AudioSessionSample? Sounding(AudioAttributionReading reading) => reading.Sessions
        .Where(sample => sample.ProcessId != ownProcessId && !sample.IsSystemSounds && sample.Peak > AudioAttribution.AudibleThreshold)
        .OrderByDescending(sample => sample.Peak).Cast<AudioSessionSample?>().FirstOrDefault();

    async Task<PlaybackTrackState> Observe(CancellationToken token)
    {
        var reading = await meters(token) ?? throw new UserIssue("No audio output is available to observe playback.");
        var sounding = Sounding(reading);
        if (sounding is { } current) last = current;
        else if (last is { } known)
        {
            // Keep following the same player while it is silent, with its current mute state.
            var same = reading.Sessions.Where(sample => sample.ProcessId == known.ProcessId).ToList();
            if (same.Count > 0) last = known with { IsMuted = same.All(sample => sample.IsMuted), Peak = 0 };
        }
        string? heading = last is { } player ? title?.Invoke(player.ProcessId) : null;
        return new PlaybackTrackState(
            last?.ProcessName ?? "System media",
            null,
            string.IsNullOrWhiteSpace(heading) ? "Unknown" : heading!,
            null,
            sounding != null ? PlaybackTransportState.Playing : resting,
            0,
            0,
            reading.OutputMuted || (last?.IsMuted ?? false),
            true,
            DateTimeOffset.Now);
    }

    /// Waits for the followed player to start or stop sounding.
    async Task<bool> Settles(bool sounding, CancellationToken token)
    {
        int? followed = last?.ProcessId;
        for (int waited = 0; ; waited += Math.Max(1, PollMilliseconds))
        {
            var reading = await meters(token);
            bool audible = reading != null && reading.Sessions.Any(sample =>
                sample.ProcessId != ownProcessId && !sample.IsSystemSounds && sample.Peak > AudioAttribution.AudibleThreshold &&
                (sounding || followed == null || sample.ProcessId == followed));
            if (audible == sounding) return true;
            if (waited >= SettleMilliseconds) return false;
            await Sleep(Math.Max(1, PollMilliseconds), token);
        }
    }
}

/// A picture held as red, green, blue and alpha bytes, with the few drawing operations the markings need.
file sealed class Raster
{
    public readonly int Width, Height;
    public readonly byte[] Rgba;

    public Raster(int width, int height, byte[]? rgba = null) =>
        (Width, Height, Rgba) = (width, height, rgba ?? new byte[width * height * 4]);

    public static Raster FromRgb(DecodedFrame frame)
    {
        var raster = new Raster(frame.Width, frame.Height);
        for (int index = 0, count = frame.Width * frame.Height; index < count; index++)
        {
            raster.Rgba[index * 4] = frame.Rgb[index * 3];
            raster.Rgba[index * 4 + 1] = frame.Rgb[index * 3 + 1];
            raster.Rgba[index * 4 + 2] = frame.Rgb[index * 3 + 2];
            raster.Rgba[index * 4 + 3] = 255;
        }
        return raster;
    }

    /// Stretches another picture over this one.
    public void Draw(Raster image)
    {
        for (int y = 0; y < Height; y++)
        {
            int sy = Math.Min(image.Height - 1, (int)((y + 0.5) * image.Height / Height));
            for (int x = 0; x < Width; x++)
            {
                int sx = Math.Min(image.Width - 1, (int)((x + 0.5) * image.Width / Width));
                int from = (sy * image.Width + sx) * 4;
                Blend(x, y, image.Rgba[from] / 255.0, image.Rgba[from + 1] / 255.0, image.Rgba[from + 2] / 255.0, image.Rgba[from + 3] / 255.0);
            }
        }
    }

    public void Fill(double x, double y, double width, double height, double r, double g, double b, double a) =>
        Each(x, y, x + width, y + height, 0, (px, py) =>
            Overlap(px, x, x + width) * Overlap(py, y, y + height), r, g, b, a);

    public void StrokeBox(double x, double y, double width, double height, double line, double r, double g, double b, double a) =>
        Each(x, y, x + width, y + height, line, (px, py) =>
        {
            double cx = px + 0.5, cy = py + 0.5;
            double dx = Math.Max(x - cx, cx - (x + width)), dy = Math.Max(y - cy, cy - (y + height));
            double outside = Math.Sqrt(Math.Max(dx, 0) * Math.Max(dx, 0) + Math.Max(dy, 0) * Math.Max(dy, 0));
            double distance = outside > 0 ? outside : -Math.Max(dx, dy);
            return Cover(distance, line);
        }, r, g, b, a);

    public void StrokeCircle(double cx, double cy, double radius, double line, double r, double g, double b, double a) =>
        Each(cx - radius, cy - radius, cx + radius, cy + radius, line, (px, py) =>
            Cover(Math.Abs(Math.Sqrt((px + 0.5 - cx) * (px + 0.5 - cx) + (py + 0.5 - cy) * (py + 0.5 - cy)) - radius), line), r, g, b, a);

    public void StrokeLine(double x1, double y1, double x2, double y2, double line, double r, double g, double b, double a)
    {
        double dx = x2 - x1, dy = y2 - y1, length = dx * dx + dy * dy;
        Each(Math.Min(x1, x2), Math.Min(y1, y2), Math.Max(x1, x2), Math.Max(y1, y2), line, (px, py) =>
        {
            double cx = px + 0.5, cy = py + 0.5;
            double along = length == 0 ? 0 : Math.Min(1, Math.Max(0, ((cx - x1) * dx + (cy - y1) * dy) / length));
            double ox = cx - (x1 + along * dx), oy = cy - (y1 + along * dy);
            return Cover(Math.Sqrt(ox * ox + oy * oy), line);
        }, r, g, b, a);
    }

    /// How much of a pixel a stroke covers, from its distance to the middle of the stroke.
    static double Cover(double distance, double line) => Math.Min(1, Math.Max(0, line / 2 + 0.5 - distance));

    /// How much of the pixel starting at a position lies between two edges.
    static double Overlap(int pixel, double low, double high) => Math.Min(1, Math.Max(0, Math.Min(pixel + 1, high) - Math.Max(pixel, low)));

    void Each(double left, double top, double right, double bottom, double margin, Func<int, int, double> coverage,
        double r, double g, double b, double a)
    {
        int x0 = Math.Max(0, (int)Math.Floor(left - margin - 1)), x1 = Math.Min(Width - 1, (int)Math.Ceiling(right + margin + 1));
        int y0 = Math.Max(0, (int)Math.Floor(top - margin - 1)), y1 = Math.Min(Height - 1, (int)Math.Ceiling(bottom + margin + 1));
        for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++)
            {
                double amount = coverage(x, y);
                if (amount > 0) Blend(x, y, r, g, b, a * amount);
            }
    }

    void Blend(int x, int y, double r, double g, double b, double a)
    {
        int at = (y * Width + x) * 4;
        double under = Rgba[at + 3] / 255.0, alpha = a + under * (1 - a);
        if (alpha <= 0) return;
        Rgba[at] = Mix(r, Rgba[at]);
        Rgba[at + 1] = Mix(g, Rgba[at + 1]);
        Rgba[at + 2] = Mix(b, Rgba[at + 2]);
        Rgba[at + 3] = (byte)Math.Round(alpha * 255);
        byte Mix(double over, byte below) =>
            (byte)Math.Round(Math.Min(1, (over * a + below / 255.0 * under * (1 - a)) / alpha) * 255);
    }
}

/// Reads and writes PNG pictures without a drawing library, so frames render the same on every system.
file static class Png
{
    static readonly byte[] signature = { 137, 80, 78, 71, 13, 10, 26, 10 };
    static readonly uint[] crcTable = MakeTable();

    public static bool HasSignature(ReadOnlySpan<byte> data) => data.Length >= 8 && data[..8].SequenceEqual(signature);

    public static byte[] Encode(Raster image)
    {
        using var output = new MemoryStream();
        output.Write(signature);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, image.Width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), image.Height);
        (header[8], header[9]) = (8, 6);
        Chunk(output, "IHDR", header);
        using (var packed = new MemoryStream())
        {
            using (var zlib = new ZLibStream(packed, CompressionLevel.Fastest, true))
                for (int y = 0; y < image.Height; y++)
                {
                    zlib.WriteByte(0);
                    zlib.Write(image.Rgba, y * image.Width * 4, image.Width * 4);
                }
            Chunk(output, "IDAT", packed.ToArray());
        }
        Chunk(output, "IEND", Array.Empty<byte>());
        return output.ToArray();
    }

    /// Reads an eight-bit, non-interlaced PNG. Anything else gives nothing.
    public static Raster? Decode(byte[] data)
    {
        try
        {
            if (!HasSignature(data)) return null;
            int width = 0, height = 0, colorType = -1;
            byte[]? palette = null, transparency = null;
            using var packed = new MemoryStream();
            for (int at = 8; at + 12 <= data.Length;)
            {
                int length = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(at));
                string type = Encoding.ASCII.GetString(data, at + 4, 4);
                if (length < 0 || at + 12 + (long)length > data.Length) return null;
                var body = data.AsSpan(at + 8, length);
                if (type == "IHDR")
                {
                    width = BinaryPrimitives.ReadInt32BigEndian(body);
                    height = BinaryPrimitives.ReadInt32BigEndian(body[4..]);
                    colorType = body[9];
                    if (body[8] != 8 || body[12] != 0) return null;
                }
                else if (type == "PLTE") palette = body.ToArray();
                else if (type == "tRNS") transparency = body.ToArray();
                else if (type == "IDAT") packed.Write(body);
                else if (type == "IEND") break;
                at += 12 + length;
            }
            int channels = colorType switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => 0 };
            if (channels == 0 || width <= 0 || height <= 0 || (long)width * height > 64_000_000) return null;
            if (colorType == 3 && palette == null) return null;

            int stride = width * channels;
            var raw = new byte[(stride + 1) * height];
            packed.Position = 0;
            using (var zlib = new ZLibStream(packed, CompressionMode.Decompress))
            {
                int total = 0, read;
                while (total < raw.Length && (read = zlib.Read(raw, total, raw.Length - total)) > 0) total += read;
                if (total < raw.Length) return null;
            }

            var image = new Raster(width, height);
            var previous = new byte[stride];
            var line = new byte[stride];
            for (int y = 0; y < height; y++)
            {
                int filter = raw[y * (stride + 1)];
                Array.Copy(raw, y * (stride + 1) + 1, line, 0, stride);
                for (int x = 0; x < stride; x++)
                {
                    int left = x >= channels ? line[x - channels] : 0, up = previous[x], corner = x >= channels ? previous[x - channels] : 0;
                    line[x] = (byte)(line[x] + filter switch
                    {
                        1 => left,
                        2 => up,
                        3 => (left + up) / 2,
                        4 => Paeth(left, up, corner),
                        _ => 0
                    });
                }
                for (int x = 0; x < width; x++)
                {
                    int from = x * channels, to = (y * width + x) * 4;
                    byte r, g, b, a = 255;
                    switch (colorType)
                    {
                        case 0: r = g = b = line[from]; break;
                        case 2: (r, g, b) = (line[from], line[from + 1], line[from + 2]); break;
                        case 3:
                            int entry = line[from];
                            if (entry * 3 + 2 >= palette!.Length) return null;
                            (r, g, b) = (palette[entry * 3], palette[entry * 3 + 1], palette[entry * 3 + 2]);
                            if (transparency != null && entry < transparency.Length) a = transparency[entry];
                            break;
                        case 4: r = g = b = line[from]; a = line[from + 1]; break;
                        default: (r, g, b, a) = (line[from], line[from + 1], line[from + 2], line[from + 3]); break;
                    }
                    (image.Rgba[to], image.Rgba[to + 1], image.Rgba[to + 2], image.Rgba[to + 3]) = (r, g, b, a);
                }
                (previous, line) = (line, previous);
            }
            return image;
        }
        catch (Exception e) when (e is InvalidDataException or IOException or IndexOutOfRangeException or ArgumentException) { return null; }
    }

    static int Paeth(int left, int up, int corner)
    {
        int estimate = left + up - corner;
        int a = Math.Abs(estimate - left), b = Math.Abs(estimate - up), c = Math.Abs(estimate - corner);
        return a <= b && a <= c ? left : b <= c ? up : corner;
    }

    static void Chunk(Stream output, string type, byte[] body)
    {
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(number, body.Length);
        output.Write(number);
        byte[] name = Encoding.ASCII.GetBytes(type);
        output.Write(name);
        output.Write(body);
        uint crc = 0xFFFFFFFF;
        foreach (byte value in name) crc = crcTable[(crc ^ value) & 0xFF] ^ (crc >> 8);
        foreach (byte value in body) crc = crcTable[(crc ^ value) & 0xFF] ^ (crc >> 8);
        BinaryPrimitives.WriteUInt32BigEndian(number, ~crc);
        output.Write(number);
    }

    static uint[] MakeTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }
}
