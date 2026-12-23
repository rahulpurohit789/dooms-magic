using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace DoomsMagic;

/// How long Doom's Magic waits for one model request, and what it says while it waits and when it stops waiting.
/// A model on this PC or the local network gets longer than a cloud service: it runs on whatever hardware is
/// there, and a small vision model on a CPU can need a minute for one screenshot.
static class ModelWait
{
    /// Cloud services return one action within seconds, reasoning models within about half a minute.
    public static readonly TimeSpan Cloud = TimeSpan.FromSeconds(90);
    /// Three times the minute a small local vision model needed for one screenshot on an 8-core PC.
    public static readonly TimeSpan Local = TimeSpan.FromSeconds(180);

    /// The limit for a profile's endpoint.
    public static TimeSpan Limit(Profile settings) => IsLocal(settings) ? Local : Cloud;

    public static bool IsLocal(Profile settings) =>
        Uri.TryCreate(settings.Endpoint.Trim().Replace("{model}", "model"), UriKind.Absolute, out var url) && IsLocal(url);

    /// True for this PC and the private network: loopback, private and link-local addresses, and local names.
    public static bool IsLocal(Uri url)
    {
        if (url.IsLoopback) return true;
        string host = url.DnsSafeHost.ToLowerInvariant();
        if (IPAddress.TryParse(host, out var address))
        {
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            if (address.AddressFamily == AddressFamily.InterNetworkV6)
                return address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6UniqueLocal;
            byte[] part = address.GetAddressBytes();
            return part[0] == 10 || part[0] == 172 && part[1] is >= 16 and <= 31 || part[0] == 192 && part[1] == 168 ||
                part[0] == 169 && part[1] == 254 || part[0] == 100 && part[1] is >= 64 and <= 127;
        }
        return !host.Contains('.') || host.EndsWith(".local", StringComparison.Ordinal) || host.EndsWith(".lan", StringComparison.Ordinal) ||
            host.EndsWith(".internal", StringComparison.Ordinal) || host.EndsWith(".home.arpa", StringComparison.Ordinal);
    }

    /// What the bar says while a request is out. Only the seconds move: nothing streams back to show more.
    /// A timer can wake a little early, so the seconds are rounded, not cut.
    public static string Waiting(bool local, TimeSpan elapsed) =>
        (local ? "Local model is working · " : "Waiting for the model · ") + (int)Math.Round(elapsed.TotalSeconds, MidpointRounding.AwayFromZero) + " s";

    /// What the person reads when a model took longer than its limit.
    public static string TimedOut(Profile settings, TimeSpan limit, bool picture)
    {
        string seconds = Math.Max(1, (int)Math.Round(limit.TotalSeconds)) + " s";
        if (!IsLocal(settings)) return $"{Profile.DisplayName(settings.Kind)} didn’t answer within {seconds}. Check your connection and try again.";
        return $"The local model took longer than {seconds}. " +
            (picture ? "A smaller model, or turning off Use screen context, answers faster on this PC." : "A smaller model answers faster on this PC.");
    }

    /// What the person reads when nothing listens at a local endpoint.
    public static string Unreachable(Uri url) =>
        $"Nothing answers at {url.GetLeftPart(UriPartial.Authority)}. Start your local model server, then try again.";
}

/// The wordings providers use when a model takes no pictures, as they appear in an error body. A new wording is one line.
static class PictureRefusal
{
    public static readonly int[] Statuses = { 400, 415, 422 };

    public static readonly string[] Wordings =
    {
        // Ollama and llama.cpp: "Multimodal data provided, but model does not support multimodal requests."
        // LM Studio: "Model does not support images." Anthropic and Mistral style: "does not support image input".
        @"does(?:n['’]t| not) support (?:multi-?modal|images?|image input|image content|vision|visual input)",
        // llama.cpp: "image input is not supported", gateways: "vision is not supported for this model".
        @"(?:multi-?modal|image|vision)(?: input| inputs| data| content| parts?| requests?)? (?:is |are )?not (?:supported|enabled|available)",
        // vLLM: "... is not a multimodal model".
        @"not a multi-?modal model",
        // OpenAI: "Invalid content type. image_url is only supported by certain models."
        @"image_url\b.{0,80}(?:not supported|unsupported|only supported by certain models|not allowed)",
        @"(?:invalid|unsupported|unknown) content(?: part)? type.{0,20}image",
        // Gemini: "Image input modality is not enabled for models/..."
        @"image (?:input )?modality is not (?:enabled|supported)",
        // llama.cpp: "if this is unexpected, you may need to provide the mmproj".
        @"\bmmproj\b"
    };

    static readonly Regex[] patterns = Wordings.Select(wording => new Regex(wording, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)).ToArray();

    /// True when a failed response says the model can't take the picture that was sent.
    public static bool Matches(int status, byte[] body) => Statuses.Contains(status) && Matches(Encoding.UTF8.GetString(body));

    public static bool Matches(string body) => patterns.Any(pattern => pattern.IsMatch(body));
}

/// The optional fields of a Chat Completions body that some servers refuse, and the wordings they refuse them with.
static class ParameterRefusal
{
    public static readonly string[] Fields = { "max_tokens", "max_completion_tokens", "temperature", "response_format" };

    // OpenAI: "Unsupported parameter: 'max_tokens' is not supported with this model. Use 'max_completion_tokens' instead."
    // and "Unsupported value: 'temperature' does not support 0 with this model." vLLM: "Extra inputs are not permitted".
    // LM Studio: "'response_format.type' must be 'json_schema' or 'text'". Azure: "Unrecognized request argument supplied".
    public static readonly string[] Wordings =
    {
        "unsupported", "not supported", "does not support", "unrecognized", "unknown parameter", "unknown field", "not permitted",
        "extra_forbidden", "not allowed", "must be"
    };

    /// The field a refused request names, or nothing. OpenAI names it in error.param; otherwise the first field the message names.
    public static string? Refused(int status, byte[] body)
    {
        if (status is not (400 or 422)) return null;
        string text = Encoding.UTF8.GetString(body).ToLowerInvariant();
        if (!Wordings.Any(text.Contains)) return null;
        if (Param(body) is { } named && Fields.Contains(named)) return named;
        return Fields.Select(field => (Field: field, Found: Regex.Match(text, $@"(?<![a-z_]){field}(?![a-z_])", RegexOptions.CultureInvariant)))
            .Where(item => item.Found.Success).OrderBy(item => item.Found.Index).Select(item => item.Field).FirstOrDefault();
    }

    static string? Param(byte[] body)
    {
        try { return JsonNode.Parse(body)?["error"]?["param"]?.GetValue<string>(); }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException or FormatException) { return null; }
    }
}

/// The optional fields a Windows tools request carries. api.openai.com takes max_completion_tokens for every chat model,
/// and its reasoning models take no other limit; other servers start with the long-standing max_tokens. A shape a server
/// asked for is kept for that profile until Doom's Magic quits.
sealed record BodyShape(bool CompletionTokens, bool Temperature = true, bool JsonMode = true)
{
    static readonly ConcurrentDictionary<string, BodyShape> learned = new();

    public static BodyShape For(Profile settings) =>
        learned.TryGetValue(Provider.Key(settings), out var shape) ? shape : new(OpenAI(settings));

    static bool OpenAI(Profile settings) =>
        Uri.TryCreate(settings.Endpoint.Trim(), UriKind.Absolute, out var url) && url.Host.Equals("api.openai.com", StringComparison.OrdinalIgnoreCase);

    public static void Learn(Profile settings, BodyShape shape) => learned[Provider.Key(settings)] = shape;

    /// The shape without a refused field, the token limit under its other name, or nothing when it doesn't send that field.
    public BodyShape? Without(string field) => field switch
    {
        "max_tokens" when !CompletionTokens => this with { CompletionTokens = true },
        "max_completion_tokens" when CompletionTokens => this with { CompletionTokens = false },
        "temperature" when Temperature => this with { Temperature = false },
        "response_format" when JsonMode => this with { JsonMode = false },
        _ => null
    };
}

/// Marks a refused request whose model takes no pictures. It travels as the inner exception of the UserIssue.
sealed class PicturesRefused : Exception
{
    public PicturesRefused() : base("The model takes no pictures.") { }
}

/// Marks a refused request that names one optional body field. It travels as the inner exception of the UserIssue.
sealed class ParameterRefused : Exception
{
    public string Field { get; }
    public ParameterRefused(string field) : base("The server refused " + field + ".") => Field = field;
}
