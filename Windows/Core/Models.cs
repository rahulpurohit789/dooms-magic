using System.Text.Json.Serialization;

namespace DoomsMagic;

/// What discovery last learned about a saved profile, kept with it across restarts.
record ProfileDiscoverySnapshot
{
    public CatalogDiscoveryStatus Status { get; init; }
    public ModelCapabilities? Capabilities { get; init; }
    public CapabilityProvenance Provenance { get; init; } = CapabilityProvenance.Unknown;
    public ModelPace Pace { get; init; } = ModelPace.Unavailable;
    public ProbeResult? LastProbe { get; init; }
    public IReadOnlyList<string> Gaps { get; init; } = Array.Empty<string>();
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;

    [JsonConstructor]
    public ProfileDiscoverySnapshot() { }

    public ProfileDiscoverySnapshot(CatalogDiscoveryStatus status, ModelCapabilities? capabilities = null,
        CapabilityProvenance provenance = CapabilityProvenance.Unknown, ModelPace pace = ModelPace.Unavailable,
        ProbeResult? lastProbe = null, IReadOnlyList<string>? gaps = null, DateTimeOffset? updatedAt = null)
    {
        Status = status;
        Capabilities = capabilities;
        Provenance = provenance;
        Pace = pace;
        LastProbe = lastProbe;
        Gaps = gaps ?? Array.Empty<string>();
        UpdatedAt = updatedAt ?? DateTimeOffset.UtcNow;
    }

    public virtual bool Equals(ProfileDiscoverySnapshot? other) =>
        other != null && Status == other.Status && Equals(Capabilities, other.Capabilities) &&
        Provenance == other.Provenance && Pace == other.Pace && Equals(LastProbe, other.LastProbe) &&
        Gaps.SequenceEqual(other.Gaps) && UpdatedAt == other.UpdatedAt;

    public override int GetHashCode() => HashCode.Combine(Status, Capabilities, Provenance, Pace, LastProbe, Gaps.Count, UpdatedAt);
}
