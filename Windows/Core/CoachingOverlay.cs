using System.Text.Json.Serialization;

namespace DoomsMagic;

readonly partial record struct ControlSnapshot(string Name, string Role, CGRect Frame);

enum AnchorStatus { Anchored, Reanchored, Stale, Detached }

partial record ControlAnchor(CGPoint Point)
{
    public CGRect? TargetRect { get; init; }
    public string? ControlName { get; init; }
    public string? ControlRole { get; init; }
    public string? Shortcut { get; init; }
    /// The app the control belongs to. On Windows this is the process name.
    public string? AppBundleID { get; init; }
    public string? WindowTitle { get; init; }
    public AnchorStatus Status { get; init; } = AnchorStatus.Anchored;

    public ControlAnchor Resolved(IReadOnlyList<ControlSnapshot> againstSnapshots, CGRect display,
        string? frontmostBundleID, bool accessGranted = true)
    {
        if (!accessGranted)
            return ControlName != null ? this with { Status = AnchorStatus.Stale } : this;
        if (AppBundleID is string expectedBundle && frontmostBundleID is string front &&
            !string.Equals(expectedBundle, front, StringComparison.OrdinalIgnoreCase))
            return this with { Status = AnchorStatus.Stale };
        if (ControlName is not { Length: > 0 } controlName || display.Width <= 0 || display.Height <= 0)
            return this;
        var matches = againstSnapshots.Where(candidate =>
            string.Equals(candidate.Name, controlName, StringComparison.OrdinalIgnoreCase) &&
            (ControlRole == null || candidate.Role == ControlRole)).ToList();
        if (matches.Count != 1) return this with { Status = AnchorStatus.Stale };
        var match = matches[0];
        static double Unit(double value) => Math.Min(1, Math.Max(0, value));
        double normX = Unit((match.Frame.MidX - display.MinX) / display.Width);
        double normY = Unit((match.Frame.MidY - display.MinY) / display.Height);
        var normRect = new CGRect(
            Unit((match.Frame.MinX - display.MinX) / display.Width),
            Unit((match.Frame.MinY - display.MinY) / display.Height),
            Unit(match.Frame.Width / display.Width),
            Unit(match.Frame.Height / display.Height));
        bool moved = Math.Abs(normX - Point.X) > 0.002 || Math.Abs(normY - Point.Y) > 0.002;
        return this with
        {
            Point = new CGPoint(normX, normY),
            TargetRect = normRect,
            Status = moved ? AnchorStatus.Reanchored : AnchorStatus.Anchored
        };
    }
}

record AnnotationShape(AnnotationShape.Geometry Shape)
{
    [JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
    [JsonDerivedType(typeof(Circle), "circle")]
    [JsonDerivedType(typeof(Ellipse), "ellipse")]
    [JsonDerivedType(typeof(Rectangle), "rectangle")]
    [JsonDerivedType(typeof(Line), "line")]
    [JsonDerivedType(typeof(Arrow), "arrow")]
    [JsonDerivedType(typeof(Polyline), "polyline")]
    [JsonDerivedType(typeof(Label), "label")]
    public abstract record Geometry
    {
        public sealed record Circle(CGPoint Center, double Radius) : Geometry;
        public sealed record Ellipse(CGRect Rect) : Geometry;
        public sealed record Rectangle(CGRect Rect, double CornerRadius) : Geometry;
        public sealed record Line(CGPoint From, CGPoint To) : Geometry;
        public sealed record Arrow(CGPoint From, CGPoint To, bool Curved) : Geometry;
        public sealed record Polyline(IReadOnlyList<CGPoint> Points, bool Closed) : Geometry
        {
            public bool Equals(Polyline? other) =>
                other != null && Closed == other.Closed && Points.SequenceEqual(other.Points);
            public override int GetHashCode() => HashCode.Combine(Points.Count, Closed);
        }
        public sealed record Label(string Text, CGPoint At, string? Language) : Geometry;
    }

    public Guid Id { get; init; } = Guid.NewGuid();
    public string Stroke { get; init; } = "white";
    public string? Fill { get; init; }
    public double LineWidth { get; init; } = 3.0;
    public int Stage { get; init; }

    [JsonIgnore] public uint StrokeRGB => ReplyStyle.Rgb(Stroke) ?? 0xffffff;
    [JsonIgnore] public uint? FillRGB => ReplyStyle.Rgb(Fill);
}

record ChecklistItem(string Title)
{
    [JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
    [JsonDerivedType(typeof(Pending), "pending")]
    [JsonDerivedType(typeof(InProgress), "inProgress")]
    [JsonDerivedType(typeof(Verified), "verified")]
    [JsonDerivedType(typeof(Failed), "failed")]
    public abstract record Status
    {
        public sealed record Pending : Status;
        public sealed record InProgress : Status;
        public sealed record Verified : Status;
        public sealed record Failed(string Reason) : Status;

        [JsonIgnore] public bool IsVerified => this is Verified;
        [JsonIgnore] public string? FailureReason => (this as Failed)?.Reason;
    }

    public Guid Id { get; init; } = Guid.NewGuid();
    public string? Detail { get; init; }
    public Status State { get; init; } = new Status.Pending();
    public string? Evidence { get; init; }
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.Now;
}

record AnchoredAnnotation
{
    public enum Kind { Callout, Checklist, Drawing }

    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid? WorkerID { get; init; }
    public Kind Type { get; init; } = Kind.Callout;
    public int? StepNumber { get; init; }
    public string? Title { get; init; }
    public string Text { get; init; } = "";
    public string? SourceLabel { get; init; }
    public string? Shortcut { get; init; }
    public string? Language { get; init; }
    public ReplyStyle Style { get; init; } = new();
    public string? ArrowColor { get; init; }
    public bool SyncArrowWithBackground { get; init; } = true;
    public ControlAnchor? Anchor { get; init; }
    public IReadOnlyList<AnnotationShape> Shapes { get; init; } = Array.Empty<AnnotationShape>();
    public IReadOnlyList<ChecklistItem> Checklist { get; init; } = Array.Empty<ChecklistItem>();
    public int? VisibleStage { get; init; }
    public Guid Reveal { get; init; } = Guid.NewGuid();
    public DateTimeOffset ZoomStart { get; init; } = DateTimeOffset.MinValue;
    public double ZoomFrom { get; init; } = 1.0;
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.Now;

    public virtual bool Equals(AnchoredAnnotation? other) =>
        other != null && Id == other.Id && WorkerID == other.WorkerID && Type == other.Type &&
        StepNumber == other.StepNumber && Title == other.Title && Text == other.Text &&
        SourceLabel == other.SourceLabel && Shortcut == other.Shortcut && Language == other.Language &&
        Style == other.Style && ArrowColor == other.ArrowColor &&
        SyncArrowWithBackground == other.SyncArrowWithBackground && Anchor == other.Anchor &&
        Shapes.SequenceEqual(other.Shapes) && Checklist.SequenceEqual(other.Checklist) &&
        VisibleStage == other.VisibleStage && Reveal == other.Reveal && ZoomStart == other.ZoomStart &&
        ZoomFrom == other.ZoomFrom && CreatedAt == other.CreatedAt;

    public override int GetHashCode() => HashCode.Combine(Id, Reveal, Text, Style);

    public double DisplaySize(DateTimeOffset now)
    {
        double t = Math.Min(1, Math.Max(0, (now - ZoomStart).TotalSeconds / 0.36));
        double eased = t * t * (3 - 2 * t);
        return ZoomFrom + (Style.Size - ZoomFrom) * eased;
    }

    public uint ResolvedArrowRGB
    {
        get
        {
            if (ReplyStyle.Rgb(ArrowColor) is uint chosen) return chosen;
            if (SyncArrowWithBackground && ReplyStyle.Rgb(Style.Background) is uint bg) return bg;
            return ReplyStyle.Rgb(Style.Color) ?? 0xffffff;
        }
    }

    public IReadOnlyList<AnnotationShape> VisibleShapes =>
        VisibleStage is int stage ? Shapes.Where(shape => shape.Stage <= stage).ToList() : Shapes;

    public int MaxStage => Shapes.Count == 0 ? 0 : Shapes.Max(shape => shape.Stage);

    public int VerifiedCount => Checklist.Count(item => item.State.IsVerified);

    public bool HasFailures => Checklist.Any(item => item.State.FailureReason != null);

    public bool IsComplete => Checklist.Count != 0 && VerifiedCount == Checklist.Count;

    public AnchoredAnnotation Styled(ReplyStyle patch, bool syncArrow = false, Func<DateTimeOffset>? now = null)
    {
        var updated = this with { Style = Style.Apply(patch) };
        if (syncArrow && SyncArrowWithBackground && patch.Background is string bg && ReplyStyle.Rgb(bg) != null)
            updated = updated with { ArrowColor = bg };
        bool colorChanged = Style.Ink != updated.Style.Ink || Style.Fill != updated.Style.Fill ||
            ResolvedArrowRGB != updated.ResolvedArrowRGB;
        if (colorChanged) updated = updated with { Reveal = Guid.NewGuid() };
        if (Style.Size != updated.Style.Size)
        {
            var start = (now ?? (() => DateTimeOffset.Now))();
            updated = updated with { ZoomStart = start, ZoomFrom = DisplaySize(start) };
        }
        return updated;
    }

    public AnchoredAnnotation AdvancingStage()
    {
        int current = VisibleStage ?? -1;
        return this with { VisibleStage = Math.Min(MaxStage, current + 1) };
    }
}

static class AnnotationLayout
{
    public const double Margin = 20;

    public static CGSize CalloutSize(AnchoredAnnotation annotation, CGSize screen)
    {
        var text = ReplyBubble.Text;
        double size = annotation.Style.Size;
        int bodyWeight = annotation.Style.Bold == true ? 700 : 500;
        double maxAllowedWidth = Math.Max(160, Math.Min(screen.Width - Margin * 2, 340 * size));
        double innerWidth = Math.Max(120, maxAllowedWidth - 28 * size);

        double contentHeight = 0, measuredWidth = 0;

        if (annotation.Title is { Length: > 0 } title)
        {
            string titleText = annotation.Shortcut is string shortcut ? $"{title} ({shortcut})" : title;
            var rect = text.Measure(titleText, 16 * size, 600, innerWidth);
            contentHeight += Math.Ceiling(rect.Height) + 6 * size;
            measuredWidth = Math.Max(measuredWidth, Math.Ceiling(rect.Width) + (annotation.StepNumber != null ? 28 * size : 0));
        }

        if (annotation.SourceLabel is { Length: > 0 } source)
        {
            var rect = text.Measure(source, 12 * size, 400, innerWidth);
            contentHeight += Math.Ceiling(rect.Height) + 4 * size;
            measuredWidth = Math.Max(measuredWidth, Math.Ceiling(rect.Width));
        }

        if (annotation.Text.Length != 0)
        {
            var rect = text.Measure(annotation.Text, 15 * size, bodyWeight, innerWidth);
            contentHeight += Math.Ceiling(rect.Height);
            measuredWidth = Math.Max(measuredWidth, Math.Ceiling(rect.Width));
        }

        foreach (var item in annotation.Checklist)
        {
            string rowText = item.Detail is string detail ? $"{item.Title} — {detail}" : item.Title;
            var rect = text.Measure(rowText, 15 * size, bodyWeight, Math.Max(80, innerWidth - 24 * size));
            contentHeight += Math.Max(22 * size, Math.Ceiling(rect.Height)) + 8 * size;
            measuredWidth = Math.Max(measuredWidth, Math.Ceiling(rect.Width) + 28 * size);
        }

        double width = Math.Min(maxAllowedWidth, Math.Max(120, measuredWidth + 28 * size));
        double height = Math.Min(Math.Max(44, screen.Height * 0.65), Math.Max(40, contentHeight + 22 * size));
        return new CGSize(width, height);
    }

    public static CGRect CalloutFrame(AnchoredAnnotation annotation, CGSize screen)
    {
        var size = CalloutSize(annotation, screen);
        if (annotation.Style.Placement is ReplyPlacement placement)
            return Clamped(Origin(placement, size, screen), size, screen);
        if (annotation.Anchor is ControlAnchor anchor)
        {
            var target = new CGPoint(anchor.Point.X * screen.Width, anchor.Point.Y * screen.Height);
            CGRect? targetBox = anchor.TargetRect is CGRect box
                ? new CGRect(box.MinX * screen.Width, box.MinY * screen.Height, box.Width * screen.Width, box.Height * screen.Height)
                : null;
            bool preferRight = target.X < screen.Width * 0.55;
            bool preferBelow = target.Y < screen.Height * 0.55;
            const double gapX = 56, gapY = 44;

            double candidateX = preferRight
                ? (targetBox?.MaxX ?? target.X) + gapX
                : (targetBox?.MinX ?? target.X) - gapX - size.Width;
            double candidateY = preferBelow
                ? (targetBox?.MinY ?? target.Y) + gapY
                : (targetBox?.MaxY ?? target.Y) - gapY - size.Height;
            return Clamped(new CGPoint(candidateX, candidateY), size, screen);
        }
        return Clamped(new CGPoint((screen.Width - size.Width) / 2, Margin + 56), size, screen);
    }

    public static (CGPoint Start, CGPoint Control, CGPoint Tip) ArrowGeometry(CGRect from, CGPoint to)
    {
        var callout = from;
        var target = to;
        double clampedX = Math.Min(callout.MaxX, Math.Max(callout.MinX, target.X));
        double clampedY = Math.Min(callout.MaxY, Math.Max(callout.MinY, target.Y));
        CGPoint start;
        if (target.X < callout.MinX) start = new CGPoint(callout.MinX, clampedY);
        else if (target.X > callout.MaxX) start = new CGPoint(callout.MaxX, clampedY);
        else if (target.Y < callout.MinY) start = new CGPoint(clampedX, callout.MinY);
        else start = new CGPoint(clampedX, callout.MaxY);

        double dx = target.X - start.X;
        double dy = target.Y - start.Y;
        double distance = Math.Max(1, Math.Sqrt(dx * dx + dy * dy));
        double standoff = Math.Min(12, distance * 0.2);
        var tip = new CGPoint(target.X - dx / distance * standoff, target.Y - dy / distance * standoff);
        var mid = new CGPoint((start.X + tip.X) / 2, (start.Y + tip.Y) / 2);
        double bend = Math.Min(38, distance * 0.16);
        double perpX = -dy / distance;
        double perpY = dx / distance;
        var control = new CGPoint(mid.X + perpX * bend, mid.Y + perpY * bend);
        return (start, control, tip);
    }

    public static double OcclusionArea(CGRect of, CGRect over)
    {
        var overlap = of.Intersection(over);
        return overlap.IsNull || overlap.IsEmpty ? 0 : overlap.Width * overlap.Height;
    }

    public static double OcclusionRatio(CGRect of, CGRect over)
    {
        double targetArea = over.Width * over.Height;
        return targetArea > 0 ? OcclusionArea(of, over) / targetArea : 0;
    }

    /// Where a card of this size sits for a spoken placement such as "bottom" or "top left".
    public static CGPoint Origin(ReplyPlacement placement, CGSize cardSize, CGSize screen)
    {
        double midX = (screen.Width - cardSize.Width) / 2;
        double midY = (screen.Height - cardSize.Height) / 2;
        double right = screen.Width - cardSize.Width - Margin;
        double bottom = screen.Height - cardSize.Height - Margin;
        return placement switch
        {
            ReplyPlacement.Top => new CGPoint(midX, Margin + 56),
            ReplyPlacement.Bottom => new CGPoint(midX, bottom),
            ReplyPlacement.Left => new CGPoint(Margin, midY),
            ReplyPlacement.Right => new CGPoint(right, midY),
            ReplyPlacement.Center => new CGPoint(midX, midY),
            ReplyPlacement.TopLeft => new CGPoint(Margin, Margin + 56),
            ReplyPlacement.TopRight => new CGPoint(right, Margin + 56),
            ReplyPlacement.BottomLeft => new CGPoint(Margin, bottom),
            _ => new CGPoint(right, bottom)
        };
    }

    public static CGRect Clamped(CGPoint origin, CGSize size, CGSize screen)
    {
        double maxX = Math.Max(Margin, screen.Width - size.Width - Margin);
        double maxY = Math.Max(Margin, screen.Height - size.Height - Margin);
        return new CGRect(
            Math.Min(maxX, Math.Max(Margin, origin.X)),
            Math.Min(maxY, Math.Max(Margin, origin.Y)),
            size.Width, size.Height);
    }
}

// Overlay state is strictly read-only with respect to host apps and underlying documents.
sealed partial class AnnotationStore
{
    public abstract record EditResult
    {
        public sealed record Restyled(Guid Id, AnchoredAnnotation Annotation) : EditResult;
        public sealed record Dismissed(Guid Id) : EditResult;
        public sealed record ClearedAll(int Count) : EditResult;
    }

    /// Raised after the annotations or the selection change.
    public event Action? Changed;

    readonly List<AnchoredAnnotation> annotations = new();
    readonly Dictionary<Guid, CancellationTokenSource> stageTasks = new();
    Guid? selectedID;

    public IReadOnlyList<AnchoredAnnotation> Annotations => annotations;

    public Guid? SelectedID
    {
        get => selectedID;
        set { if (selectedID != value) { selectedID = value; Changed?.Invoke(); } }
    }

    public AnchoredAnnotation Show(AnchoredAnnotation annotation)
    {
        int index = annotations.FindIndex(item => item.Id == annotation.Id);
        if (index >= 0) annotations[index] = annotation;
        else annotations.Add(annotation);
        selectedID = annotation.Id;
        Changed?.Invoke();
        return annotation;
    }

    public AnchoredAnnotation ShowCoaching(string text, string? title = null, string? shortcut = null,
        int? stepNumber = null, ControlAnchor? anchor = null, ReplyStyle? style = null, Guid? workerID = null,
        string? sourceLabel = null, string? language = null) =>
        Show(new AnchoredAnnotation
        {
            WorkerID = workerID,
            Type = AnchoredAnnotation.Kind.Callout,
            StepNumber = stepNumber,
            Title = title,
            Text = text,
            SourceLabel = sourceLabel,
            Shortcut = shortcut ?? anchor?.Shortcut,
            Language = language,
            Style = style ?? new ReplyStyle(color: "black", background: "white"),
            SyncArrowWithBackground = true,
            Anchor = anchor
        });

    public AnchoredAnnotation ShowProposal(string title, IReadOnlyList<ChecklistItem> items,
        IReadOnlyList<AnnotationShape>? shapes = null, ControlAnchor? anchor = null, ReplyStyle? style = null,
        Guid? workerID = null) =>
        Show(new AnchoredAnnotation
        {
            WorkerID = workerID,
            Type = AnchoredAnnotation.Kind.Checklist,
            Title = title,
            Style = style ?? new ReplyStyle(color: "black", background: "white"),
            Anchor = anchor,
            Shapes = shapes?.ToList() ?? new List<AnnotationShape>(),
            Checklist = items.ToList()
        });

    public AnchoredAnnotation ShowDrawing(IReadOnlyList<AnnotationShape> shapes, string? title = null,
        string text = "", ControlAnchor? anchor = null, ReplyStyle? style = null, Guid? workerID = null,
        string? sourceLabel = null, string? language = null, bool staged = false) =>
        Show(new AnchoredAnnotation
        {
            WorkerID = workerID,
            Type = AnchoredAnnotation.Kind.Drawing,
            Title = title,
            Text = text,
            SourceLabel = sourceLabel,
            Language = language,
            Style = style ?? new ReplyStyle(color: "white", background: "black"),
            Anchor = anchor,
            Shapes = shapes.ToList(),
            VisibleStage = staged ? 0 : null
        });

    public bool UpdateChecklist(Guid annotationID, Guid itemID, ChecklistItem.Status status, string? evidence = null) =>
        UpdateChecklist(annotationID, item => item.Id == itemID, status, evidence);

    public bool UpdateChecklist(Guid annotationID, string matchingTitle, ChecklistItem.Status status, string? evidence = null) =>
        UpdateChecklist(annotationID, item => string.Equals(item.Title, matchingTitle, StringComparison.OrdinalIgnoreCase),
            status, evidence);

    bool UpdateChecklist(Guid annotationID, Func<ChecklistItem, bool> matches, ChecklistItem.Status status, string? evidence)
    {
        int aIndex = annotations.FindIndex(item => item.Id == annotationID);
        if (aIndex < 0) return false;
        var checklist = annotations[aIndex].Checklist.ToList();
        int iIndex = checklist.FindIndex(item => matches(item));
        if (iIndex < 0) return false;
        checklist[iIndex] = checklist[iIndex] with
        {
            State = status,
            Evidence = evidence ?? checklist[iIndex].Evidence,
            UpdatedAt = DateTimeOffset.Now
        };
        annotations[aIndex] = annotations[aIndex] with { Checklist = checklist };
        Changed?.Invoke();
        return true;
    }

    public bool AdvanceStage(Guid id)
    {
        int index = annotations.FindIndex(item => item.Id == id);
        if (index < 0) return false;
        var updated = annotations[index].AdvancingStage();
        bool changed = updated.VisibleStage != annotations[index].VisibleStage;
        annotations[index] = updated;
        if (changed) Changed?.Invoke();
        return changed;
    }

    /// Reveals one more stage of a drawing every interval until all of it shows.
    public void PlayStages(Guid id, TimeSpan? interval = null, Func<TimeSpan, CancellationToken, Task>? sleep = null)
    {
        if (stageTasks.Remove(id, out var earlier)) earlier.Cancel();
        var task = stageTasks[id] = new CancellationTokenSource();
        _ = Play(id, interval ?? TimeSpan.FromMilliseconds(220), sleep ?? Task.Delay, task);
    }

    async Task Play(Guid id, TimeSpan interval, Func<TimeSpan, CancellationToken, Task> sleep, CancellationTokenSource task)
    {
        while (!task.IsCancellationRequested)
        {
            try { await sleep(interval, task.Token); }
            catch (OperationCanceledException) { return; }
            if (task.IsCancellationRequested) return;
            if (!AdvanceStage(id)) break;
        }
        if (stageTasks.TryGetValue(id, out var current) && current == task) stageTasks.Remove(id);
    }

    public void CancelStaging(Guid? id = null)
    {
        if (id is Guid one)
        {
            if (stageTasks.Remove(one, out var task)) task.Cancel();
            return;
        }
        foreach (var task in stageTasks.Values) task.Cancel();
        stageTasks.Clear();
    }

    public void ReconcileAnchors(IReadOnlyList<ControlSnapshot> snapshots, CGRect display,
        string? frontmostBundleID, bool accessGranted = true)
    {
        bool changed = false;
        for (int index = 0; index < annotations.Count; index++)
        {
            if (annotations[index].Anchor is not ControlAnchor anchor) continue;
            var resolved = anchor.Resolved(snapshots, display, frontmostBundleID, accessGranted);
            if (resolved == anchor) continue;
            annotations[index] = annotations[index] with { Anchor = resolved };
            changed = true;
        }
        if (changed) Changed?.Invoke();
    }

    public EditResult? ApplyLocalEdit(string request, Guid? targetID = null, Guid? workerID = null)
    {
        if (annotations.Count == 0) return null;
        int index;
        if (targetID is Guid target) index = annotations.FindIndex(item => item.Id == target);
        else if (workerID is Guid worker) index = annotations.FindLastIndex(item => item.WorkerID == worker);
        else if (selectedID is Guid selected && annotations.FindIndex(item => item.Id == selected) is >= 0 and int found)
            index = found;
        else index = annotations.Count - 1;
        if (index < 0) return null;
        var current = annotations[index];
        if (Reply.ParseFollowUp(request, current.Style.Size) is not ReplyFollowUp followUp) return null;
        if (followUp.ClearAll) return new EditResult.ClearedAll(DismissAll());
        if (followUp.Dismiss)
        {
            Dismiss(current.Id);
            return new EditResult.Dismissed(current.Id);
        }
        var updated = current.Styled(followUp.Style, followUp.SyncArrowColor);
        annotations[index] = updated;
        selectedID = updated.Id;
        Changed?.Invoke();
        return new EditResult.Restyled(updated.Id, updated);
    }

    public bool Dismiss(Guid id)
    {
        if (stageTasks.Remove(id, out var task)) task.Cancel();
        int index = annotations.FindIndex(item => item.Id == id);
        if (index < 0) return false;
        annotations.RemoveAt(index);
        if (selectedID == id) selectedID = annotations.Count == 0 ? null : annotations[^1].Id;
        Changed?.Invoke();
        return true;
    }

    /// Removes every annotation one assistant owns and leaves the others alone.
    public int DismissWorker(Guid workerID)
    {
        var ids = annotations.Where(item => item.WorkerID == workerID).Select(item => item.Id).ToList();
        foreach (var id in ids) Dismiss(id);
        return ids.Count;
    }

    public int DismissAll()
    {
        int count = annotations.Count;
        CancelStaging();
        annotations.Clear();
        selectedID = null;
        Changed?.Invoke();
        return count;
    }

    public IReadOnlyList<AnchoredAnnotation> AnnotationsFor(Guid workerID) =>
        annotations.Where(item => item.WorkerID == workerID).ToList();
}
