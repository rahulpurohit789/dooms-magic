using System.Globalization;
using System.Text.Json.Serialization;

namespace DoomsMagic;

// Shared building blocks for the platform-neutral half of Doom's Magic. Everything in
// Core compiles into the Windows app and into the tests that run on any system.

/// Text cut the way Swift's prefix cuts a String: by characters as a person sees them, never inside an emoji.
static class Characters
{
    public static string Prefix(string text, int count)
    {
        var info = new StringInfo(text);
        return info.LengthInTextElements <= count ? text : info.SubstringByTextElements(0, count);
    }
}

/// A failure whose message is written for the person using DoomsMagic.
sealed class UserIssue : Exception
{
    public UserIssue(string message) : base(message) { }
    public UserIssue(string message, Exception inner) : base(message, inner) { }
}

static class AppPaths
{
    static string? data;
    /// Where Doom's Magic keeps its own files. Tests point this at a scratch folder.
    public static string Data
    {
        get => data ??= Environment.GetEnvironmentVariable("DOOMSMAGIC_HOME") is { Length: > 0 } home ? home :
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DoomsMagic");
        set => data = value;
    }
}

static class Json
{
    public static readonly JsonSerializerOptions Options = Make();
    static JsonSerializerOptions Make()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        // A null rectangle has infinite coordinates, which plain JSON numbers cannot carry.
        options.NumberHandling = JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.AllowNamedFloatingPointLiterals;
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }
    public static string Encode(object value) => JsonSerializer.Serialize(value, Options);
    public static T? Decode<T>(string text) => JsonSerializer.Deserialize<T>(text, Options);
}

/// Colors travel as text so that Core never depends on a drawing library.
static class Hex
{
    static readonly Dictionary<string, string> names = new(StringComparer.OrdinalIgnoreCase)
    {
        ["white"]="#FFFFFF", ["black"]="#000000", ["red"]="#FF0000", ["green"]="#008000", ["blue"]="#0000FF",
        ["yellow"]="#FFFF00", ["pink"]="#FFC0CB", ["purple"]="#800080", ["orange"]="#FFA500", ["gray"]="#808080",
        ["grey"]="#808080", ["cyan"]="#00FFFF", ["magenta"]="#FF00FF", ["brown"]="#A52A2A", ["teal"]="#008080",
        ["gold"]="#FFD700", ["silver"]="#C0C0C0", ["navy"]="#000080", ["lime"]="#00FF00", ["violet"]="#EE82EE"
    };

    /// Reads #RGB, #RRGGBB, #AARRGGBB or a common color name.
    public static bool TryParse(string? text, out (byte R, byte G, byte B) color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        string value = text.Trim();
        if (names.TryGetValue(value, out var named)) value = named;
        if (value[0] != '#') return false;
        string digits = value[1..];
        if (digits.Length == 3) digits = string.Concat(digits.Select(c => $"{c}{c}"));
        if (digits.Length == 8) digits = digits[2..];
        if (digits.Length != 6 || !int.TryParse(digits, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int rgb))
            return false;
        color = ((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
        return true;
    }
}

// Geometry in the same shape the Mac sources use, so ported logic reads the same.
// Units are whatever the caller measures in: pixels, points or fractions of a display.
readonly record struct CGPoint(double X, double Y)
{
    public static readonly CGPoint Zero = new(0, 0);
}

readonly record struct CGSize(double Width, double Height)
{
    public static readonly CGSize Zero = new(0, 0);
}

readonly record struct CGVector(double Dx, double Dy)
{
    public static readonly CGVector Zero = new(0, 0);
}

readonly record struct CGRect(double X, double Y, double Width, double Height)
{
    public static readonly CGRect Zero = new(0, 0, 0, 0);
    /// The result of intersecting two rectangles that do not overlap.
    public static readonly CGRect Null = new(double.PositiveInfinity, double.PositiveInfinity, 0, 0);
    public CGRect(CGPoint origin, CGSize size) : this(origin.X, origin.Y, size.Width, size.Height) { }
    [JsonIgnore] public CGPoint Origin => new(X, Y);
    [JsonIgnore] public CGSize Size => new(Width, Height);
    [JsonIgnore] public double MinX => Math.Min(X, X + Width);
    [JsonIgnore] public double MaxX => Math.Max(X, X + Width);
    [JsonIgnore] public double MinY => Math.Min(Y, Y + Height);
    [JsonIgnore] public double MaxY => Math.Max(Y, Y + Height);
    [JsonIgnore] public double MidX => X + Width / 2;
    [JsonIgnore] public double MidY => Y + Height / 2;
    [JsonIgnore] public bool IsNull => double.IsInfinity(X) || double.IsInfinity(Y);
    [JsonIgnore] public bool IsEmpty => IsNull || Width == 0 || Height == 0;
    [JsonIgnore] public CGRect Standardized => IsNull ? this : new(MinX, MinY, Math.Abs(Width), Math.Abs(Height));
    public bool Contains(CGPoint point) =>
        !IsNull && point.X >= MinX && point.X < MaxX && point.Y >= MinY && point.Y < MaxY;
    public bool Contains(CGRect other) => !IsNull && !other.IsNull && Union(other) == Standardized;
    public bool Intersects(CGRect other) => !Intersection(other).IsNull;

    /// Rectangles that only share an edge do not intersect.
    public CGRect Intersection(CGRect other)
    {
        if (IsNull || other.IsNull) return Null;
        double left = Math.Max(MinX, other.MinX), right = Math.Min(MaxX, other.MaxX);
        double top = Math.Max(MinY, other.MinY), bottom = Math.Min(MaxY, other.MaxY);
        return right <= left || bottom <= top ? Null : new(left, top, right - left, bottom - top);
    }

    public CGRect Union(CGRect other)
    {
        if (IsNull) return other;
        if (other.IsNull) return this;
        double left = Math.Min(MinX, other.MinX), top = Math.Min(MinY, other.MinY);
        return new(left, top, Math.Max(MaxX, other.MaxX) - left, Math.Max(MaxY, other.MaxY) - top);
    }

    /// Positive amounts shrink the rectangle. Shrinking past nothing gives Null.
    public CGRect InsetBy(double dx, double dy)
    {
        if (IsNull) return this;
        var r = Standardized;
        double width = r.Width - 2 * dx, height = r.Height - 2 * dy;
        return width < 0 || height < 0 ? Null : new(r.X + dx, r.Y + dy, width, height);
    }

    public CGRect OffsetBy(double dx, double dy) => IsNull ? this : new(X + dx, Y + dy, Width, Height);

    // The generated text would print Standardized, which is a rectangle that prints itself, without end.
    public override string ToString() => FormattableString.Invariant($"({X}, {Y}, {Width}, {Height})");
}

/// A small persistent key-value store, the counterpart of UserDefaults on the Mac.
/// Create one without a path for a store that lives only in memory.
sealed class UserDefaults
{
    static UserDefaults? standard;
    public static UserDefaults Standard
    {
        get => standard ??= new(Path.Combine(AppPaths.Data, "defaults.json"));
        set => standard = value;
    }

    readonly string? path;
    readonly object gate = new();
    JsonObject values = new();

    public UserDefaults(string? path = null)
    {
        this.path = path;
        if (path == null || !File.Exists(path)) return;
        try { values = JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? new(); }
        catch (Exception e) when (e is JsonException or IOException) { values = new(); }
    }

    public bool Has(string key) { lock (gate) return values.ContainsKey(key); }
    public string? String(string key) => Object<string>(key);
    public bool Bool(string key) => Object<bool>(key);
    public int Integer(string key) => Object<int>(key);
    public double Double(string key) => Object<double>(key);
    public byte[]? Data(string key) => Object<byte[]>(key);
    public string[]? StringArray(string key) => Object<string[]>(key);

    /// Reads a stored value, or the type's default when it is missing or has another shape.
    public T? Object<T>(string key)
    {
        lock (gate)
        {
            if (!values.TryGetPropertyValue(key, out var node) || node == null) return default;
            try { return node.Deserialize<T>(Json.Options); }
            catch (Exception e) when (e is JsonException or InvalidOperationException or NotSupportedException) { return default; }
        }
    }

    public void Set<T>(T value, string key)
    {
        lock (gate)
        {
            if (value == null) values.Remove(key);
            else values[key] = JsonSerializer.SerializeToNode(value, Json.Options);
            Save();
        }
    }

    public void RemoveObject(string key)
    {
        lock (gate) { if (values.Remove(key)) Save(); }
    }

    void Save()
    {
        if (path == null) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path + ".tmp", values.ToJsonString(Json.Options));
        File.Move(path + ".tmp", path, true);
    }
}
