namespace DoomsMagic;

enum DisplayDirection { Left, Right, Above, Below }

abstract record DisplayTargetPreference
{
    public sealed record AnySecondary : DisplayTargetPreference;
    public sealed record External : DisplayTargetPreference;
    public sealed record Direction(DisplayDirection Side) : DisplayTargetPreference;
    public sealed record Primary : DisplayTargetPreference;
}

/// One display as a place to work: the Mac sources call this Desktop. On Windows the
/// bounds and the frame are the same rectangle, in pixels of the virtual screen, where
/// displays left of or above the main one have negative origins.
readonly record struct DesktopDisplay(uint Id, CGRect Bounds, CGRect Frame)
{
    public DesktopDisplay(uint id, CGRect bounds) : this(id, bounds, bounds) { }
    public DesktopDisplay(DisplayDescriptor descriptor) : this(descriptor.Id, descriptor.Bounds, descriptor.Frame) { }
}

sealed record DisplayDescriptor
{
    public uint Id { get; }
    public CGRect Bounds { get; }
    public CGRect Frame { get; }
    public CGRect VisibleFrame { get; }
    public bool IsMain { get; }
    public bool IsBuiltin { get; }
    public bool IsMirrored { get; }
    public uint? MirrorMasterID { get; }
    public bool IsOnline { get; }
    public string Name { get; }
    /// Pixels per unit of interface size on this display: 1 at 96 DPI, 1.5 at 144 DPI.
    public double Scale { get; }

    public DisplayDescriptor(
        uint id,
        CGRect bounds,
        CGRect frame,
        CGRect? visibleFrame = null,
        bool isMain = false,
        bool isBuiltin = false,
        bool isMirrored = false,
        uint? mirrorMasterID = null,
        bool isOnline = true,
        string name = "Display",
        double scale = 1)
    {
        Id = id;
        Bounds = bounds;
        Frame = frame;
        VisibleFrame = visibleFrame ?? frame;
        IsMain = isMain;
        IsBuiltin = isBuiltin;
        IsMirrored = isMirrored;
        MirrorMasterID = mirrorMasterID;
        IsOnline = isOnline;
        Name = name;
        Scale = scale;
    }

    public DesktopDisplay Desktop => new(this);

    public bool Mirrors(DisplayDescriptor other)
    {
        if (Id == other.Id) return false;
        if (MirrorMasterID == other.Id || other.MirrorMasterID == Id) return true;
        if (IsMirrored && other.IsMirrored && Frame == other.Frame) return true;
        if (IsMirrored && Bounds == other.Bounds) return true;
        return false;
    }
}

abstract record DisplayTopologyState
{
    public sealed record Empty : DisplayTopologyState;
    public sealed record SingleDisplay(DisplayDescriptor Primary) : DisplayTopologyState;
    // Lists compare by their items, so two readings of the same displays are equal.
    public sealed record Mirrored(DisplayDescriptor Primary, IReadOnlyList<DisplayDescriptor> Displays) : DisplayTopologyState
    {
        public bool Equals(Mirrored? other) => other != null && Primary == other.Primary && Displays.SequenceEqual(other.Displays);
        public override int GetHashCode() => HashCode.Combine(Primary, Displays.Count);
    }
    public sealed record Extended(DisplayDescriptor Primary, IReadOnlyList<DisplayDescriptor> Secondaries) : DisplayTopologyState
    {
        public bool Equals(Extended? other) => other != null && Primary == other.Primary && Secondaries.SequenceEqual(other.Secondaries);
        public override int GetHashCode() => HashCode.Combine(Primary, Secondaries.Count);
    }
    public sealed record HostDisconnected(uint HostID, IReadOnlyList<DisplayDescriptor> Available) : DisplayTopologyState
    {
        public bool Equals(HostDisconnected? other) => other != null && HostID == other.HostID && Available.SequenceEqual(other.Available);
        public override int GetHashCode() => HashCode.Combine(HostID, Available.Count);
    }
}

abstract record DisplayTopologyValidation
{
    public sealed record Valid(DisplayDescriptor Descriptor) : DisplayTopologyValidation;
    public sealed record Empty : DisplayTopologyValidation;
    public sealed record HostMissing(uint HostID) : DisplayTopologyValidation;
    public sealed record SingleDisplayOnly : DisplayTopologyValidation;
    public sealed record Disconnected(uint ExpectedID) : DisplayTopologyValidation;
    public sealed record Mirrored(uint DisplayID, uint? MirrorMasterID) : DisplayTopologyValidation;
    public sealed record OverlapsPrimary(uint DisplayID) : DisplayTopologyValidation;
    public sealed record GeometryChanged(CGRect ExpectedBounds, CGRect ActualBounds, CGRect ExpectedFrame, CGRect ActualFrame)
        : DisplayTopologyValidation;

    public bool IsValid => this is Valid;

    public UserIssue? Issue => this switch
    {
        Valid => null,
        Empty => new UserIssue("No active displays are available."),
        HostMissing => new UserIssue("The primary display changed. Try again."),
        SingleDisplayOnly => new UserIssue("Connect a second display in extended desktop mode."),
        Disconnected => new UserIssue("The second display disconnected. Reconnect it or continue on the main screen."),
        Mirrored => new UserIssue("Displays are mirrored. Turn off mirroring and use extended desktop mode."),
        OverlapsPrimary => new UserIssue("The second display overlaps the main display. Arrange displays in extended desktop mode."),
        _ => new UserIssue("The second display changed. Try again.")
    };
}

enum DisplayFallbackReason { SingleDisplay, Mirrored, Disconnected, OverlapsPrimary }

abstract record DisplayResolution(DesktopDisplay Display)
{
    public sealed record Secondary(DesktopDisplay Display, DisplayDescriptor Descriptor) : DisplayResolution(Display);
    public sealed record FallbackToPrimary(DesktopDisplay Display, DisplayFallbackReason Reason) : DisplayResolution(Display);

    public bool IsFallback => this is FallbackToPrimary;
}

sealed class DisplayTopology : IEquatable<DisplayTopology>
{
    /// Reads the monitors that are attached right now. The Windows half installs it.
    public static Func<DisplayTopology>? System { get; set; }

    /// Starts listening for display changes the first time someone asks. The Windows half installs it.
    public static Action? StartWatching { get; set; }

    static Action? screenParametersChanged;
    /// Raised on the interface thread after Windows reports a display change.
    public static event Action? ScreenParametersChanged
    {
        add { screenParametersChanged += value; StartWatching?.Invoke(); }
        remove { screenParametersChanged -= value; }
    }
    public static void NotifyScreenParametersChanged() => screenParametersChanged?.Invoke();

    public IReadOnlyList<DisplayDescriptor> Displays { get; }

    public DisplayTopology(IEnumerable<DisplayDescriptor> displays) => Displays = displays.ToArray();

    public static DisplayTopology Current() => System?.Invoke() ?? new DisplayTopology(Array.Empty<DisplayDescriptor>());

    public IReadOnlyList<DisplayDescriptor> OnlineDisplays => Displays.Where(d => d.IsOnline).ToArray();

    public DisplayDescriptor? Descriptor(uint id) => OnlineDisplays.FirstOrDefault(d => d.Id == id);

    public DisplayTopologyState Classify(DesktopDisplay host)
    {
        var active = OnlineDisplays;
        if (active.Count == 0) return new DisplayTopologyState.Empty();
        var primary = active.FirstOrDefault(d => d.Id == host.Id);
        if (primary == null) return new DisplayTopologyState.HostDisconnected(host.Id, active);
        var others = active.Where(d => d.Id != primary.Id).ToArray();
        if (others.Length == 0)
        {
            // Windows shows a duplicated desktop as one monitor that drives several outputs.
            if (primary.IsMirrored) return new DisplayTopologyState.Mirrored(primary, Array.Empty<DisplayDescriptor>());
            return new DisplayTopologyState.SingleDisplay(primary);
        }
        var extended = others.Where(d => !d.Mirrors(primary) && !d.Frame.Intersects(primary.Frame)).ToArray();
        if (extended.Length > 0) return new DisplayTopologyState.Extended(primary, extended);
        var mirrored = others.Where(d => d.Mirrors(primary) || d.IsMirrored || primary.IsMirrored).ToArray();
        if (mirrored.Length > 0) return new DisplayTopologyState.Mirrored(primary, mirrored);
        return new DisplayTopologyState.Mirrored(primary, others);
    }

    public DisplayTopologyValidation ValidateSecondary(DesktopDisplay target, DesktopDisplay? against = null)
    {
        var active = OnlineDisplays;
        if (active.Count == 0) return new DisplayTopologyValidation.Empty();
        DisplayDescriptor? primary;
        if (against is { } host)
        {
            primary = active.FirstOrDefault(d => d.Id == host.Id);
            if (primary == null) return new DisplayTopologyValidation.HostMissing(host.Id);
        }
        else primary = active.FirstOrDefault(d => d.IsMain && d.Id != target.Id);

        var candidate = active.FirstOrDefault(d => d.Id == target.Id);
        if (candidate == null) return new DisplayTopologyValidation.Disconnected(target.Id);

        if (primary != null)
        {
            if (candidate.Mirrors(primary) || (candidate.IsMirrored && candidate.Frame == primary.Frame))
                return new DisplayTopologyValidation.Mirrored(candidate.Id, candidate.MirrorMasterID ?? primary.Id);
            if (candidate.Frame.Intersects(primary.Frame))
                return new DisplayTopologyValidation.OverlapsPrimary(candidate.Id);
        }
        else if (candidate.IsMirrored && active.Count == 1)
            return new DisplayTopologyValidation.Mirrored(candidate.Id, candidate.MirrorMasterID);

        if (candidate.Frame != target.Frame || candidate.Bounds != target.Bounds)
            return new DisplayTopologyValidation.GeometryChanged(target.Bounds, candidate.Bounds, target.Frame, candidate.Frame);
        return new DisplayTopologyValidation.Valid(candidate);
    }

    public DisplayResolution ResolveSecondary(
        DesktopDisplay than,
        DisplayTargetPreference? preference = null,
        bool allowSingleDisplayFallback = false)
    {
        switch (Classify(than))
        {
            case DisplayTopologyState.Empty:
                throw new DisplayTopologyValidation.Empty().Issue!;
            case DisplayTopologyState.HostDisconnected missing:
                throw new DisplayTopologyValidation.HostMissing(missing.HostID).Issue!;
            case DisplayTopologyState.SingleDisplay:
                if (allowSingleDisplayFallback)
                    return new DisplayResolution.FallbackToPrimary(than, DisplayFallbackReason.SingleDisplay);
                throw new DisplayTopologyValidation.SingleDisplayOnly().Issue!;
            case DisplayTopologyState.Mirrored mirrored:
                if (allowSingleDisplayFallback)
                    return new DisplayResolution.FallbackToPrimary(than, DisplayFallbackReason.Mirrored);
                uint targetID = mirrored.Displays.FirstOrDefault()?.Id ?? mirrored.Primary.Id;
                throw new DisplayTopologyValidation.Mirrored(targetID, mirrored.Primary.Id).Issue!;
            case DisplayTopologyState.Extended extended:
                var chosen = PickSecondary(extended.Secondaries, extended.Primary, preference ?? new DisplayTargetPreference.AnySecondary());
                return new DisplayResolution.Secondary(chosen.Desktop, chosen);
            default:
                throw new DisplayTopologyValidation.Empty().Issue!;
        }
    }

    static DisplayDescriptor PickSecondary(
        IReadOnlyList<DisplayDescriptor> secondaries, DisplayDescriptor primary, DisplayTargetPreference preference)
    {
        var sorted = secondaries.OrderBy(d => d.IsBuiltin).ThenBy(d => d.Frame.MinX).ThenBy(d => d.Id).ToArray();
        switch (preference)
        {
            case DisplayTargetPreference.External:
                return sorted.FirstOrDefault(d => !d.IsBuiltin) ?? sorted[0];
            case DisplayTargetPreference.Direction direction:
                // Windows measures down from the top, so a display above has the smaller middle.
                return sorted.FirstOrDefault(candidate => direction.Side switch
                {
                    DisplayDirection.Left => candidate.Frame.MidX < primary.Frame.MidX,
                    DisplayDirection.Right => candidate.Frame.MidX > primary.Frame.MidX,
                    DisplayDirection.Above => candidate.Frame.MidY < primary.Frame.MidY,
                    _ => candidate.Frame.MidY > primary.Frame.MidY
                }) ?? sorted[0];
            default:
                return sorted[0];
        }
    }

    public bool Equals(DisplayTopology? other) => other != null && Displays.SequenceEqual(other.Displays);
    public override bool Equals(object? other) => Equals(other as DisplayTopology);
    public override int GetHashCode() => Displays.Aggregate(Displays.Count, (hash, d) => HashCode.Combine(hash, d));
}

interface DisplayTopologyProviding
{
    DisplayTopology CurrentTopology();
}

readonly struct SystemDisplayTopologyProvider : DisplayTopologyProviding
{
    public DisplayTopology CurrentTopology() => DisplayTopology.Current();
}

/// The app in front. On Windows the bundle identifier is the process name.
readonly record struct PrimaryFocusSnapshot(int? Pid, string? BundleIdentifier, string? LocalizedName);

readonly record struct PrimaryFocusCheck(PrimaryFocusSnapshot Before, PrimaryFocusSnapshot After, int SelfPID)
{
    public bool Preserved
    {
        get
        {
            if (After.Pid == SelfPID && Before.Pid != SelfPID) return false;
            if (Before.Pid is { } before && After.Pid is { } after) return before == after;
            return After.Pid != SelfPID;
        }
    }
}

interface PrimaryFocusProbing
{
    PrimaryFocusSnapshot FrontmostApp();
}

readonly struct SystemPrimaryFocusProbe : PrimaryFocusProbing
{
    /// Reads the foreground window's process. The Windows half installs it.
    public static Func<PrimaryFocusSnapshot>? Live { get; set; }
    public PrimaryFocusSnapshot FrontmostApp() => Live?.Invoke() ?? default;
}

readonly record struct DisplayHandoffResult(
    uint FromDisplayID, uint ToDisplayID, string? PreservedTitle, bool FocusPreserved, DateTimeOffset Timestamp);

abstract record SideDeskTopologyEvent
{
    public sealed record Unchanged(DisplayDescriptor Descriptor) : SideDeskTopologyEvent;
    public sealed record Repositioned(DisplayDescriptor Descriptor) : SideDeskTopologyEvent;
    public sealed record Disconnected(uint ExpectedID, DesktopDisplay? FallbackDisplay, bool PreservedContent) : SideDeskTopologyEvent;
    public sealed record BecameMirrored(uint DisplayID, bool PreservedContent) : SideDeskTopologyEvent;
    public sealed record Invalid(DisplayTopologyValidation Validation, bool PreservedContent) : SideDeskTopologyEvent;
}
