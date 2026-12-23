using System.Globalization;
using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;

namespace DoomsMagic;

/// Pixels in memory, four bytes each in red, green, blue, alpha order, top row first.
/// Core draws, measures and stores images with this so it never needs a drawing library.
sealed class Raster
{
    public int Width { get; }
    public int Height { get; }
    public byte[] Pixels { get; }

    public Raster(int width, int height, byte[]? pixels = null)
    {
        if (width <= 0 || height <= 0 || (long)width * height > 100_000_000) throw new UserIssue("Select a valid image file.");
        Width = width;
        Height = height;
        Pixels = pixels ?? new byte[width * height * 4];
        if (Pixels.Length != width * height * 4) throw new UserIssue("Select a valid image file.");
    }

    static readonly byte[] signature = { 137, 80, 78, 71, 13, 10, 26, 10 };
    static readonly uint[] crcTable = Enumerable.Range(0, 256).Select(n =>
    {
        uint c = (uint)n;
        for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    public static bool IsPng(byte[] data) => data.Length > 8 && data.AsSpan(0, 8).SequenceEqual(signature);

    public byte[] ToPng()
    {
        using var output = new MemoryStream();
        output.Write(signature);
        var header = new byte[13];
        WriteInt(header, 0, Width);
        WriteInt(header, 4, Height);
        header[8] = 8;
        header[9] = 6;
        Chunk(output, "IHDR", header);
        using (var packed = new MemoryStream())
        {
            using (var zlib = new ZLibStream(packed, CompressionLevel.Fastest, true))
                for (int y = 0; y < Height; y++)
                {
                    zlib.WriteByte(0);
                    zlib.Write(Pixels, y * Width * 4, Width * 4);
                }
            Chunk(output, "IDAT", packed.ToArray());
        }
        Chunk(output, "IEND", Array.Empty<byte>());
        return output.ToArray();
    }

    static void WriteInt(byte[] target, int at, int value)
    {
        target[at] = (byte)(value >> 24);
        target[at + 1] = (byte)(value >> 16);
        target[at + 2] = (byte)(value >> 8);
        target[at + 3] = (byte)value;
    }

    static int ReadInt(byte[] data, int at) => data[at] << 24 | data[at + 1] << 16 | data[at + 2] << 8 | data[at + 3];

    static void Chunk(Stream output, string type, byte[] body)
    {
        var length = new byte[4];
        WriteInt(length, 0, body.Length);
        output.Write(length);
        byte[] name = Encoding.ASCII.GetBytes(type);
        output.Write(name);
        output.Write(body);
        uint crc = 0xFFFFFFFF;
        foreach (byte b in name) crc = crcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        foreach (byte b in body) crc = crcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        var check = new byte[4];
        WriteInt(check, 0, (int)(crc ^ 0xFFFFFFFF));
        output.Write(check);
    }

    /// Reads any PNG that is not interlaced. Nothing when the data is another kind of image.
    public static Raster? FromPng(byte[] data)
    {
        if (!IsPng(data)) return null;
        try
        {
            int width = 0, height = 0, depth = 0, color = 0, interlace = 0;
            byte[]? palette = null, transparency = null;
            using var packed = new MemoryStream();
            for (int at = 8; at + 8 <= data.Length;)
            {
                int length = ReadInt(data, at);
                string type = Encoding.ASCII.GetString(data, at + 4, 4);
                int body = at + 8;
                if (length < 0 || body + length > data.Length) return null;
                if (type == "IHDR")
                {
                    width = ReadInt(data, body);
                    height = ReadInt(data, body + 4);
                    depth = data[body + 8];
                    color = data[body + 9];
                    interlace = data[body + 12];
                }
                else if (type == "PLTE") palette = data[body..(body + length)];
                else if (type == "tRNS") transparency = data[body..(body + length)];
                else if (type == "IDAT") packed.Write(data, body, length);
                else if (type == "IEND") break;
                at = body + length + 4;
            }
            int channels = color switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => 0 };
            if (width <= 0 || height <= 0 || channels == 0 || interlace != 0 || depth is not (1 or 2 or 4 or 8 or 16)) return null;
            if (color == 3 && palette == null) return null;
            int bits = channels * depth, stride = (width * bits + 7) / 8, step = Math.Max(1, bits / 8);
            var raster = new Raster(width, height);
            packed.Position = 0;
            using var zlib = new ZLibStream(packed, CompressionMode.Decompress);
            byte[] line = new byte[stride], prior = new byte[stride];
            for (int y = 0; y < height; y++)
            {
                int filter = zlib.ReadByte();
                zlib.ReadExactly(line);
                for (int i = 0; i < stride; i++)
                {
                    int a = i >= step ? line[i - step] : 0, b = prior[i], c = i >= step ? prior[i - step] : 0;
                    int predicted = filter switch
                    {
                        0 => 0, 1 => a, 2 => b, 3 => (a + b) / 2,
                        4 => Paeth(a, b, c),
                        _ => throw new InvalidDataException()
                    };
                    line[i] = (byte)(line[i] + predicted);
                }
                for (int x = 0; x < width; x++)
                {
                    int o = (y * width + x) * 4;
                    byte r, g, b, alpha = 255;
                    if (color == 3)
                    {
                        int index = Sample(line, x, depth, false);
                        if (index * 3 + 2 >= palette!.Length) return null;
                        r = palette[index * 3];
                        g = palette[index * 3 + 1];
                        b = palette[index * 3 + 2];
                        if (transparency != null && index < transparency.Length) alpha = transparency[index];
                    }
                    else if (color is 0 or 4)
                    {
                        r = g = b = (byte)Sample(line, x * channels, depth, true);
                        if (color == 4) alpha = (byte)Sample(line, x * channels + 1, depth, true);
                    }
                    else
                    {
                        r = (byte)Sample(line, x * channels, depth, true);
                        g = (byte)Sample(line, x * channels + 1, depth, true);
                        b = (byte)Sample(line, x * channels + 2, depth, true);
                        if (color == 6) alpha = (byte)Sample(line, x * channels + 3, depth, true);
                    }
                    raster.Pixels[o] = r;
                    raster.Pixels[o + 1] = g;
                    raster.Pixels[o + 2] = b;
                    raster.Pixels[o + 3] = alpha;
                }
                (line, prior) = (prior, line);
            }
            return raster;
        }
        catch (Exception e) when (e is InvalidDataException or EndOfStreamException or IndexOutOfRangeException or ArgumentException)
        {
            return null;
        }
    }

    static int Paeth(int a, int b, int c)
    {
        int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    // One sample of a row, scaled to eight bits unless it is a palette index.
    static int Sample(byte[] line, int index, int depth, bool scale)
    {
        if (depth == 8) return line[index];
        if (depth == 16) return line[index * 2];
        int bit = index * depth, value = line[bit / 8] >> (8 - depth - bit % 8) & ((1 << depth) - 1);
        return scale ? value * 255 / ((1 << depth) - 1) : value;
    }
}

// MARK: - Shader code and live visual iteration

enum ShaderAxis { X, Y, Z }

sealed record ShaderPalette(string Name, double PrimaryRed, double PrimaryGreen, double PrimaryBlue,
    double SecondaryRed, double SecondaryGreen, double SecondaryBlue)
{
    public static readonly ShaderPalette Monochrome = new("monochrome", 0.92, 0.92, 0.94, 0.32, 0.34, 0.38);
    public static readonly ShaderPalette RedsAndBlues = new("reds and blues", 0.92, 0.22, 0.28, 0.18, 0.45, 0.96);
    public static readonly ShaderPalette Warm = new("warm", 0.96, 0.48, 0.18, 0.92, 0.78, 0.24);
    public static readonly ShaderPalette Cool = new("cool", 0.18, 0.72, 0.88, 0.28, 0.34, 0.92);
}

sealed record ShaderState
{
    public string Name { get; init; } = "StageShader";
    public ShaderPalette Palette { get; init; } = ShaderPalette.Monochrome;
    public IReadOnlyList<ShaderAxis> RotationAxes { get; init; } = new[] { ShaderAxis.Z };
    public int GridColumns { get; init; } = 1;
    public int GridRows { get; init; } = 1;
    public int RingCount { get; init; } = 4;
    public double Phase { get; init; } = 0.35;

    public int ExpectedFormCount => GridColumns * GridRows;
}

sealed record ShaderVerification(int ExpectedFormCount, int RenderedFormCount, int GridColumns, int GridRows,
    IReadOnlyList<ShaderAxis> RotationAxes, string PaletteName, bool CodeMatchesState, bool IsSaved, string? SavedURL)
{
    public string Summary
    {
        get
        {
            string saveLabel = IsSaved ? "saved" : "unsaved";
            string axes = string.Join(",", RotationAxes.Select(axis => axis.ToString().ToLowerInvariant()));
            return $"Shader {GridColumns}x{GridRows} grid ({RenderedFormCount}/{ExpectedFormCount} forms) · axes [{axes}] · palette {PaletteName} · {saveLabel}";
        }
    }
}

sealed class ShaderDocument
{
    public ShaderState State { get; private set; } = new();
    readonly List<ShaderState> history = new();
    public bool IsModified { get; private set; }
    public string? SavedURL { get; private set; }
    public byte[]? LastPreviewPNG { get; private set; }

    public bool CanUndo => history.Count > 0;

    static string Two(double value) => value.ToString("0.00", CultureInfo.InvariantCulture);

    public string SourceCode
    {
        get
        {
            var p = State.Palette;
            string rotX = State.RotationAxes.Contains(ShaderAxis.X) ? "cos(u_time * 0.9 + cellId.x)" : "1.0";
            string rotY = State.RotationAxes.Contains(ShaderAxis.Y) ? "sin(u_time * 0.7 + cellId.y)" : "0.0";
            string rotZ = State.RotationAxes.Contains(ShaderAxis.Z) ? "u_time * 0.8 + dot(cellId, vec2(0.5, 0.7))" : "0.0";
            return string.Join("\n", new[]
            {
                $"// {State.Name} · palette: {p.Name}",
                "precision highp float;",
                "uniform vec2 u_resolution;",
                "uniform float u_time;",
                "",
                "mat2 rot2d(float a) {",
                "    float c = cos(a), s = sin(a);",
                "    return mat2(c, -s, s, c);",
                "}",
                "",
                "void main() {",
                $"    vec2 grid = vec2({State.GridColumns}.0, {State.GridRows}.0);",
                "    vec2 uv = gl_FragCoord.xy / u_resolution;",
                "    vec2 cellId = floor(uv * grid);",
                "    vec2 local = fract(uv * grid) * 2.0 - 1.0;",
                $"    float angleZ = {rotZ};",
                "    local = rot2d(angleZ) * local;",
                $"    local.x *= {rotX};",
                $"    local.y += {rotY} * 0.15;",
                $"    float rings = abs(sin(length(local) * {State.RingCount}.0 * 3.14159));",
                $"    vec3 primary = vec3({Two(p.PrimaryRed)}, {Two(p.PrimaryGreen)}, {Two(p.PrimaryBlue)});",
                $"    vec3 secondary = vec3({Two(p.SecondaryRed)}, {Two(p.SecondaryGreen)}, {Two(p.SecondaryBlue)});",
                "    vec3 color = mix(secondary, primary, smoothstep(0.25, 0.85, rings));",
                "    gl_FragColor = vec4(color, 1.0);",
                "}"
            });
        }
    }

    public void Update(Func<ShaderState, ShaderState> mutate)
    {
        var next = mutate(State);
        if (next.GridColumns is < 1 or > 6 || next.GridRows is < 1 or > 6)
            throw new UserIssue("Shader grid dimensions must be between 1 and 6.");
        if (next.RotationAxes.Count == 0) throw new UserIssue("Specify at least one rotation axis.");
        history.Add(State);
        State = next;
        IsModified = true;
        LastPreviewPNG = RenderPreview();
    }

    public void Undo()
    {
        if (history.Count == 0) throw new UserIssue("Nothing to undo in shader.");
        State = history[^1];
        history.RemoveAt(history.Count - 1);
        IsModified = true;
        LastPreviewPNG = RenderPreview();
    }

    /// Draws the forms the shader code describes: one set of rings per grid cell, turned and tilted by the chosen axes.
    public byte[] RenderPreview(int width = 384, int height = 384)
    {
        if (width <= 0 || height <= 0) throw new UserIssue("Could not allocate shader preview surface.");
        var surface = new Raster(width, height);
        byte[] pixels = surface.Pixels;
        double[] back = { 0.05, 0.06, 0.08 };
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = (byte)Math.Round(back[0] * 255);
            pixels[i + 1] = (byte)Math.Round(back[1] * 255);
            pixels[i + 2] = (byte)Math.Round(back[2] * 255);
            pixels[i + 3] = 255;
        }
        double cellW = (double)width / State.GridColumns, cellH = (double)height / State.GridRows;
        var p = State.Palette;
        for (int row = 0; row < State.GridRows; row++)
        for (int col = 0; col < State.GridColumns; col++)
        {
            double cx = (col + 0.5) * cellW, cy = (row + 0.5) * cellH;
            double radius = Math.Min(cellW, cellH) * 0.36;
            double index = row * State.GridColumns + col;
            double tiltX = State.RotationAxes.Contains(ShaderAxis.X) ? Math.Max(0.45, Math.Abs(Math.Cos(State.Phase + index * 0.45))) : 1.0;
            double tiltY = State.RotationAxes.Contains(ShaderAxis.Y) ? Math.Max(0.45, Math.Abs(Math.Cos(State.Phase * 1.3 + index * 0.55))) : 1.0;
            double angleZ = State.RotationAxes.Contains(ShaderAxis.Z) ? State.Phase + index * 0.6 : 0.0;
            double cos = Math.Cos(angleZ), sin = Math.Sin(angleZ), half = Math.Max(2.0, radius * 0.12) / 2;
            int reach = (int)Math.Ceiling(radius + half) + 1;
            for (int y = Math.Max(0, (int)cy - reach); y < Math.Min(height, (int)cy + reach + 1); y++)
            for (int x = Math.Max(0, (int)cx - reach); x < Math.Min(width, (int)cx + reach + 1); x++)
            {
                // Undo the turn and the tilt to find where this pixel sits among the rings.
                double dx = x + 0.5 - cx, dy = y + 0.5 - cy;
                double lx = (dx * cos + dy * sin) / tiltX, ly = (-dx * sin + dy * cos) / tiltY;
                double distance = Math.Sqrt(lx * lx + ly * ly);
                for (int ring = State.RingCount - 1; ring >= 0; ring--)
                {
                    double r = radius * (ring + 1) / State.RingCount;
                    if (Math.Abs(distance - r) > half) continue;
                    bool mix = ring % 2 == 0;
                    double[] ink = mix ? new[] { p.PrimaryRed, p.PrimaryGreen, p.PrimaryBlue }
                        : new[] { p.SecondaryRed, p.SecondaryGreen, p.SecondaryBlue };
                    int o = (y * width + x) * 4;
                    for (int c = 0; c < 3; c++)
                        pixels[o + c] = (byte)Math.Round((ink[c] * 0.95 + back[c] * 0.05) * 255);
                    break;
                }
            }
        }
        byte[] png = surface.ToPng();
        LastPreviewPNG = png;
        return png;
    }

    public ShaderVerification Verify()
    {
        byte[] png = LastPreviewPNG ?? RenderPreview();
        var image = Raster.FromPng(png) ?? throw new UserIssue("Could not decode shader preview for verification.");
        int width = image.Width, height = image.Height;
        byte[] pixels = image.Pixels;
        int cellW = width / State.GridColumns, cellH = height / State.GridRows, occupied = 0;
        for (int row = 0; row < State.GridRows; row++)
        for (int col = 0; col < State.GridColumns; col++)
        {
            int litPixels = 0, x0 = col * cellW, y0 = row * cellH;
            for (int y = y0; y < Math.Min(height, y0 + cellH); y += 2)
            for (int x = x0; x < Math.Min(width, x0 + cellW); x += 2)
            {
                int idx = (y * width + x) * 4;
                if (Math.Max(pixels[idx], Math.Max(pixels[idx + 1], pixels[idx + 2])) > 40) litPixels++;
            }
            if (litPixels > 25) occupied++;
        }
        string code = SourceCode;
        bool matchesGrid = code.Contains($"vec2({State.GridColumns}.0, {State.GridRows}.0)");
        bool matchesAxes = (!State.RotationAxes.Contains(ShaderAxis.X) || code.Contains("cos(u_time")) &&
            (!State.RotationAxes.Contains(ShaderAxis.Y) || code.Contains("sin(u_time"));
        return new ShaderVerification(State.ExpectedFormCount, occupied, State.GridColumns, State.GridRows,
            State.RotationAxes, State.Palette.Name, matchesGrid && matchesAxes, !IsModified && SavedURL != null, SavedURL);
    }

    public (string ShaderURL, string PreviewURL) Save(string directory, string? name = null)
    {
        Directory.CreateDirectory(directory);
        string title = Edit.SanitizeTitle(name ?? State.Name);
        string safeBase = title.Length == 0 ? "StageShader" : title;
        string shaderURL = Path.Combine(directory, safeBase + ".glsl"), previewURL = Path.Combine(directory, safeBase + ".png");
        byte[] png = LastPreviewPNG ?? RenderPreview();
        Files.WriteAtomically(shaderURL, new UTF8Encoding(false).GetBytes(SourceCode));
        Files.WriteAtomically(previewURL, png);
        SavedURL = shaderURL;
        IsModified = false;
        return (shaderURL, previewURL);
    }
}

file static class Files
{
    // Write beside the target, then swap, so a reader never sees half a file.
    public static void WriteAtomically(string path, byte[] data)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, data);
            File.Move(temporary, path, true);
        }
        finally
        {
            try { File.Delete(temporary); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    public static bool Readable(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }
}

// MARK: - Vector document, analog clock and timed repeated edits

enum VectorObjectKind { Circle, Line, Text }

sealed record VectorObject(string Id, string Label, VectorObjectKind Kind, double X, double Y, double? X2, double? Y2,
    double? Radius, string? Text, string Stroke, string Fill, double StrokeWidth, double RotationDegrees);

sealed record VectorDocumentState
{
    public string Title { get; init; } = "Untitled.svg";
    public double Width { get; init; } = 675;
    public double Height { get; init; } = 1200;
    public double ZoomPercent { get; init; } = 100;
    public bool PanelsHidden { get; init; }
    public IReadOnlyList<VectorObject> Objects { get; init; } = Array.Empty<VectorObject>();
    public string? SelectedID { get; init; }
}

sealed record TimedEditRecord(int Step, double AngleDegrees, DateTimeOffset WallTime);

sealed record ClockInspection(string Title, string DisplayTitle, double Width, double Height, bool IsSquare,
    double ZoomPercent, int IndividualObjectCount, int NumeralCount, int FineTickCount, double? HourAngleDegrees,
    double? MinuteAngleDegrees, double? SecondAngleDegrees, string? SelectedID, bool IsModified, string? SavedURL);

sealed record ReopenedVectorVerification(string Url, double Width, double Height, bool IsSquare,
    IReadOnlyList<string> ObjectIDs, int NumeralCount, double? SecondHandRotation);

sealed class VectorDocument
{
    public VectorDocumentState State { get; private set; } = new();
    readonly List<VectorDocumentState> history = new();
    public bool IsModified { get; private set; }
    public string? SavedURL { get; private set; }
    readonly List<TimedEditRecord> timedRecords = new();
    public IReadOnlyList<TimedEditRecord> TimedRecords => timedRecords;

    public string DisplayTitle => IsModified ? State.Title + "*" : State.Title;
    public bool CanUndo => history.Count > 0;

    public void NewDocument(string title = "Swiss Railway Clock.svg", double width = 675, double height = 1200)
    {
        history.Add(State);
        State = new VectorDocumentState { Title = title, Width = width, Height = height };
        timedRecords.Clear();
        IsModified = true;
        SavedURL = null;
    }

    public void MakeSquare(double? side = null)
    {
        double edge = side ?? Math.Min(State.Width, State.Height);
        if (!(edge > 0 && edge <= 10000)) throw new UserIssue("Square dimension must be positive.");
        history.Add(State);
        State = State with { Width = edge, Height = edge, PanelsHidden = true, ZoomPercent = 133.33 };
        IsModified = true;
    }

    public void DrawAnalogClock(int? hour = null, int? minute = null, int? second = null, DateTime? now = null)
    {
        if (State.Width != State.Height) MakeSquare();
        history.Add(State);
        double cx = State.Width / 2, cy = State.Height / 2, radius = Math.Min(State.Width, State.Height) * 0.42;
        var clock = now ?? DateTime.Now;
        int h = hour ?? clock.Hour, m = minute ?? clock.Minute, s = second ?? clock.Second;

        var objects = new List<VectorObject>
        {
            new("clock-face", "Clock Face", VectorObjectKind.Circle, cx, cy, null, null, radius, null, "#111111", "#FFFFFF", 6, 0)
        };
        double numeralRadius = radius * 0.78;
        for (int n = 1; n <= 12; n++)
        {
            double angle = n * 30.0 * Math.PI / 180.0;
            objects.Add(new($"numeral-{n}", $"Numeral {n}", VectorObjectKind.Text, cx + numeralRadius * Math.Sin(angle),
                cy - numeralRadius * Math.Cos(angle), null, null, null, n.ToString(CultureInfo.InvariantCulture),
                "none", "#111111", 0, 0));
        }
        double hourAngle = h % 12 * 30.0 + m * 0.5, minuteAngle = m * 6.0 + s * 0.1, secondAngle = s * 6.0;
        objects.Add(MakeHand("hour-hand", "Hour Hand", cx, cy, radius * 0.52, hourAngle, "#111111", 10));
        objects.Add(MakeHand("minute-hand", "Minute Hand", cx, cy, radius * 0.72, minuteAngle, "#111111", 7));
        objects.Add(MakeHand("second-hand", "Seconds Hand", cx, cy, radius * 0.80, secondAngle, "#D92323", 3.5));
        objects.Add(new("center-hub", "Center Hub", VectorObjectKind.Circle, cx, cy, null, null, radius * 0.045, null,
            "#D92323", "#FFFFFF", 3, 0));
        State = State with { Objects = objects, SelectedID = "center-hub" };
        IsModified = true;
    }

    public void SetClockTime(int hour, int minute, int second = 0)
    {
        if (hour is < 0 or > 23 || minute is < 0 or > 59 || second is < 0 or > 59) throw new UserIssue("Use a valid clock time.");
        if (!State.Objects.Any(item => item.Id == "hour-hand"))
        {
            DrawAnalogClock(hour, minute, second);
            return;
        }
        history.Add(State);
        double cx = State.Width / 2, cy = State.Height / 2, radius = Math.Min(State.Width, State.Height) * 0.42;
        ReplaceHand("hour-hand", cx, cy, radius * 0.52, hour % 12 * 30.0 + minute * 0.5);
        ReplaceHand("minute-hand", cx, cy, radius * 0.72, minute * 6.0 + second * 0.1);
        ReplaceHand("second-hand", cx, cy, radius * 0.80, second * 6.0);
        IsModified = true;
    }

    public void AddFineTicks()
    {
        if (!State.Objects.Any(item => item.Id == "clock-face")) throw new UserIssue("Draw a clock first.");
        history.Add(State);
        var objects = State.Objects.Where(item => !item.Id.StartsWith("tick-", StringComparison.Ordinal)).ToList();
        double cx = State.Width / 2, cy = State.Height / 2, radius = Math.Min(State.Width, State.Height) * 0.42;
        for (int i = 0; i < 60; i++)
        {
            double angle = i * 6.0 * Math.PI / 180.0;
            bool isHour = i % 5 == 0;
            double inner = radius * (isHour ? 0.87 : 0.92), outer = radius * 0.96;
            objects.Add(new($"tick-{i}", $"Tick {i}", VectorObjectKind.Line, cx + inner * Math.Sin(angle), cy - inner * Math.Cos(angle),
                cx + outer * Math.Sin(angle), cy - outer * Math.Cos(angle), null, null, "#111111", "none", isHour ? 3.5 : 1.5, i * 6.0));
        }
        State = State with { Objects = objects };
        IsModified = true;
    }

    /// Moves the seconds hand one tick at a time. Canceling stops between ticks and keeps what already moved.
    public async Task<List<TimedEditRecord>> MoveSecondsHand(int steps = 9, TimeSpan? interval = null,
        Func<DateTimeOffset>? now = null, CancellationToken token = default)
    {
        var pause = interval ?? TimeSpan.FromSeconds(1);
        if (steps is <= 0 or > 60) throw new UserIssue("Choose between 1 and 60 second steps.");
        var initial = State.Objects.FirstOrDefault(item => item.Id == "second-hand")
            ?? throw new UserIssue("Draw a clock with a seconds hand first.");
        history.Add(State);
        State = State with { SelectedID = "second-hand" };
        double cx = State.Width / 2, cy = State.Height / 2, radius = Math.Min(State.Width, State.Height) * 0.42;
        double currentAngle = initial.RotationDegrees;
        var records = new List<TimedEditRecord>();
        for (int step = 1; step <= steps; step++)
        {
            token.ThrowIfCancellationRequested();
            if (step > 1 && pause > TimeSpan.Zero)
            {
                await Task.Delay(pause, token);
                token.ThrowIfCancellationRequested();
            }
            currentAngle = (currentAngle + 6.0) % 360.0;
            ReplaceHand("second-hand", cx, cy, radius * 0.80, currentAngle);
            IsModified = true;
            var record = new TimedEditRecord(step, currentAngle, (now ?? (() => DateTimeOffset.Now))());
            records.Add(record);
            timedRecords.Add(record);
        }
        return records;
    }

    public void Undo()
    {
        if (history.Count == 0) throw new UserIssue("Nothing to undo in vector document.");
        State = history[^1];
        history.RemoveAt(history.Count - 1);
        IsModified = true;
    }

    public ClockInspection InspectClock()
    {
        double? Angle(string id) => State.Objects.FirstOrDefault(item => item.Id == id)?.RotationDegrees;
        return new ClockInspection(State.Title, DisplayTitle, State.Width, State.Height,
            Math.Abs(State.Width - State.Height) < 0.001, State.ZoomPercent, State.Objects.Count,
            State.Objects.Count(item => item.Id.StartsWith("numeral-", StringComparison.Ordinal)),
            State.Objects.Count(item => item.Id.StartsWith("tick-", StringComparison.Ordinal)),
            Angle("hour-hand"), Angle("minute-hand"), Angle("second-hand"), State.SelectedID, IsModified, SavedURL);
    }

    static string Format(double v) => v.ToString("0.00", CultureInfo.InvariantCulture);

    public string ToSVG()
    {
        var lines = new List<string>
        {
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>",
            $"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{Format(State.Width)}\" height=\"{Format(State.Height)}\" viewBox=\"0 0 {Format(State.Width)} {Format(State.Height)}\">"
        };
        foreach (var obj in State.Objects)
        {
            string start = $"id=\"{obj.Id}\" data-label=\"{obj.Label}\" data-rotation=\"{Format(obj.RotationDegrees)}\"";
            lines.Add(obj.Kind switch
            {
                VectorObjectKind.Circle =>
                    $"  <circle {start} cx=\"{Format(obj.X)}\" cy=\"{Format(obj.Y)}\" r=\"{Format(obj.Radius ?? 0)}\" stroke=\"{obj.Stroke}\" stroke-width=\"{Format(obj.StrokeWidth)}\" fill=\"{obj.Fill}\" />",
                VectorObjectKind.Line =>
                    $"  <line {start} x1=\"{Format(obj.X)}\" y1=\"{Format(obj.Y)}\" x2=\"{Format(obj.X2 ?? obj.X)}\" y2=\"{Format(obj.Y2 ?? obj.Y)}\" stroke=\"{obj.Stroke}\" stroke-width=\"{Format(obj.StrokeWidth)}\" stroke-linecap=\"round\" />",
                _ =>
                    $"  <text {start} x=\"{Format(obj.X)}\" y=\"{Format(obj.Y)}\" fill=\"{obj.Fill}\" font-family=\"Segoe UI, Helvetica, Arial\" font-size=\"36\" text-anchor=\"middle\" dominant-baseline=\"central\">{obj.Text ?? ""}</text>"
            });
        }
        lines.Add("</svg>");
        return string.Join("\n", lines);
    }

    public string Save(string directory, string? name = null)
    {
        Directory.CreateDirectory(directory);
        string clean = Edit.SanitizeTitle(name ?? State.Title.Replace(".svg", ""));
        string fileName = (clean.Length == 0 ? "Swiss Railway Clock" : clean) + ".svg";
        string url = Path.Combine(directory, fileName);
        Files.WriteAtomically(url, new UTF8Encoding(false).GetBytes(ToSVG()));
        State = State with { Title = fileName };
        SavedURL = url;
        IsModified = false;
        return url;
    }

    public static ReopenedVectorVerification ReopenAndVerify(string url)
    {
        string name = Path.GetFileName(url);
        if (!Files.Readable(url)) throw new UserIssue($"Could not reopen vector file {name}.");
        string xml = File.ReadAllText(url, Encoding.UTF8);
        double width = ExtractDouble(xml, "<svg[^>]*\\bwidth=\"([0-9.]+)\"") ?? 0;
        double height = ExtractDouble(xml, "<svg[^>]*\\bheight=\"([0-9.]+)\"") ?? 0;
        if (!(width > 0 && height > 0)) throw new UserIssue($"Vector file {name} is malformed.");
        var ids = ExtractMatches(xml, "\\bid=\"([^\"]+)\"");
        return new ReopenedVectorVerification(url, width, height, Math.Abs(width - height) < 0.001, ids,
            ids.Count(id => id.StartsWith("numeral-", StringComparison.Ordinal)),
            ExtractDouble(xml, "id=\"second-hand\"[^>]*data-rotation=\"([0-9.\\-]+)\""));
    }

    static VectorObject MakeHand(string id, string label, double cx, double cy, double length, double angleDegrees, string stroke, double width)
    {
        double rad = angleDegrees * Math.PI / 180.0;
        return new(id, label, VectorObjectKind.Line, cx, cy, cx + length * Math.Sin(rad), cy - length * Math.Cos(rad),
            null, null, stroke, "none", width, angleDegrees);
    }

    void ReplaceHand(string id, double cx, double cy, double length, double angleDegrees)
    {
        double rad = angleDegrees * Math.PI / 180.0;
        State = State with
        {
            Objects = State.Objects.Select(item => item.Id != id ? item : item with
            {
                X = cx, Y = cy, X2 = cx + length * Math.Sin(rad), Y2 = cy - length * Math.Cos(rad), RotationDegrees = angleDegrees
            }).ToList()
        };
    }

    static double? ExtractDouble(string text, string pattern) =>
        ExtractMatches(text, pattern).FirstOrDefault() is string found &&
        double.TryParse(found, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ? value : null;

    static List<string> ExtractMatches(string text, string pattern) =>
        Regex.Matches(text, pattern).Select(match => match.Groups[1].Value).ToList();
}

// MARK: - Building a shortcut workflow

sealed record ShortcutAction(string Identifier, string Title, IReadOnlyDictionary<string, string> Parameters);

abstract record ShortcutRunOutcome
{
    public sealed record PermissionRequired(string Prompt) : ShortcutRunOutcome;
    public sealed record Denied(string Reason) : ShortcutRunOutcome;
    public sealed record Completed(IReadOnlyList<string> Items, string RawOutput) : ShortcutRunOutcome;
    public sealed record Unavailable(string Reason) : ShortcutRunOutcome;
}

interface ShortcutHostAdapter
{
    Task<IReadOnlyList<string>> ListInstalledShortcuts(CancellationToken token = default);
    Task<ShortcutRunOutcome> RunShortcut(string name, CancellationToken token = default);
}

/// Windows has no Shortcuts app, so Doom's Magic keeps its own. A workflow is installed once its file is in
/// the Shortcuts folder of the Doom's Magic data folder, and running one performs its feed actions directly.
sealed class WindowsShortcutsAdapter : ShortcutHostAdapter
{
    readonly string? folder;
    readonly HttpMessageHandler? handler;

    public WindowsShortcutsAdapter(string? folder = null, HttpMessageHandler? handler = null)
    {
        this.folder = folder;
        this.handler = handler;
    }

    public string Folder => folder ?? Path.Combine(AppPaths.Data, "Shortcuts");

    IEnumerable<(string Url, string Name, IReadOnlyList<string> Ids, string? Feed, int Limit)> Installed()
    {
        if (!Directory.Exists(Folder)) yield break;
        foreach (string url in Directory.EnumerateFiles(Folder, "*.shortcut").OrderBy(file => file, StringComparer.OrdinalIgnoreCase))
        {
            (string Name, IReadOnlyList<string> ActionIdentifiers, string? FeedURL) verified;
            int limit;
            try
            {
                verified = ShortcutWorkflow.VerifyExportedPlist(url);
                limit = ShortcutWorkflow.FeedLimit(url);
            }
            catch (Exception e) when (e is UserIssue or IOException or XmlException) { continue; }
            yield return (url, verified.Name, verified.ActionIdentifiers, verified.FeedURL, limit);
        }
    }

    public Task<IReadOnlyList<string>> ListInstalledShortcuts(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<string>>(Installed().Select(item => item.Name).ToList());
    }

    public async Task<ShortcutRunOutcome> RunShortcut(string name, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var match = Installed().FirstOrDefault(item => item.Name == name);
        if (match.Url == null)
            return new ShortcutRunOutcome.PermissionRequired(
                $"Import \"{name}\" into Doom's Magic’s Shortcuts folder and approve it before running.");
        if (match.Feed == null || !Uri.TryCreate(match.Feed, UriKind.Absolute, out var feed) ||
            feed.Scheme is not ("https" or "http"))
            return new ShortcutRunOutcome.Unavailable($"Shortcut \"{name}\" has no step Doom's Magic can run on Windows.");
        using var client = handler == null ? new HttpClient() : new HttpClient(handler, false);
        client.Timeout = TimeSpan.FromSeconds(20);
        string body;
        try
        {
            using var response = await client.GetAsync(feed, token);
            if ((int)response.StatusCode is 401 or 403)
                return new ShortcutRunOutcome.Denied($"{feed.Host} denied access ({(int)response.StatusCode}).");
            if (!response.IsSuccessStatusCode) throw new UserIssue($"{feed.Host} answered {(int)response.StatusCode}.");
            body = await response.Content.ReadAsStringAsync(token);
        }
        catch (HttpRequestException e) { throw new UserIssue($"Could not reach {feed.Host}.", e); }
        catch (TaskCanceledException) when (!token.IsCancellationRequested) { throw new UserIssue($"{feed.Host} did not answer in time."); }
        var items = FeedTitles(body).Take(match.Limit).ToList();
        return new ShortcutRunOutcome.Completed(items, string.Join("\n", items));
    }

    /// The titles of an RSS or Atom feed, newest first as the feed lists them.
    public static List<string> FeedTitles(string xml)
    {
        try
        {
            using var reader = XmlReader.Create(new StringReader(xml),
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
            return XDocument.Load(reader).Descendants()
                .Where(node => node.Name.LocalName is "item" or "entry")
                .Select(node => node.Elements().FirstOrDefault(child => child.Name.LocalName == "title")?.Value.Trim() ?? "")
                .Where(title => title.Length > 0).ToList();
        }
        catch (XmlException) { throw new UserIssue("The feed is not valid RSS."); }
    }
}

sealed record ShortcutWorkflow(string Name, Uri? FeedURL, IReadOnlyList<ShortcutAction> Actions, string? SavedURL = null)
{
    public static ShortcutWorkflow RssReader(string name, Uri feedURL, int limit = 5)
    {
        if (!feedURL.IsAbsoluteUri || feedURL.Scheme.ToLowerInvariant() is not ("https" or "http"))
            throw new UserIssue("RSS feed URL must use http or https.");
        int clampedLimit = Math.Max(1, Math.Min(50, limit));
        string feed = feedURL.AbsoluteUri;
        return new ShortcutWorkflow(name, feedURL, new[]
        {
            new ShortcutAction("is.workflow.actions.downloadurl", "Get Contents of URL",
                new Dictionary<string, string> { ["WFURL"] = feed }),
            new ShortcutAction("is.workflow.actions.rss", "Get Items from RSS Feed",
                new Dictionary<string, string> { ["WFRSSItemQuantity"] = clampedLimit.ToString(CultureInfo.InvariantCulture), ["WFRSSFeedURL"] = feed }),
            new ShortcutAction("is.workflow.actions.showresult", "Show Result",
                new Dictionary<string, string> { ["Text"] = $"Latest {clampedLimit} items from {name}" })
        });
    }

    static XElement Key(string name) => new("key", name);

    /// Writes the workflow as a property list, the same document the Mac app exports.
    public string ExportPlist(string directory)
    {
        Directory.CreateDirectory(directory);
        string safe = Edit.SanitizeTitle(Name);
        string url = Path.Combine(directory, (safe.Length == 0 ? "RSS Shortcut" : safe) + ".shortcut");
        var actions = new XElement("array", Actions.Select(action => new XElement("dict",
            Key("WFWorkflowActionIdentifier"), new XElement("string", action.Identifier),
            Key("WFWorkflowActionParameters"), new XElement("dict", action.Parameters.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .SelectMany(pair => new[] { Key(pair.Key), new XElement("string", pair.Value) })))));
        var document = new XDocument(new XDeclaration("1.0", "UTF-8", null),
            new XDocumentType("plist", "-//Apple//DTD PLIST 1.0//EN", "http://www.apple.com/DTDs/PropertyList-1.0.dtd", null),
            new XElement("plist", new XAttribute("version", "1.0"), new XElement("dict",
                Key("WFWorkflowActions"), actions,
                Key("WFWorkflowClientVersion"), new XElement("string", "2605.0.5"),
                Key("WFWorkflowMinimumClientVersion"), new XElement("integer", 900),
                Key("WFWorkflowName"), new XElement("string", Name))));
        using var text = new MemoryStream();
        using (var writer = XmlWriter.Create(text, new XmlWriterSettings { Indent = true, IndentChars = "\t", Encoding = new UTF8Encoding(false) }))
            document.Save(writer);
        Files.WriteAtomically(url, text.ToArray());
        return url;
    }

    static XElement? Value(XElement? dict, string key) =>
        dict?.Elements("key").FirstOrDefault(item => item.Value == key)?.ElementsAfterSelf().FirstOrDefault();

    static XElement Root(string url)
    {
        string name = Path.GetFileName(url);
        if (!Files.Readable(url)) throw new UserIssue($"Shortcut file {name} not found.");
        try
        {
            using var reader = XmlReader.Create(url, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
            var dict = XDocument.Load(reader).Root?.Element("dict");
            if (dict != null && Value(dict, "WFWorkflowName")?.Name.LocalName == "string" &&
                Value(dict, "WFWorkflowActions")?.Name.LocalName == "array") return dict;
        }
        catch (XmlException) { }
        throw new UserIssue($"Shortcut file {name} is not a valid workflow plist.");
    }

    public static (string Name, IReadOnlyList<string> ActionIdentifiers, string? FeedURL) VerifyExportedPlist(string url)
    {
        var dict = Root(url);
        var actions = Value(dict, "WFWorkflowActions")!.Elements("dict").ToList();
        var ids = actions.Select(action => Value(action, "WFWorkflowActionIdentifier"))
            .Where(id => id?.Name.LocalName == "string").Select(id => id!.Value).ToList();
        string? feedURL = actions.Select(action => Value(Value(action, "WFWorkflowActionParameters"), "WFRSSFeedURL")?.Value)
            .FirstOrDefault(feed => feed != null);
        return (Value(dict, "WFWorkflowName")!.Value, ids, feedURL);
    }

    /// How many feed items the saved workflow asks for.
    public static int FeedLimit(string url)
    {
        string? quantity = Value(Root(url), "WFWorkflowActions")!.Elements("dict")
            .Select(action => Value(Value(action, "WFWorkflowActionParameters"), "WFRSSItemQuantity")?.Value)
            .FirstOrDefault(value => value != null);
        return int.TryParse(quantity, NumberStyles.Integer, CultureInfo.InvariantCulture, out int limit) ? Math.Clamp(limit, 1, 50) : 5;
    }
}

// MARK: - Non-destructive photo editing and curve adjustments

sealed record ToneCurve(double P0, double P1, double P2, double P3, double P4)
{
    public static readonly ToneCurve Neutral = new(0.0, 0.25, 0.50, 0.75, 1.0);
    public static readonly ToneCurve BrightenUnderexposed = new(0.04, 0.38, 0.66, 0.85, 0.98);
    public static readonly ToneCurve ReduceOverexposure = new(0.0, 0.18, 0.42, 0.68, 0.92);

    /// The curve through the five points, for an input between zero and one.
    public double At(double x)
    {
        double[] p = { P0, P1, P2, P3, P4 };
        double t = Math.Clamp(x, 0, 1) * 4;
        int i = Math.Min(3, (int)t);
        double u = t - i;
        double before = i > 0 ? p[i - 1] : 2 * p[0] - p[1], after = i < 3 ? p[i + 2] : 2 * p[4] - p[3];
        double a = p[i], b = p[i + 1];
        return 0.5 * (2 * a + (b - before) * u + (2 * before - 5 * a + 4 * b - after) * u * u +
            (3 * a - before - 3 * b + after) * u * u * u);
    }
}

abstract record AdjustmentLayerKind
{
    public sealed record Curves(ToneCurve Curve) : AdjustmentLayerKind;
    public sealed record Exposure(double Ev) : AdjustmentLayerKind;
    public sealed record Saturation(double Amount) : AdjustmentLayerKind;
    public sealed record Contrast(double Amount) : AdjustmentLayerKind;
}

sealed record AdjustmentLayer
{
    public Guid Id { get; init; }
    public string Name { get; init; }
    public AdjustmentLayerKind Kind { get; init; }
    public bool Visible { get; init; }
    public double Opacity { get; init; }
    public bool HasMask { get; init; }

    public AdjustmentLayer(string name, AdjustmentLayerKind kind, bool visible = true, double opacity = 1.0,
        bool hasMask = true, Guid? id = null)
    {
        Id = id ?? Guid.NewGuid();
        Name = name;
        Kind = kind;
        Visible = visible;
        Opacity = Math.Max(0, Math.Min(1, opacity));
        HasMask = hasMask;
    }
}

sealed record PhotoInspection(string SourceURL, int Width, int Height, double OriginalMeanLuminance,
    double EditedMeanLuminance, double ClippedHighlightRatio, bool IsOverexposed, int VisibleLayerCount,
    int TotalLayerCount, bool IsModified, string? SavedURL)
{
    public string Summary
    {
        get
        {
            string saveText = IsModified ? "unsaved" : SavedURL != null ? "saved" : "unchanged";
            string exposureNote = IsOverexposed ? "overexposed warning" : "balanced exposure";
            string Two(double value) => value.ToString("0.00", CultureInfo.InvariantCulture);
            return $"Photo {Width}x{Height} · layers {VisibleLayerCount}/{TotalLayerCount} visible · " +
                $"luminance {Two(OriginalMeanLuminance)} -> {Two(EditedMeanLuminance)} ({exposureNote}) · {saveText}";
        }
    }
}

sealed class PhotoDocument
{
    /// Reads image formats Core cannot read itself. The Windows app registers its own imaging here.
    public static Func<string, Raster?>? Decoder { get; set; }

    public string SourceURL { get; }
    readonly Raster originalImage;
    readonly double originalLuminance;
    public IReadOnlyList<AdjustmentLayer> Layers { get; private set; } = Array.Empty<AdjustmentLayer>();
    readonly List<IReadOnlyList<AdjustmentLayer>> history = new();
    public bool IsModified { get; private set; }
    public string? SavedURL { get; private set; }
    public Uri? ApprovedWebEditorURL { get; private set; }

    public bool CanUndo => history.Count > 0;

    public PhotoDocument(string sourceURL)
    {
        if (!Files.Readable(sourceURL)) throw new UserIssue($"Could not read image at {Path.GetFileName(sourceURL)}.");
        SourceURL = sourceURL;
        originalImage = Load(sourceURL) ?? throw new UserIssue("Select a valid image file.");
        originalLuminance = MeasureLuminance(originalImage).Mean;
    }

    static Raster? Load(string url)
    {
        try
        {
            byte[] data = File.ReadAllBytes(url);
            if (Raster.FromPng(data) is Raster png) return png;
            if (Decoder?.Invoke(url) is Raster decoded) return decoded;
            // Anything else the media tools understand becomes a PNG first.
            if (LocalProcess.Ffmpeg.Executable() == null) return null;
            byte[] converted = Task.Run(() => LocalProcess.Ffmpeg.Run(new[] { "-v", "error", "-i", url, "-frames:v", "1",
                "-pix_fmt", "rgba", "-f", "image2pipe", "-vcodec", "png", "-" })).GetAwaiter().GetResult();
            return Raster.FromPng(converted);
        }
        catch (Exception e) when (e is UserIssue or IOException or UnauthorizedAccessException) { return null; }
    }

    public void SetApprovedWebEditor(Uri url)
    {
        if (!url.IsAbsoluteUri || url.Host.Length == 0 || url.Scheme.ToLowerInvariant() != "https")
            throw new UserIssue("Online editor must be an approved HTTPS URL.");
        ApprovedWebEditorURL = url;
    }

    public void AddLayer(AdjustmentLayer layer)
    {
        history.Add(Layers);
        Layers = Layers.Append(layer).ToList();
        IsModified = true;
    }

    public void SetLayerVisibility(string name, bool visible)
    {
        var match = Layers.FirstOrDefault(layer => layer.Name.Contains(name, StringComparison.OrdinalIgnoreCase))
            ?? throw new UserIssue($"No adjustment layer matching \"{name}\".");
        history.Add(Layers);
        Layers = Layers.Select(layer => ReferenceEquals(layer, match) ? layer with { Visible = visible } : layer).ToList();
        IsModified = true;
    }

    public void RefineOverexposure()
    {
        history.Add(Layers);
        Layers = Layers.Concat(new[]
        {
            new AdjustmentLayer("Highlight Recovery", new AdjustmentLayerKind.Curves(ToneCurve.ReduceOverexposure)),
            new AdjustmentLayer("Exposure Trim", new AdjustmentLayerKind.Exposure(-0.45))
        }).ToList();
        IsModified = true;
    }

    public void Undo()
    {
        if (history.Count == 0) throw new UserIssue("Nothing to undo in photo editor.");
        Layers = history[^1];
        history.RemoveAt(history.Count - 1);
        IsModified = true;
    }

    static readonly double[] toLinear = Enumerable.Range(0, 256).Select(value =>
    {
        double c = value / 255.0;
        return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
    }).ToArray();

    static byte ToByte(double linear)
    {
        double c = Math.Clamp(linear, 0, 1);
        c = c <= 0.0031308 ? c * 12.92 : 1.055 * Math.Pow(c, 1 / 2.4) - 0.055;
        return (byte)Math.Round(Math.Clamp(c, 0, 1) * 255);
    }

    /// Applies every visible layer to the untouched original, in linear light, and measures the result.
    public (Raster CgImage, PhotoInspection Inspection) Render()
    {
        var active = Layers.Where(layer => layer.Visible && layer.Opacity > 0).ToList();
        var output = new Raster(originalImage.Width, originalImage.Height);
        byte[] from = originalImage.Pixels, to = output.Pixels;
        // Every pixel with the same color gets the same result, so each color is worked out once.
        var done = new Dictionary<int, int>();
        for (int i = 0; i < from.Length; i += 4)
        {
            int key = from[i] << 16 | from[i + 1] << 8 | from[i + 2];
            if (!done.TryGetValue(key, out int packed))
            {
                double r = toLinear[from[i]], g = toLinear[from[i + 1]], b = toLinear[from[i + 2]];
                foreach (var layer in active)
                {
                    switch (layer.Kind)
                    {
                        case AdjustmentLayerKind.Curves curves:
                            r = curves.Curve.At(r);
                            g = curves.Curve.At(g);
                            b = curves.Curve.At(b);
                            break;
                        case AdjustmentLayerKind.Exposure exposure:
                            double gain = Math.Pow(2, exposure.Ev * layer.Opacity);
                            r *= gain;
                            g *= gain;
                            b *= gain;
                            break;
                        case AdjustmentLayerKind.Saturation saturation:
                            double gray = 0.2126 * r + 0.7152 * g + 0.0722 * b;
                            r = gray + (r - gray) * saturation.Amount;
                            g = gray + (g - gray) * saturation.Amount;
                            b = gray + (b - gray) * saturation.Amount;
                            break;
                        case AdjustmentLayerKind.Contrast contrast:
                            r = (r - 0.5) * contrast.Amount + 0.5;
                            g = (g - 0.5) * contrast.Amount + 0.5;
                            b = (b - 0.5) * contrast.Amount + 0.5;
                            break;
                    }
                }
                packed = ToByte(r) << 16 | ToByte(g) << 8 | ToByte(b);
                done[key] = packed;
            }
            to[i] = (byte)(packed >> 16);
            to[i + 1] = (byte)(packed >> 8);
            to[i + 2] = (byte)packed;
            to[i + 3] = from[i + 3];
        }
        var stats = MeasureLuminance(output);
        return (output, new PhotoInspection(SourceURL, output.Width, output.Height, originalLuminance, stats.Mean,
            stats.ClippedRatio, stats.ClippedRatio > 0.15 || stats.Mean > 0.85, Layers.Count(layer => layer.Visible),
            Layers.Count, IsModified, SavedURL));
    }

    public string Save(string directory, string? name = null)
    {
        Directory.CreateDirectory(directory);
        byte[] png = Render().CgImage.ToPng();
        string clean = Edit.SanitizeTitle(name ?? Path.GetFileNameWithoutExtension(SourceURL) + " Edited");
        string url = Path.Combine(directory, (clean.Length == 0 ? "Edited Photo" : clean) + ".png");
        Files.WriteAtomically(url, png);
        SavedURL = url;
        IsModified = false;
        return url;
    }

    public static PhotoInspection ReopenAndVerify(string url)
    {
        var inspection = new PhotoDocument(url).Render().Inspection;
        return inspection with { SourceURL = url, VisibleLayerCount = 0, TotalLayerCount = 0, IsModified = false, SavedURL = url };
    }

    // The mean brightness and the share of blown highlights, sampled on a grid of at most 128 by 128.
    static (double Mean, double ClippedRatio) MeasureLuminance(Raster image)
    {
        int w = Math.Min(image.Width, 128), h = Math.Min(image.Height, 128), clipped = 0;
        double sum = 0;
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            int sx = Math.Min(image.Width - 1, (int)((x + 0.5) * image.Width / w));
            int sy = Math.Min(image.Height - 1, (int)((y + 0.5) * image.Height / h));
            int i = (sy * image.Width + sx) * 4;
            double lum = 0.2126 * image.Pixels[i] / 255.0 + 0.7152 * image.Pixels[i + 1] / 255.0 + 0.0722 * image.Pixels[i + 2] / 255.0;
            sum += lum;
            if (lum >= 0.96) clipped++;
        }
        int total = Math.Max(1, w * h);
        return (sum / total, (double)clipped / total);
    }
}
