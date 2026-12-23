using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace DoomsMagic;

record Profile : IJsonOnDeserializing
{
    public const string Demo="Offline preview", Chat="OpenAI compatible", Anthropic="Anthropic", Gemini="Gemini",
        Tools="Windows tools · Chat Completions", Custom="Custom JSON";
    /// Every provider kind, in the order the Mac lists them.
    public static readonly string[] Kinds = {Demo,Chat,Tools,Anthropic,Gemini,Custom};
    public static readonly Dictionary<string,string> Endpoints = new()
    {
        [Chat]="https://api.openai.com/v1/chat/completions",
        [Anthropic]="https://api.anthropic.com/v1/messages",
        [Gemini]="https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent",
        [Tools]="http://127.0.0.1:8080/v1/chat/completions",
        // The Mac's localhost:8080, written as the IPv4 loopback because Windows may try ::1 first for localhost.
        [Custom]="http://127.0.0.1:8080/step"
    };
    /// The starting endpoint for a provider kind. Offline preview has none.
    public static string DefaultEndpoint(string kind) => Endpoints.TryGetValue(kind,out var endpoint) ? endpoint : "";
    public static readonly Profile Offline = new(){Name="Offline preview",Kind=Demo,Endpoint=""};
    /// The name a provider kind is shown with, as on the Mac. The stored kind never changes, because saved keys
    /// in Credential Manager are named after it.
    public static string DisplayName(string kind) => kind == Anthropic ? "Anthropic Messages" : kind;
    public static Profile Local => new(){Kind=Tools,Endpoint=Endpoints[Tools],Model="local"};
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name {get;init;} = "";
    public string Kind {get;init;} = Chat;
    public string Endpoint {get;init;} = Endpoints[Chat];
    public string Model {get;init;} = "";
    public string Header {get;init;} = "Authorization";
    public bool Bearer {get;init;} = true;
    public bool Control {get;init;}
    public string Template {get;init;} = """{"model":"$model","prompt":"$prompt","image":"$jpeg"}""";
    public string Path {get;init;} = "";

    // Profiles saved before this option used screen context whenever Windows allowed it.
    bool? screenContext = false;
    public bool? ScreenContext { get => screenContext; init => screenContext = value; }
    [JsonIgnore] public bool UsesScreen => ScreenContext ?? true;
    void IJsonOnDeserializing.OnDeserializing() => screenContext = null;

    // The key normally belongs to the profile itself. A scope lets profiles share one saved key.
    public Guid? KeyScope {get;init;}
    public ProfileDiscoverySnapshot? Discovery {get;init;}

    // The names the Mac settings use for the same values.
    [JsonIgnore] public bool AllowActions { get => Control; init => Control = value; }
    [JsonIgnore] public string AuthHeader { get => Header; init => Header = value; }
    [JsonIgnore] public string ResponsePath { get => Path; init => Path = value; }

    [JsonIgnore] public string Title => Name != "" ? Name : Model == "" ? Kind : Model;

    static Uri Checked(string source)
    {
        if (!Uri.TryCreate(source,UriKind.Absolute,out var url) || url.Host == "" || url.UserInfo != "" || url.Fragment != ""
            || (url.Scheme != "https" && !(url.Scheme == "http" && url.IsLoopback)))
            throw new UserIssue("Use an HTTPS endpoint or HTTP on localhost.");
        return url;
    }

    /// The endpoint with a stand-in model when none is entered yet, for checks that run before a model is chosen.
    public Uri ValidatedEndpointURL(string modelPlaceholder = "model") =>
        Checked(Endpoint.Trim().Replace("{model}",Uri.EscapeDataString(Model == "" ? modelPlaceholder : Model)));

    [JsonIgnore] public Uri Url
    {
        get
        {
            var url = Checked(Endpoint.Replace("{model}",Uri.EscapeDataString(Model)));
            if (Model == "" && Kind != Custom) throw new UserIssue("Enter a model ID.");
            return url;
        }
    }
    [JsonIgnore] public string Account => (KeyScope ?? Id)+"/"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Kind+" "+Url.AbsoluteUri)));

    public Profile Apply(ModelRecommendation recommendation, ModelCatalog? from = null)
    {
        var candidate = from?.Candidate(recommendation.ModelID);
        return recommendation.Applied(this) with
        {
            Discovery = new ProfileDiscoverySnapshot(
                status: from?.Status ?? CatalogDiscoveryStatus.Listed,
                capabilities: candidate?.Capabilities,
                provenance: recommendation.Provenance,
                pace: candidate?.Capabilities.Pace.Recommended ?? ModelPace.Unavailable,
                lastProbe: from?.Probe ?? Discovery?.LastProbe,
                gaps: recommendation.Gaps,
                updatedAt: from?.FetchedAt ?? DateTimeOffset.UtcNow)
        };
    }

    public Profile Apply(ModelCandidate candidate, ModelCatalog? from = null)
    {
        bool vision = candidate.Provider != Tools && candidate.Capabilities.Vision.IsSupported;
        return this with
        {
            Kind = candidate.Provider,
            Model = candidate.Id,
            ScreenContext = vision,
            Control = vision && candidate.Capabilities.DesktopActions.IsSupported,
            Discovery = new ProfileDiscoverySnapshot(
                status: from?.Status ?? CatalogDiscoveryStatus.Listed,
                capabilities: candidate.Capabilities,
                provenance: candidate.Provenance,
                pace: candidate.Capabilities.Pace.Recommended,
                lastProbe: from?.Probe ?? Discovery?.LastProbe,
                gaps: candidate.Notes,
                updatedAt: from?.FetchedAt ?? DateTimeOffset.UtcNow)
        };
    }

    public Profile RecordProbe(ProbeResult result)
    {
        var current = Discovery ?? new ProfileDiscoverySnapshot(
            status: CatalogDiscoveryStatus.NoListingAPI,
            provenance: result.Provenance,
            lastProbe: result,
            gaps: result.IsUsable ? Array.Empty<string>() : new[]{result.Message});
        return this with
        {
            Discovery = current with
            {
                LastProbe = result,
                Provenance = result.IsUsable ? CapabilityProvenance.VerifiedProbe : current.Provenance,
                UpdatedAt = DateTimeOffset.UtcNow
            }
        };
    }
}

class Preferences
{
    static string FilePath => System.IO.Path.Combine(AppPaths.Data,"profiles.json");
    public List<Profile> Profiles {get;set;} = new();
    public Guid? Selected {get;set;}
    public SpeechSettings Voice {get;set;} = new();
    [JsonIgnore] public Profile? Active => Profiles.Find(p=>p.Id == Selected);
    public Profile? Find(Guid id) => Profiles.Find(p=>p.Id == id);

    public static Preferences Load() => Load(FilePath);
    public static Preferences Load(string file)
    {
        if (!File.Exists(file)) return new();
        try { return Json.Decode<Preferences>(File.ReadAllText(file)) ?? new(); }
        catch (JsonException) { return new(); }
    }

    public void Save() => Save(FilePath);
    public void Save(string file)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
        File.WriteAllText(file+".tmp",Json.Encode(this));
        File.Move(file+".tmp",file,true);
    }

    public void Select(Profile p) { Selected = p == Profile.Offline ? null : p.Id; Save(); }

    /// Makes a profile the active one, adding it or replacing its saved copy. Nothing selects offline.
    public void Use(Profile? profile)
    {
        Selected = profile?.Id;
        if (profile == null) return;
        int index = Profiles.FindIndex(p=>p.Id == profile.Id);
        if (index >= 0) Profiles[index] = profile;
        else Profiles.Add(profile);
    }

    public void Update(Profile profile)
    {
        int index = Profiles.FindIndex(p=>p.Id == profile.Id);
        if (index >= 0) Profiles[index] = profile;
    }

    public void Remove(Profile profile)
    {
        Profiles.RemoveAll(p=>p.Id == profile.Id);
        if (Selected == profile.Id) Selected = null;
    }
}
