using System.Text.Json.Serialization;

namespace DoomsMagic;

enum SpeechSelectionMode
{
    AllReplies,
    SelectedOnly
}

static class SpeechSelectionModes
{
    public static readonly SpeechSelectionMode[] AllCases = { SpeechSelectionMode.AllReplies, SpeechSelectionMode.SelectedOnly };

    public static string Title(SpeechSelectionMode mode) => mode switch
    {
        SpeechSelectionMode.SelectedOnly => "Selected content only",
        _ => "All final replies"
    };
}

/// The Windows name of VoiceSettings on the Mac.
record SpeechSettings
{
    public const string Account = "ElevenLabs";
    public const string StorageKey = "spokenReplies";

    public bool Enabled { get; set; }
    public string VoiceID { get; set; } = "JBFqnCBsd6RMkjVDRZzb";
    public string Model { get; set; } = "eleven_flash_v2_5";
    public SpeechSelectionMode Mode { get; set; } = SpeechSelectionMode.AllReplies;
    public string VoiceName { get; set; } = "";
    public bool FallbackToLocalSpeech { get; set; }

    /// The name the settings window has always used for the voice ID.
    [JsonIgnore]
    public string Id { get => VoiceID; set => VoiceID = value; }

    /// Reads the voice ID from settings saved before it was called voiceID. Never written.
    [JsonPropertyName("id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StoredId { get => null; set { if (value != null) VoiceID = value; } }

    public static SpeechSettings Load(UserDefaults? from = null)
    {
        var defaults = from ?? UserDefaults.Standard;
        return defaults.Has(StorageKey) ? defaults.Object<SpeechSettings>(StorageKey) ?? new() : new();
    }

    public void Save(UserDefaults? to = null) => (to ?? UserDefaults.Standard).Set(this, StorageKey);

    [JsonIgnore]
    public bool HasValidVoiceID
    {
        get
        {
            string id = (VoiceID ?? "").Trim();
            return id.Length is > 0 and <= 128 && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_');
        }
    }

    public SpeechSettings Normalized() => this with
    {
        VoiceID = (VoiceID ?? "").Trim(),
        Model = (Model ?? "").Trim(),
        VoiceName = (VoiceName ?? "").Trim()
    };
}

/// Turns text into audio that an AudioPlaying can play.
interface SpeechSynthesizing
{
    Task<byte[]> Audio(string text, SpeechSettings settings, CancellationToken token = default);
}

/// Plays synthesized audio and reports its level from 0 to 1 while it sounds.
interface AudioPlaying
{
    Task Play(byte[] data, Action<double> onLevel, CancellationToken token = default);
}

/// Speaks with the voice built into the system, for when ElevenLabs cannot be used.
interface LocalSpeechPlaying
{
    Task Speak(string text, Action<double> onLevel, CancellationToken token = default);
    void Stop();
}
