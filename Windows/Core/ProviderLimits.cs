using System.Globalization;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json.Serialization;

namespace DoomsMagic;

/// One usage window a provider reports. RawValue is the text shown to the person.
[JsonConverter(typeof(Converter))]
sealed class AllowanceBucket
{
    public static readonly AllowanceBucket FiveHour = new("fiveHour", "5-hour allowance");
    public static readonly AllowanceBucket Weekly = new("weekly", "Weekly allowance");
    public static readonly AllowanceBucket Requests = new("requests", "Request limit");
    public static readonly AllowanceBucket Tokens = new("tokens", "Token limit");
    public static readonly IReadOnlyList<AllowanceBucket> AllCases = new[] { FiveHour, Weekly, Requests, Tokens };

    public string Name { get; }
    public string RawValue { get; }
    AllowanceBucket(string name, string rawValue) { Name = name; RawValue = rawValue; }
    public override string ToString() => RawValue;

    internal sealed class Converter : JsonConverter<AllowanceBucket>
    {
        public override AllowanceBucket Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            string? text = reader.GetString();
            return AllCases.FirstOrDefault(c => c.RawValue == text || c.Name == text)
                ?? throw new JsonException("Unknown allowance bucket.");
        }
        public override void Write(Utf8JsonWriter writer, AllowanceBucket value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.RawValue);
        public override AllowanceBucket ReadAsPropertyName(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            Read(ref reader, type, options);
        public override void WriteAsPropertyName(Utf8JsonWriter writer, AllowanceBucket value, JsonSerializerOptions options) =>
            writer.WritePropertyName(value.RawValue);
    }
}

enum CreditState
{
    Unknown,
    None,
    Available,
    UsingCredits,
    Exhausted
}

enum ProviderMetadataProvenance
{
    ProviderHeaders,
    ProviderErrorBody,
    UsageEndpoint,
    LocalEstimate
}

sealed record TransportFailure(TransportFailure.FailureKind Kind, int? StatusCode, string Message, bool Retryable)
{
    public enum FailureKind
    {
        Offline,
        Timeout,
        TlsOrHost,
        Cancelled,
        Authentication,
        ServerError,
        MalformedResponse,
        Unknown
    }
}

/// What one response said about limits. Provider is the profile kind text, such as Profile.Chat.
sealed record ProviderLimitMetadata(
    string Provider,
    int StatusCode,
    double? RetryAfterSeconds,
    long? RequestsLimit,
    long? RequestsRemaining,
    string? RequestsReset,
    long? TokensLimit,
    long? TokensRemaining,
    string? TokensReset,
    string? ErrorCode,
    string SanitizedMessage,
    ProviderMetadataProvenance Provenance)
{
    [JsonIgnore] public int? RequestUsagePercent => Percent(RequestsLimit, RequestsRemaining);
    [JsonIgnore] public int? TokenUsagePercent => Percent(TokensLimit, TokensRemaining);

    static int? Percent(long? limit, long? remaining)
    {
        if (limit is not > 0 || remaining is not long left) return null;
        long used = limit.Value - Math.Min(limit.Value, Math.Max(0, left));
        return (int)Math.Floor((double)used / limit.Value * 100.0);
    }

    [JsonIgnore] public (AllowanceBucket Bucket, int Percent)? HighestReportedUsage
    {
        get
        {
            (AllowanceBucket Bucket, int Percent)? best = null;
            if (RequestUsagePercent is int requests) best = (AllowanceBucket.Requests, requests);
            // When both are equally used the request limit is reported, as on the Mac.
            if (TokenUsagePercent is int tokens && (best == null || tokens > best.Value.Percent))
                best = (AllowanceBucket.Tokens, tokens);
            return best;
        }
    }

    static readonly string[] quotaCodes =
    {
        "insufficient_quota",
        "billing_hard_limit_reached",
        "quota_exceeded",
        "out_of_usage",
        "credit_balance_too_low"
    };

    static readonly string[] rateCodes =
    {
        "rate_limit_exceeded",
        "rate_limit_error",
        "resource_exhausted",
        "too_many_requests",
        "tokens_exceeded"
    };

    [JsonIgnore] public bool IsQuotaExhaustedCode => ErrorCode != null && quotaCodes.Contains(ErrorCode.ToLowerInvariant());
    [JsonIgnore] public bool IsRateLimitCode => ErrorCode != null && rateCodes.Contains(ErrorCode.ToLowerInvariant());
}

sealed record ProviderLimitState(
    ProviderLimitState.StateKind Kind,
    AllowanceBucket? Bucket,
    int? UsagePercent,
    CreditState CreditState,
    double? RetryAfterSeconds,
    string Message,
    ProviderLimitMetadata? Metadata,
    bool CanResumeWithContinue)
{
    public enum StateKind
    {
        RateLimited,
        QuotaExhausted,
        ThresholdPaused,
        UsingCreditsWarning
    }
}

static class ProviderLimitSanitizer
{
    static readonly (Regex Pattern, string Replacement)[] redactionPatterns =
    {
        (new(@"(?i)\bbearer\s+[A-Za-z0-9._\-~+/]+=*", RegexOptions.CultureInvariant), "Bearer [redacted]"),
        (new(@"\bsk-(?:proj-|ant-|live-|test-)?[A-Za-z0-9_\-]{12,}", RegexOptions.CultureInvariant), "[redacted-key]"),
        (new(@"\bAIza[0-9A-Za-z\-_]{20,}", RegexOptions.CultureInvariant), "[redacted-key]"),
        (new(@"(?i)\b(?:api[_-]?key|x-api-key|x-goog-api-key|authorization|token|secret)\s*[:=]\s*[^\s,;""']+",
            RegexOptions.CultureInvariant), "[redacted-credential]"),
        (new(@"(?i)https?://[^/\s:@]+:[^/\s@]+@", RegexOptions.CultureInvariant), "https://[redacted]@"),
        (new(@"\b[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}\b", RegexOptions.CultureInvariant), "[redacted-email]")
    };

    public static string Sanitize(string raw, int maxLength = 220)
    {
        string text = Regex.Replace(raw, @"[\r\n\t]+", " ");
        var kept = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.Control or UnicodeCategory.Format) continue;
            kept.Append(rune.ToString());
        }
        text = kept.ToString();
        foreach (var (pattern, replacement) in redactionPatterns) text = pattern.Replace(text, replacement);
        text = Regex.Replace(text, @"\s+", " ").Trim();
        var info = new StringInfo(text);
        if (info.LengthInTextElements > maxLength)
            text = info.SubstringByTextElements(0, maxLength).Trim() + "…";
        return text;
    }
}

static class ProviderLimitParser
{
    public static ProviderLimitMetadata ExtractMetadata(HttpResponseMessage response, byte[] data, string provider,
        DateTimeOffset? now = null) =>
        ExtractMetadata((int)response.StatusCode, Headers(response), data, provider, now);

    public static ProviderLimitMetadata ExtractMetadata(int statusCode, IEnumerable<KeyValuePair<string, string>> headerFields,
        byte[] data, string provider, DateTimeOffset? now = null)
    {
        var headers = LowercaseHeaders(headerFields);
        double? retryAfter = ParseRetryAfter(headers.GetValueOrDefault("retry-after"), now ?? DateTimeOffset.UtcNow);

        long? requestsLimit = IntHeader(headers,
            "x-ratelimit-limit-requests",
            "anthropic-ratelimit-requests-limit",
            "x-ratelimit-limit");
        long? requestsRemaining = IntHeader(headers,
            "x-ratelimit-remaining-requests",
            "anthropic-ratelimit-requests-remaining",
            "x-ratelimit-remaining");
        string? requestsReset = StringHeader(headers,
            "x-ratelimit-reset-requests",
            "anthropic-ratelimit-requests-reset",
            "x-ratelimit-reset");

        long? tokensLimit = IntHeader(headers,
            "x-ratelimit-limit-tokens",
            "anthropic-ratelimit-tokens-limit");
        long? tokensRemaining = IntHeader(headers,
            "x-ratelimit-remaining-tokens",
            "anthropic-ratelimit-tokens-remaining");
        string? tokensReset = StringHeader(headers,
            "x-ratelimit-reset-tokens",
            "anthropic-ratelimit-tokens-reset");

        var (code, bodyMessage) = ParseErrorBody(data);
        bool hasRateHeaders = requestsLimit != null || requestsRemaining != null ||
            tokensLimit != null || tokensRemaining != null || retryAfter != null;

        return new ProviderLimitMetadata(
            Provider: provider,
            StatusCode: statusCode,
            RetryAfterSeconds: retryAfter,
            RequestsLimit: requestsLimit,
            RequestsRemaining: requestsRemaining,
            RequestsReset: requestsReset,
            TokensLimit: tokensLimit,
            TokensRemaining: tokensRemaining,
            TokensReset: tokensReset,
            ErrorCode: code == null ? null : ProviderLimitSanitizer.Sanitize(code, 64),
            SanitizedMessage: ProviderLimitSanitizer.Sanitize(bodyMessage ?? ""),
            Provenance: hasRateHeaders ? ProviderMetadataProvenance.ProviderHeaders : ProviderMetadataProvenance.ProviderErrorBody);
    }

    public static ExecutionOutcome Classify(HttpResponseMessage response, byte[] data, string provider,
        DateTimeOffset? now = null) =>
        Classify((int)response.StatusCode, Headers(response), data, provider, now);

    public static ExecutionOutcome Classify(int statusCode, IEnumerable<KeyValuePair<string, string>> headerFields,
        byte[] data, string provider, DateTimeOffset? now = null)
    {
        int status = statusCode;
        if (status is >= 200 and <= 299) return new ExecutionOutcome.Success($"HTTP {status}");

        var metadata = ExtractMetadata(statusCode, headerFields, data, provider, now);

        // Every message ends with what the person can do; the provider's own words, when there are any, come before it.
        string said = metadata.SanitizedMessage.TrimEnd('.', ' ');
        if (status == 402 || metadata.IsQuotaExhaustedCode)
        {
            string detail = said == ""
                ? $"{Profile.DisplayName(provider)} quota exhausted. Add credits or wait for reset."
                : $"{Profile.DisplayName(provider)} quota exhausted: {said}. Add credits or wait for reset.";
            return new ExecutionOutcome.ProviderQuota(new ProviderLimitState(
                Kind: ProviderLimitState.StateKind.QuotaExhausted,
                Bucket: metadata.HighestReportedUsage?.Bucket,
                UsagePercent: 100,
                CreditState: CreditState.Exhausted,
                RetryAfterSeconds: metadata.RetryAfterSeconds,
                Message: detail,
                Metadata: metadata,
                CanResumeWithContinue: false));
        }

        if (status == 429 || metadata.IsRateLimitCode)
        {
            string retryHint;
            if (metadata.RetryAfterSeconds is > 0 and double wait)
                retryHint = $" Retry after {(long)Math.Ceiling(wait)}s.";
            else if ((metadata.RequestsReset ?? metadata.TokensReset) is { Length: > 0 } reset)
                retryHint = $" Resets in {ProviderLimitSanitizer.Sanitize(reset, 40)}.";
            else
                retryHint = " Wait briefly before retrying.";
            string detail = said == ""
                ? $"{Profile.DisplayName(provider)} rate limit reached (HTTP {status}).{retryHint}"
                : $"{Profile.DisplayName(provider)} rate limit reached: {said}.{retryHint}";
            return new ExecutionOutcome.ProviderQuota(new ProviderLimitState(
                Kind: ProviderLimitState.StateKind.RateLimited,
                Bucket: metadata.HighestReportedUsage?.Bucket ?? AllowanceBucket.Requests,
                UsagePercent: metadata.HighestReportedUsage?.Percent,
                CreditState: CreditState.Unknown,
                RetryAfterSeconds: metadata.RetryAfterSeconds,
                Message: detail,
                Metadata: metadata,
                CanResumeWithContinue: true));
        }

        if (status is 401 or 403)
            return new ExecutionOutcome.TransportFailure(new TransportFailure(
                Kind: TransportFailure.FailureKind.Authentication,
                StatusCode: status,
                Message: $"{Profile.DisplayName(provider)} rejected credentials (HTTP {status}). Check your API key and permissions in Manage Models.",
                Retryable: false));

        if (status is >= 500 and <= 599)
        {
            string detail = said == ""
                ? $"{Profile.DisplayName(provider)} server error (HTTP {status}). Try again shortly."
                : $"{Profile.DisplayName(provider)} server error (HTTP {status}): {said}. Try again shortly.";
            return new ExecutionOutcome.TransportFailure(new TransportFailure(
                Kind: TransportFailure.FailureKind.ServerError,
                StatusCode: status,
                Message: detail,
                Retryable: true));
        }

        string fallback = status == 404
            ? $"{Profile.DisplayName(provider)} found no such model or address (HTTP 404{(said == "" ? "" : ": " + said)}). Check the model ID and endpoint URL in Manage Models."
            : $"{Profile.DisplayName(provider)} returned HTTP {status}{(said == "" ? "" : ": " + said)}. Check the endpoint, model and key in Manage Models.";
        return new ExecutionOutcome.TransportFailure(new TransportFailure(
            Kind: TransportFailure.FailureKind.Unknown,
            StatusCode: status,
            Message: fallback,
            Retryable: false));
    }

    /// Sorts a failed send into cancelled, timed out, offline, unreachable or unknown. A local endpoint that refuses the
    /// connection has no server running. networkAvailable lets tests decide whether the machine counts as online.
    public static ExecutionOutcome Classify(Exception error, string provider, Func<bool>? networkAvailable = null, Uri? endpoint = null)
    {
        static ExecutionOutcome Failure(TransportFailure.FailureKind kind, string message, bool retryable) =>
            new ExecutionOutcome.TransportFailure(new TransportFailure(kind, null, message, retryable));

        var chain = new List<Exception>();
        for (Exception? e = error; e != null && chain.Count < 8; e = e.InnerException) chain.Add(e);

        // HttpClient reports its own timeout as a cancellation that wraps a TimeoutException.
        bool timedOut = chain.Any(e => e is TimeoutException ||
            e is SocketException { SocketErrorCode: SocketError.TimedOut });
        if (timedOut)
            return Failure(TransportFailure.FailureKind.Timeout,
                $"{Profile.DisplayName(provider)} timed out. Check your connection and try again.", true);

        if (error is OperationCanceledException)
            return Failure(TransportFailure.FailureKind.Cancelled, "Request cancelled.", true);

        if (error is HttpRequestException or HttpIOException or SocketException or AuthenticationException)
        {
            bool online;
            try { online = (networkAvailable ?? NetworkInterface.GetIsNetworkAvailable)(); }
            catch (Exception e) when (e is NetworkInformationException or PlatformNotSupportedException) { online = true; }

            var request = chain.OfType<HttpRequestException>().FirstOrDefault();
            var socket = chain.OfType<SocketException>().FirstOrDefault();
            bool lost = socket?.SocketErrorCode is SocketError.NetworkDown or SocketError.NetworkUnreachable or
                    SocketError.NetworkReset or SocketError.ConnectionReset or SocketError.ConnectionAborted ||
                chain.OfType<HttpIOException>().Any(e => e.HttpRequestError == HttpRequestError.ResponseEnded) ||
                request?.HttpRequestError == HttpRequestError.ResponseEnded;
            bool unreachable = chain.Any(e => e is AuthenticationException) ||
                request?.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError or
                    HttpRequestError.SecureConnectionError ||
                socket?.SocketErrorCode is SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData or
                    SocketError.ConnectionRefused or SocketError.HostUnreachable or SocketError.HostDown;
            bool secure = chain.Any(e => e is AuthenticationException) ||
                request?.HttpRequestError == HttpRequestError.SecureConnectionError;

            if (endpoint != null && ModelWait.IsLocal(endpoint) && !secure && (request?.HttpRequestError == HttpRequestError.ConnectionError ||
                    socket?.SocketErrorCode is SocketError.ConnectionRefused or SocketError.HostUnreachable or SocketError.HostDown))
                return Failure(TransportFailure.FailureKind.TlsOrHost, ModelWait.Unreachable(endpoint), true);
            if (lost || unreachable && !secure && !online)
                return Failure(TransportFailure.FailureKind.Offline,
                    $"No network connection while contacting {Profile.DisplayName(provider)}. Check your connection and try again.", true);
            if (unreachable)
                return Failure(TransportFailure.FailureKind.TlsOrHost,
                    $"Could not reach {Profile.DisplayName(provider)} securely. Check the endpoint URL.", false);
            return Failure(TransportFailure.FailureKind.Unknown, ProviderLimitSanitizer.Sanitize(error.Message), true);
        }

        return Failure(TransportFailure.FailureKind.Unknown, ProviderLimitSanitizer.Sanitize(error.Message), false);
    }

    public static DoomsMagic.UserIssue? UserIssue(ExecutionOutcome outcome) => outcome switch
    {
        ExecutionOutcome.Success => null,
        ExecutionOutcome.MissingConsent missing => new DoomsMagic.UserIssue(missing.Detail),
        ExecutionOutcome.AutomaticBlock block => new DoomsMagic.UserIssue(block.Detail),
        ExecutionOutcome.ReviewPending pending => new DoomsMagic.UserIssue($"Review pending: {pending.Request.Title}"),
        ExecutionOutcome.ProviderQuota quota => new DoomsMagic.UserIssue(quota.State.Message),
        ExecutionOutcome.TransportFailure failure => new DoomsMagic.UserIssue(failure.Failure.Message),
        _ => null
    };

    static IEnumerable<KeyValuePair<string, string>> Headers(HttpResponseMessage response)
    {
        foreach (var header in response.Headers)
            yield return new(header.Key, string.Join(", ", header.Value));
        if (response.Content == null) yield break;
        foreach (var header in response.Content.Headers)
            yield return new(header.Key, string.Join(", ", header.Value));
    }

    static Dictionary<string, string> LowercaseHeaders(IEnumerable<KeyValuePair<string, string>> headerFields)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in headerFields) result[key.ToLowerInvariant()] = value;
        return result;
    }

    static long? IntHeader(Dictionary<string, string> headers, params string[] keys)
    {
        foreach (string key in keys)
            if (headers.TryGetValue(key, out var value) &&
                long.TryParse(value.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long parsed))
                return parsed;
        return null;
    }

    static string? StringHeader(Dictionary<string, string> headers, params string[] keys)
    {
        foreach (string key in keys)
            if (headers.TryGetValue(key, out var value) && value.Trim() is { Length: > 0 } trimmed)
                return trimmed;
        return null;
    }

    static double? ParseRetryAfter(string? raw, DateTimeOffset now)
    {
        if (raw?.Trim() is not { Length: > 0 } value) return null;
        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) &&
            double.IsFinite(seconds))
            return Math.Max(0, seconds);
        if (DateTimeOffset.TryParseExact(value, "ddd, dd MMM yyyy HH:mm:ss 'GMT'", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date) ||
            DateTimeOffset.TryParseExact(value, "ddd, dd MMM yyyy HH:mm:ss zzz", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out date))
            return Math.Max(0, (date - now).TotalSeconds);
        return null;
    }

    // Reads only string values, skips a byte order mark, and lets a repeated key be the last one, as the Mac's
    // JSON reader does. Anything unreadable gives no code rather than failing the classification.
    static (string? Code, string? Message) ParseErrorBody(byte[] data)
    {
        ReadOnlyMemory<byte> body = data;
        if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF) body = body[3..];
        if (body.Length == 0) return (null, null);
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (null, null);

            static JsonElement? Last(JsonElement source, string key)
            {
                JsonElement? found = null;
                foreach (var property in source.EnumerateObject())
                    if (property.NameEquals(key)) found = property.Value;
                return found;
            }
            static string? Text(JsonElement source, string key) =>
                Last(source, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

            if (Last(root, "error") is { ValueKind: JsonValueKind.Object } error)
                return (Text(error, "code") ?? Text(error, "type") ?? Text(error, "status"), Text(error, "message"));
            return (Text(root, "code") ?? Text(root, "type"), Text(root, "message") ?? Text(root, "detail"));
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException) { return (null, null); }
    }
}

sealed record AllowanceSnapshot
{
    public AllowanceBucket Bucket { get; }
    public int UsagePercent { get; }
    public CreditState CreditState { get; }
    public DateTimeOffset? ResetAt { get; }
    public ProviderMetadataProvenance Provenance { get; }

    [JsonConstructor]
    public AllowanceSnapshot(AllowanceBucket bucket, int usagePercent, CreditState creditState = CreditState.Unknown,
        DateTimeOffset? resetAt = null, ProviderMetadataProvenance provenance = ProviderMetadataProvenance.ProviderHeaders)
    {
        Bucket = bucket;
        UsagePercent = Math.Max(0, Math.Min(100, usagePercent));
        CreditState = creditState;
        ResetAt = resetAt;
        Provenance = provenance;
    }
}

sealed record UsageNotice(AllowanceBucket Bucket, int ThresholdPercent, string Message,
    double FadeAfterSeconds = 20, bool IsWarning = false)
{
    public Guid Id { get; init; } = Guid.NewGuid();
}

sealed record PausedWorkState(AllowanceBucket Bucket, int UsagePercent, CreditState CreditState,
    string PreservedDraft, bool WasListening, string Message);

enum UsageRecoveryAction
{
    ContinueWork,
    ResumeVoice
}

abstract record UsageRecoveryOutcome
{
    public sealed record Resumed(string Draft, bool ResumeListening) : UsageRecoveryOutcome;
    public sealed record BlockedOutOfUsage(string Message) : UsageRecoveryOutcome;
    public sealed record NotPaused : UsageRecoveryOutcome;
}

/// Follows the usage a provider reports, pauses once per bucket at half and resumes only when asked.
/// Used from the interface thread.
sealed class UsageAllowanceTracker
{
    public static readonly int[] PrePauseThresholds = { 10, 20, 30, 40 };
    public static readonly int[] PostPauseThresholds = { 60, 70, 80, 90 };
    public const double NoticeFadeSeconds = 20;

    public event Action? Changed;

    public PausedWorkState? ActivePause { get; private set; }
    public UsageNotice? ActiveNotice { get; private set; }
    public ProviderLimitMetadata? LastMetadata { get; private set; }
    public IReadOnlyDictionary<AllowanceBucket, AllowanceSnapshot> Snapshots => snapshots;
    public bool SessionEndedOutOfUsage { get; private set; }

    readonly Dictionary<AllowanceBucket, AllowanceSnapshot> snapshots = new();
    readonly HashSet<AllowanceBucket> promptedBuckets = new();
    readonly Dictionary<AllowanceBucket, HashSet<int>> notifiedThresholds = new();

    public ProviderLimitState? Ingest(ProviderLimitMetadata metadata, string currentDraft, bool isListening,
        CreditState creditState = CreditState.Unknown)
    {
        LastMetadata = metadata;
        if (metadata.IsQuotaExhaustedCode || metadata.StatusCode == 402)
        {
            var bucket = metadata.HighestReportedUsage?.Bucket ?? AllowanceBucket.Requests;
            return Record(new AllowanceSnapshot(bucket, 100, CreditState.Exhausted, provenance: metadata.Provenance),
                currentDraft, isListening);
        }
        if (metadata.HighestReportedUsage is not { } reported)
        {
            Changed?.Invoke();
            return null;
        }
        return Record(new AllowanceSnapshot(reported.Bucket, reported.Percent, creditState, provenance: metadata.Provenance),
            currentDraft, isListening);
    }

    public ProviderLimitState? Record(AllowanceSnapshot snapshot, string currentDraft, bool isListening)
    {
        var state = Apply(snapshot, currentDraft, isListening);
        Changed?.Invoke();
        return state;
    }

    ProviderLimitState? Apply(AllowanceSnapshot snapshot, string currentDraft, bool isListening)
    {
        snapshots[snapshot.Bucket] = snapshot;
        int percent = snapshot.UsagePercent;
        var bucket = snapshot.Bucket;

        // At 100% the outcome depends on whether credits can cover further use.
        if (percent >= 100)
        {
            switch (snapshot.CreditState)
            {
                case CreditState.None:
                case CreditState.Exhausted:
                {
                    SessionEndedOutOfUsage = true;
                    ActivePause = null;
                    string message = $"Out of usage for {bucket.RawValue}. Retry after reset or add credits.";
                    ActiveNotice = new UsageNotice(bucket, 100, message, NoticeFadeSeconds, true);
                    return new ProviderLimitState(ProviderLimitState.StateKind.QuotaExhausted, bucket, 100,
                        snapshot.CreditState, null, message, LastMetadata, false);
                }
                case CreditState.Available:
                case CreditState.UsingCredits:
                {
                    string warningMessage = $"Limit reached for {bucket.RawValue} · Using credits.";
                    ActiveNotice = new UsageNotice(bucket, 100, warningMessage, NoticeFadeSeconds, true);
                    // With credits, a jump straight to 100% still prompts once if 50% never did.
                    if (promptedBuckets.Add(bucket))
                    {
                        var pause = new PausedWorkState(bucket, 100, CreditState.UsingCredits, currentDraft, isListening,
                            $"{warningMessage} Choose Continue or press Enter to keep working, or Ctrl+D for voice.");
                        ActivePause = pause;
                        return new ProviderLimitState(ProviderLimitState.StateKind.ThresholdPaused, bucket, 100,
                            CreditState.UsingCredits, null, pause.Message, LastMetadata, true);
                    }
                    return new ProviderLimitState(ProviderLimitState.StateKind.UsingCreditsWarning, bucket, 100,
                        CreditState.UsingCredits, null, warningMessage, LastMetadata, true);
                }
                default:
                {
                    string message = $"{bucket.RawValue} reached 100%. Wait for reset or check provider credits.";
                    ActiveNotice = new UsageNotice(bucket, 100, message, NoticeFadeSeconds, true);
                    return new ProviderLimitState(ProviderLimitState.StateKind.QuotaExhausted, bucket, 100,
                        CreditState.Unknown, null, message, LastMetadata, false);
                }
            }
        }

        // The first report at or above 50% pauses work and listening once per bucket until it resets.
        if (percent >= 50 && promptedBuckets.Add(bucket))
        {
            string message = $"{bucket.RawValue} reached {percent}%. Work and listening paused. " +
                "Press Continue or Enter to resume with your draft, or Ctrl+D for voice.";
            ActivePause = new PausedWorkState(bucket, percent, snapshot.CreditState, currentDraft, isListening, message);
            return new ProviderLimitState(ProviderLimitState.StateKind.ThresholdPaused, bucket, percent,
                snapshot.CreditState, null, message, LastMetadata, true);
        }

        // Step notices: 10, 20, 30 and 40% before the pause, 60, 70, 80 and 90% after continuing.
        int[] applicable = promptedBuckets.Contains(bucket) ? PostPauseThresholds : PrePauseThresholds;
        int highestHit = applicable.LastOrDefault(threshold => percent >= threshold);
        if (highestHit != 0)
        {
            if (!notifiedThresholds.TryGetValue(bucket, out var seen)) notifiedThresholds[bucket] = seen = new();
            if (seen.Add(highestHit))
                ActiveNotice = new UsageNotice(bucket, highestHit, $"{bucket.RawValue} at {highestHit}%.",
                    NoticeFadeSeconds, false);
        }
        return null;
    }

    public UsageRecoveryOutcome Recover(UsageRecoveryAction via)
    {
        if (SessionEndedOutOfUsage)
            return new UsageRecoveryOutcome.BlockedOutOfUsage("Out of usage. Retry after allowance resets or add credits.");
        if (ActivePause is not { } pause) return new UsageRecoveryOutcome.NotPaused();
        ActivePause = null;
        Changed?.Invoke();
        return new UsageRecoveryOutcome.Resumed(pause.PreservedDraft, via == UsageRecoveryAction.ResumeVoice);
    }

    public void RecordReset(AllowanceBucket bucket)
    {
        promptedBuckets.Remove(bucket);
        notifiedThresholds[bucket] = new();
        if (ActivePause?.Bucket == bucket) ActivePause = null;
        snapshots.TryGetValue(bucket, out var previous);
        if (previous?.UsagePercent == 100) SessionEndedOutOfUsage = false;
        snapshots[bucket] = new AllowanceSnapshot(bucket, 0, previous?.CreditState ?? CreditState.Unknown, null,
            ProviderMetadataProvenance.UsageEndpoint);
        Changed?.Invoke();
    }

    public void ClearNotice()
    {
        ActiveNotice = null;
        Changed?.Invoke();
    }
}
