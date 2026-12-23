using System.Net.Http.Headers;
using System.Text.Json.Serialization;

namespace DoomsMagic;

/// The ElevenLabs client, the Windows name of ElevenLabs on the Mac.
sealed partial class Voice : SpeechSynthesizing
{
    public const string Account = SpeechSettings.Account;

    /// One voice of the ElevenLabs account.
    public sealed record Choice(
        [property: JsonPropertyName("voice_id")] string VoiceId,
        [property: JsonPropertyName("name")] string Name)
    {
        [JsonIgnore] public string Id => VoiceId;
    }

    sealed record Page(
        [property: JsonPropertyName("voices")] List<Choice>? Voices,
        [property: JsonPropertyName("next_page_token")] string? NextPageToken);

    sealed class TransportError : Exception
    {
        public readonly UserIssue Issue;
        public readonly bool Retryable;
        public TransportError(string message, bool retryable) : base(message)
        {
            Issue = new UserIssue(message);
            Retryable = retryable;
        }
    }

    // Redirects are never followed, so the key only ever reaches ElevenLabs.
    static readonly HttpClient Network = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(90), MaxResponseContentBufferSize = 64 * 1024 * 1024 };

    readonly string key;
    readonly HttpClient session;

    public Voice(string key, HttpClient? session = null)
    {
        if (string.IsNullOrEmpty(key) || !key.All(c => char.IsAscii(c) && !char.IsWhiteSpace(c) && !char.IsControl(c)))
            throw new UserIssue("Enter your ElevenLabs API key in Voice settings.");
        this.key = key;
        this.session = session ?? Network;
    }

    /// A client without a key of its own, for callers that pass the key with each request.
    public Voice(HttpClient? http = null)
    {
        key = "";
        session = http ?? Network;
    }

    public HttpRequestMessage SpeechRequest(string text, SpeechSettings settings)
    {
        string trimmed = (text ?? "").Trim();
        if (trimmed.Length == 0) throw new UserIssue("There is no text selected to speak.");
        var normalized = settings.Normalized();
        string id = normalized.VoiceID;
        if (!normalized.HasValidVoiceID) throw new UserIssue("Enter an ElevenLabs voice ID.");
        string model = normalized.Model;
        if (model.Length == 0 || !model.All(c => char.IsAscii(c) && !char.IsWhiteSpace(c) && !char.IsControl(c)))
            throw new UserIssue("Select an ElevenLabs speech model.");
        var request = new HttpRequestMessage(HttpMethod.Post,
            $"https://api.elevenlabs.io/v1/text-to-speech/{id}?output_format=mp3_44100_128");
        request.Headers.Add("xi-api-key", Key());
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("audio/mpeg"));
        var body = new JsonObject { ["text"] = trimmed, ["model_id"] = model };
        request.Content = new StringContent(body.ToJsonString(), new MediaTypeHeaderValue("application/json"));
        return request;
    }

    public async Task<IReadOnlyList<Choice>> Voices(CancellationToken token = default)
    {
        const string url = "https://api.elevenlabs.io/v2/voices?page_size=100";
        var voices = new List<Choice>();
        var tokens = new HashSet<string>();
        string? next = null;
        while (true)
        {
            string page = next == null ? url : url + "&next_page_token=" + Uri.EscapeDataString(next);
            byte[] data = await Fetch(() =>
            {
                var request = new HttpRequestMessage(HttpMethod.Get, page);
                request.Headers.Add("xi-api-key", Key());
                return request;
            }, 20, 0, TimeSpan.Zero, token);
            var result = Json.Decode<Page>(Encoding.UTF8.GetString(data));
            if (result?.Voices == null || result.Voices.Any(v => v?.VoiceId == null || v.Name == null))
                throw new JsonException("The voice list is missing its voices.");
            voices.AddRange(result.Voices);
            if (result.NextPageToken is not { Length: > 0 } more || !tokens.Add(more)) break;
            next = more;
        }
        return voices.OrderBy(v => v.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public Task<byte[]> Audio(string text, SpeechSettings settings, CancellationToken token = default) =>
        Audio(text, settings, 0, TimeSpan.FromMilliseconds(250), token);

    public Task<byte[]> Audio(string text, SpeechSettings settings, int retries, TimeSpan? retryDelay = null,
        CancellationToken token = default)
    {
        // Validate once before the first attempt, so a bad voice or model never reaches the network.
        SpeechRequest(text, settings).Dispose();
        return Fetch(() => SpeechRequest(text, settings), 30, Math.Max(0, retries),
            retryDelay ?? TimeSpan.FromMilliseconds(250), token);
    }

    // The members below keep the settings window and the base checks working with a key per call.

    public static void Validate(string key, SpeechSettings settings) =>
        new Voice(key).SpeechRequest("Test", settings).Dispose();

    public async Task<string[]> Voices(string key) =>
        (await new Voice(key, session).Voices()).Select(v => $"{v.Id}   {v.Name}").ToArray();

    public Task<byte[]> Audio(string text, SpeechSettings settings, string key, CancellationToken token) =>
        new Voice(key, session).Audio(text, settings, token);

    string Key() => key.Length > 0 ? key : throw new UserIssue("Enter your ElevenLabs API key in Voice settings.");

    async Task<byte[]> Fetch(Func<HttpRequestMessage> request, double timeout, int retries, TimeSpan retryDelay,
        CancellationToken token)
    {
        int attempt = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                return await FetchOnce(request, timeout, token);
            }
            catch (TransportError error) when (error.Retryable && attempt < retries)
            {
                attempt++;
                if (retryDelay > TimeSpan.Zero) await Task.Delay(retryDelay, token);
            }
            catch (TransportError error)
            {
                throw error.Issue;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error) when (attempt < retries && IsTransient(error))
            {
                attempt++;
                if (retryDelay > TimeSpan.Zero) await Task.Delay(retryDelay, token);
            }
        }
    }

    async Task<byte[]> FetchOnce(Func<HttpRequestMessage> make, double timeout, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(timeout));
        int status;
        byte[] data;
        try
        {
            using var request = make();
            using var response = await session.SendAsync(request, HttpCompletionOption.ResponseContentRead, limit.Token);
            status = (int)response.StatusCode;
            data = await response.Content.ReadAsByteArrayAsync(limit.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("The request timed out.");
        }
        token.ThrowIfCancellationRequested();
        switch (status)
        {
            case 200:
                if (data.Length == 0) throw new TransportError("ElevenLabs returned empty audio.", true);
                return data;
            case 401 or 403:
                throw new TransportError("Check the ElevenLabs key, permissions and available credits.", false);
            case 404 or 422:
                throw new TransportError("Check the ElevenLabs voice ID and speech model.", false);
            case 429:
                throw new TransportError("ElevenLabs rate limit reached. Try again shortly.", true);
            case >= 500 and <= 599:
                throw new TransportError("ElevenLabs is temporarily unavailable. Try again shortly.", true);
            default:
                throw new TransportError("ElevenLabs couldn’t complete the request.", false);
        }
    }

    static bool IsTransient(Exception error) => error is TimeoutException or HttpRequestException or IOException;
}
