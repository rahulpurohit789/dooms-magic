using System.Globalization;

namespace DoomsMagic;

sealed record DiagramNode(string Id, string Label, string? ParentID, int Tier, string ColorHex, bool IsSummary, CGRect Frame);

sealed record DiagramEdge(string Id, string FromID, string ToID, string? Label = null);

sealed record DiagramRevision(int Revision, IReadOnlyList<string> AddedNodes, IReadOnlyList<string> UpdatedNodes, int AddedEdges, CGRect Viewport);

enum DiagramExportFormat { Excalidraw, Png }

/// A diagram that grows while a discussion goes on. Lists are replaced, never changed in
/// place, so a copy made with `with { }` is independent of the original.
sealed record LiveDiagram
{
    public string Title { get; set; }
    public bool IsDrawing { get; private set; }
    public int Revision { get; private set; }
    public IReadOnlyList<string> TopicOrder { get; private set; } = Array.Empty<string>();
    public IReadOnlyList<DiagramNode> Nodes { get; private set; } = Array.Empty<DiagramNode>();
    public IReadOnlyList<DiagramEdge> Edges { get; private set; } = Array.Empty<DiagramEdge>();
    public CGRect Viewport { get; private set; } = new(0, 0, 960, 560);

    public LiveDiagram(string title = "Live Discussion", bool isDrawing = false)
    {
        Title = title;
        IsDrawing = isDrawing;
    }

    public void Start(string? title = null)
    {
        if (title != null && title.Trim().Length > 0)
        {
            string clean = title.Trim();
            Title = Characters.Prefix(clean, 80);
        }
        IsDrawing = true;
    }

    public void Stop() => IsDrawing = false;

    public DiagramRevision Ingest(string label, string? parentLabel = null, string? colorHex = null, bool isSummary = false)
    {
        if (!IsDrawing) throw new UserIssue("Live diagram drawing is stopped. Start drawing again to add items.");
        string cleanLabel = label.Trim();
        if (cleanLabel.Length == 0) throw new UserIssue("Provide a topic label to add to the diagram.");

        var nodes = Nodes.ToList();
        var edges = Edges.ToList();
        var topics = TopicOrder.ToList();
        var addedNodes = new List<string>();
        var updatedNodes = new List<string>();
        int addedEdges = 0;

        string? resolvedParentID = null;
        if (parentLabel?.Trim() is { Length: > 0 } parentRaw)
        {
            string parentID = NodeID(parentRaw);
            if (!nodes.Any(n => n.Id == parentID))
            {
                nodes.Add(new(parentID, parentRaw, null, 0, "#1E293B", false, CGRect.Zero));
                topics.Add(parentRaw);
                addedNodes.Add(parentID);
            }
            resolvedParentID = parentID;
        }

        string id = NodeID(cleanLabel);
        string chosenColor = colorHex ?? (isSummary ? "#DC2626" : "#2563EB");
        void Connect()
        {
            string edgeID = $"{resolvedParentID}->{id}";
            if (edges.Any(e => e.Id == edgeID)) return;
            edges.Add(new(edgeID, resolvedParentID!, id));
            addedEdges++;
        }

        int index = nodes.FindIndex(n => n.Id == id);
        if (index >= 0)
        {
            var node = nodes[index] with { Label = cleanLabel };
            if (colorHex != null) node = node with { ColorHex = colorHex };
            if (isSummary) node = node with { IsSummary = true };
            if (resolvedParentID != null && node.ParentID == null && resolvedParentID != id)
            {
                node = node with { ParentID = resolvedParentID };
                if (nodes.Find(n => n.Id == resolvedParentID) is { } parent) node = node with { Tier = parent.Tier + 1 };
                Connect();
            }
            nodes[index] = node;
            updatedNodes.Add(id);
        }
        else
        {
            int tier = 0;
            if (isSummary) tier = (nodes.Count == 0 ? 0 : nodes.Max(n => n.Tier)) + 1;
            else if (resolvedParentID != null && nodes.Find(n => n.Id == resolvedParentID) is { } parent) tier = parent.Tier + 1;
            nodes.Add(new(id, cleanLabel, resolvedParentID, tier, chosenColor, isSummary, CGRect.Zero));
            topics.Add(cleanLabel);
            addedNodes.Add(id);
            if (resolvedParentID != null && resolvedParentID != id) Connect();
        }

        (Nodes, Edges, TopicOrder) = (nodes, edges, topics);
        Revision++;
        Relayout();
        return new(Revision, addedNodes, updatedNodes, addedEdges, Viewport);
    }

    public DiagramRevision ReviseNode(string matching, string newLabel, string? colorHex = null)
    {
        if (!IsDrawing) throw new UserIssue("Live diagram drawing is stopped. Start drawing again to revise items.");
        string key = NodeID(matching);
        var nodes = Nodes.ToList();
        int index = nodes.FindIndex(n => n.Id == key || string.Equals(n.Label, matching, StringComparison.OrdinalIgnoreCase));
        if (index < 0) throw new UserIssue($"No diagram node named \"{matching}\" to revise.");
        string clean = newLabel.Trim();
        if (clean.Length == 0) throw new UserIssue("Updated diagram label cannot be empty.");
        nodes[index] = nodes[index] with { Label = clean, ColorHex = colorHex ?? nodes[index].ColorHex };
        Nodes = nodes;
        Revision++;
        Relayout();
        return new(Revision, Array.Empty<string>(), new[] { nodes[index].Id }, 0, Viewport);
    }

    /// Lays the nodes out in centred rows, one row per tier, and grows the viewport to fit.
    public void Relayout()
    {
        const double cardWidth = 196, cardHeight = 64, hGap = 32, vGap = 76, marginX = 48, marginY = 64;
        var nodes = Nodes.ToList();
        var tiers = Enumerable.Range(0, nodes.Count).GroupBy(i => nodes[i].Tier).OrderBy(group => group.Key).ToList();
        double maxX = 960, maxY = 560;
        for (int row = 0; row < tiers.Count; row++)
        {
            var indices = tiers[row].ToList();
            double totalWidth = indices.Count * cardWidth + Math.Max(0, indices.Count - 1) * hGap;
            double startX = Math.Max(marginX, (960 - totalWidth) / 2), y = marginY + row * (cardHeight + vGap);
            for (int column = 0; column < indices.Count; column++)
            {
                double x = startX + column * (cardWidth + hGap);
                nodes[indices[column]] = nodes[indices[column]] with { Frame = new(x, y, cardWidth, cardHeight) };
                maxX = Math.Max(maxX, x + cardWidth + marginX);
                maxY = Math.Max(maxY, y + cardHeight + marginY);
            }
        }
        Nodes = nodes;
        Viewport = new(0, 0, maxX, maxY);
    }

    /// The diagram as an Excalidraw version 2 file, with keys in alphabetical order.
    public byte[] ExcalidrawJSON()
    {
        static SortedDictionary<string, object?> Map(params (string Key, object? Value)[] pairs)
        {
            var map = new SortedDictionary<string, object?>(StringComparer.Ordinal);
            foreach (var (key, value) in pairs) map[key] = value;
            return map;
        }
        var elements = new List<object>();
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        for (int index = 0; index < Nodes.Count; index++)
        {
            var node = Nodes[index];
            string rectID = "rect-" + node.Id, textID = "text-" + node.Id;
            elements.Add(Map(("id", rectID), ("type", "rectangle"), ("x", node.Frame.X), ("y", node.Frame.Y),
                ("width", node.Frame.Width), ("height", node.Frame.Height), ("angle", 0), ("strokeColor", node.ColorHex),
                ("backgroundColor", node.IsSummary ? "#FEE2E2" : "#EFF6FF"), ("fillStyle", "solid"), ("strokeWidth", 2),
                ("roughness", 1), ("opacity", 100), ("version", Revision + 1), ("versionNonce", 1000 + index), ("isDeleted", false),
                ("boundElements", new[] { Map(("id", textID), ("type", "text")) }), ("updated", now)));
            elements.Add(Map(("id", textID), ("type", "text"), ("x", node.Frame.X + 12), ("y", node.Frame.Y + 18),
                ("width", node.Frame.Width - 24), ("height", 28), ("angle", 0), ("strokeColor", node.IsSummary ? "#991B1B" : "#0F172A"),
                ("backgroundColor", "transparent"), ("text", node.Label), ("fontSize", 18), ("fontFamily", 1), ("textAlign", "center"),
                ("verticalAlign", "middle"), ("containerId", rectID), ("version", Revision + 1), ("versionNonce", 2000 + index),
                ("isDeleted", false), ("updated", now)));
        }
        var byID = Nodes.ToDictionary(n => n.Id);
        for (int index = 0; index < Edges.Count; index++)
        {
            var edge = Edges[index];
            if (!byID.TryGetValue(edge.FromID, out var source) || !byID.TryGetValue(edge.ToID, out var target)) continue;
            double startX = source.Frame.MidX, startY = source.Frame.MaxY;
            double dx = target.Frame.MidX - startX, dy = target.Frame.MinY - startY;
            elements.Add(Map(("id", "arrow-" + edge.Id), ("type", "arrow"), ("x", startX), ("y", startY), ("width", Math.Abs(dx)),
                ("height", Math.Abs(dy)), ("angle", 0), ("strokeColor", "#475569"), ("backgroundColor", "transparent"), ("strokeWidth", 2),
                ("roughness", 1), ("opacity", 100), ("points", new[] { new[] { 0.0, 0.0 }, new[] { dx, dy } }),
                ("startBinding", Map(("elementId", "rect-" + source.Id), ("focus", 0), ("gap", 4))),
                ("endBinding", Map(("elementId", "rect-" + target.Id), ("focus", 0), ("gap", 4))), ("endArrowhead", "arrow"),
                ("version", Revision + 1), ("versionNonce", 3000 + index), ("isDeleted", false), ("updated", now)));
        }
        var payload = Map(("type", "excalidraw"), ("version", 2), ("source", "doomsmagic"), ("elements", elements),
            ("appState", Map(("viewBackgroundColor", "#ffffff"), ("gridSize", null), ("doomsMagicTitle", Title), ("doomsMagicRevision", Revision))),
            ("files", Map()));
        return JsonSerializer.SerializeToUtf8Bytes(payload, new JsonSerializerOptions { WriteIndented = true });
    }

    // Every letter, mark and number counts, as Swift's alphanumerics do, so a vowel sign or a superscript stays.
    static bool Kept(Rune rune) => Rune.GetUnicodeCategory(rune) is UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter
        or UnicodeCategory.TitlecaseLetter or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter
        or UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark
        or UnicodeCategory.DecimalDigitNumber or UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber;

    public static string NodeID(string label)
    {
        var text = new StringBuilder();
        foreach (var rune in label.ToLowerInvariant().Trim().EnumerateRunes())
            text.Append(Kept(rune) ? rune.ToString() : "-");
        string collapsed = Regex.Replace(text.ToString(), "-+", "-").Trim('-');
        return collapsed.Length == 0 ? "node" : collapsed;
    }
}

sealed record DiagramArt(LiveDiagram Diagram) : VisualArt
{
    public CGSize Canvas => new(Math.Max(960, Diagram.Viewport.Width), Math.Max(560, Diagram.Viewport.Height));

    public VisualScene Scene()
    {
        var size = Canvas;
        var byID = Diagram.Nodes.ToDictionary(n => n.Id);
        bool live = Diagram.IsDrawing;
        var items = new List<SceneItem>
        {
            new SceneBox(new(0, 0, size.Width, size.Height), Fill: new("#FFFFFF"), Id: "background"),
            new SceneText(Diagram.Title, new(28, 18, size.Width - 220, 29), 24, 600, "#0F1729", MinimumScale: 0.5, Id: "title"),
            new SceneBox(new(size.Width - 28 - 148, 20, 148, 24), 12, new(live ? "#34C759" : "#8E8E93", live ? 0.18 : 0.2), Id: "status"),
            new SceneText($"{(live ? "LIVE" : "STOPPED")} · rev {Diagram.Revision}", new(size.Width - 28 - 148, 20, 148, 24), 13, 700,
                live ? "#34C759" : "#6B7280", live ? 0.9 : 1, SceneAlign.Center, MinimumScale: 0.6, Centered: true)
        };
        foreach (var edge in Diagram.Edges)
            if (byID.TryGetValue(edge.FromID, out var source) && byID.TryGetValue(edge.ToID, out var target))
                items.Add(new SceneLine(new CGPoint[] { new(source.Frame.MidX, source.Frame.MaxY), new(target.Frame.MidX, target.Frame.MinY) },
                    Stroke: new("#596B85", 2, Round: true), Id: "edge-" + edge.Id));
        foreach (var node in Diagram.Nodes)
        {
            items.Add(new SceneBox(node.Frame, 12, new(node.IsSummary ? "#FF3B30" : "#007AFF", node.IsSummary ? 0.10 : 0.08),
                new(Hex.TryParse(node.ColorHex, out _) ? node.ColorHex : "#000000", 2), "node-" + node.Id));
            items.Add(new SceneText(node.Label, node.Frame.InsetBy(10, 4), 16, 600, node.IsSummary ? "#FF3B30" : "#0F1729",
                Align: SceneAlign.Center, Lines: 2, MinimumScale: 0.6, Centered: true));
        }
        return new(size, items);
    }
}

// Reference, freehand drawing and annotations that stay put

sealed record PortraitRegions(CGSize CanvasSize, CGRect ReferenceRegion, CGRect DrawingRegion, CGRect AnnotationRegion)
{
    public static readonly PortraitRegions Standard = new(new(1040, 620), new(24, 76, 280, 500), new(324, 76, 420, 500), new(764, 76, 252, 500));

    public bool AreDisjoint => !ReferenceRegion.Intersects(DrawingRegion) && !ReferenceRegion.Intersects(AnnotationRegion) &&
        !DrawingRegion.Intersects(AnnotationRegion);
}

sealed record ReferenceSnapshot(Guid Id, string Subject, DateTimeOffset CapturedAt, string ImagePath, CGSize PixelSize,
    int CountdownSeconds, IReadOnlyList<double> TickIntervals);

enum PortraitFeatureKind { Head, Hair, Eyes, Glasses, DarkGlasses, Nose, Mouth, Moustache, Collar, Custom }

sealed record FreehandStroke(IReadOnlyList<CGPoint> Points, string ColorHex, double LineWidth);

sealed record PortraitFeature
{
    public string Id { get; }
    public PortraitFeatureKind Kind { get; }
    public string Label { get; }
    public IReadOnlyList<FreehandStroke> Strokes { get; }

    public PortraitFeature(PortraitFeatureKind kind, IReadOnlyList<FreehandStroke> strokes, string? id = null, string? label = null)
    {
        Kind = kind;
        Id = id ?? LayerKey(kind);
        Label = label ?? RawValue(kind);
        Strokes = strokes;
    }

    public static string RawValue(PortraitFeatureKind kind)
    {
        string name = kind.ToString();
        return char.ToLowerInvariant(name[0]) + name[1..];
    }

    /// Both kinds of glasses share one layer, so one replaces the other.
    public static string LayerKey(PortraitFeatureKind kind) =>
        kind is PortraitFeatureKind.Glasses or PortraitFeatureKind.DarkGlasses ? "eyewear" : RawValue(kind);

    static FreehandStroke Stroke(string color, double width, params double[] xy) =>
        new(Enumerable.Range(0, xy.Length / 2).Select(i => new CGPoint(xy[i * 2], xy[i * 2 + 1])).ToList(), color, width);

    public static PortraitFeature Preset(PortraitFeatureKind kind) => kind switch
    {
        PortraitFeatureKind.Head => new(kind, new[]
        {
            new FreehandStroke(Enumerable.Range(0, 25).Select(index =>
            {
                double angle = index / 24.0 * 2.0 * Math.PI;
                return new CGPoint(0.50 + 0.22 * Math.Cos(angle), 0.44 + 0.26 * Math.Sin(angle));
            }).ToList(), "#111827", 3.0)
        }, label: "Head"),
        PortraitFeatureKind.Hair => new(kind, new[]
        {
            Stroke("#1F2937", 4.0, 0.28, 0.36, 0.31, 0.22, 0.42, 0.16, 0.54, 0.15, 0.66, 0.20, 0.72, 0.35)
        }, label: "Hair"),
        PortraitFeatureKind.Eyes => new(kind, new[]
        {
            Stroke("#111827", 4.5, 0.40, 0.42, 0.44, 0.42), Stroke("#111827", 4.5, 0.56, 0.42, 0.60, 0.42)
        }, label: "Eyes"),
        PortraitFeatureKind.Glasses => new(kind, new[]
        {
            Stroke("#111827", 2.5, 0.35, 0.39, 0.47, 0.39, 0.47, 0.46, 0.35, 0.46, 0.35, 0.39),
            Stroke("#111827", 2.5, 0.47, 0.42, 0.53, 0.42),
            Stroke("#111827", 2.5, 0.53, 0.39, 0.65, 0.39, 0.65, 0.46, 0.53, 0.46, 0.53, 0.39)
        }, label: "Glasses"),
        PortraitFeatureKind.DarkGlasses => new(kind, new[]
        {
            Stroke("#000000", 6.5, 0.34, 0.38, 0.48, 0.38, 0.48, 0.47, 0.34, 0.47, 0.34, 0.38),
            Stroke("#000000", 4.0, 0.48, 0.42, 0.52, 0.42),
            Stroke("#000000", 6.5, 0.52, 0.38, 0.66, 0.38, 0.66, 0.47, 0.52, 0.47, 0.52, 0.38)
        }, label: "Dark glasses"),
        PortraitFeatureKind.Nose => new(kind, new[] { Stroke("#111827", 2.5, 0.50, 0.44, 0.49, 0.53, 0.52, 0.54) }, label: "Nose"),
        PortraitFeatureKind.Mouth => new(kind, new[] { Stroke("#111827", 2.8, 0.42, 0.60, 0.50, 0.63, 0.58, 0.60) }, label: "Mouth"),
        PortraitFeatureKind.Moustache => new(kind, new[]
        {
            Stroke("#111827", 4.5, 0.41, 0.58, 0.46, 0.55, 0.50, 0.57, 0.54, 0.55, 0.59, 0.58)
        }, label: "Moustache"),
        PortraitFeatureKind.Collar => new(kind, new[]
        {
            Stroke("#1F2937", 3.2, 0.28, 0.80, 0.41, 0.72, 0.50, 0.78, 0.59, 0.72, 0.72, 0.80)
        }, label: "Collar"),
        _ => new(PortraitFeatureKind.Custom, Array.Empty<FreehandStroke>(), "custom-" + Guid.NewGuid().ToString("N")[..4], "Stroke")
    };

    public static IReadOnlyList<PortraitFeature> BasePortrait => new[]
    {
        PortraitFeatureKind.Head, PortraitFeatureKind.Hair, PortraitFeatureKind.Eyes, PortraitFeatureKind.Glasses,
        PortraitFeatureKind.Nose, PortraitFeatureKind.Mouth, PortraitFeatureKind.Collar
    }.Select(Preset).ToList();

    /// A clock face as freehand layers: the rim, twelve marks and two hands set to the given time.
    public static IReadOnlyList<PortraitFeature> ClockFace(int hour, int minute)
    {
        if (hour is < 0 or > 23 || minute is < 0 or > 59) throw new UserIssue("Use a valid clock time.");
        // The drawing region is 420 by 500, so the vertical reach is scaled to keep the face round.
        const double cx = 0.5, cy = 0.5, rx = 0.40, ry = 0.40 * 420 / 500;
        CGPoint At(double turn, double reach) =>
            new(cx + rx * reach * Math.Sin(turn * 2 * Math.PI), cy - ry * reach * Math.Cos(turn * 2 * Math.PI));
        var rim = new FreehandStroke(Enumerable.Range(0, 61).Select(i => At(i / 60.0, 1)).ToList(), "#111827", 4.0);
        var marks = Enumerable.Range(0, 12).Select(i =>
            new FreehandStroke(new[] { At(i / 12.0, 0.86), At(i / 12.0, 0.96) }, "#111827", i % 3 == 0 ? 4.5 : 2.5)).ToList();
        double minuteTurn = minute / 60.0, hourTurn = (hour % 12 + minute / 60.0) / 12.0;
        return new PortraitFeature[]
        {
            new(PortraitFeatureKind.Custom, new[] { rim }, "clock-face", "Clock face"),
            new(PortraitFeatureKind.Custom, marks, "clock-marks", "Hour marks"),
            new(PortraitFeatureKind.Custom, new[] { new FreehandStroke(new[] { At(0, 0), At(hourTurn, 0.52) }, "#111827", 7.0) }, "clock-hour-hand", "Hour hand"),
            new(PortraitFeatureKind.Custom, new[] { new FreehandStroke(new[] { At(0, 0), At(minuteTurn, 0.80) }, "#111827", 4.5) }, "clock-minute-hand", "Minute hand")
        };
    }
}

sealed record CanvasAnnotation
{
    public enum AnnotationKind { Note, Task, Transcript }

    public Guid Id { get; init; } = Guid.NewGuid();
    public AnnotationKind Kind { get; init; } = AnnotationKind.Note;
    public string Text { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.Now;
    public bool Completed { get; init; }

    public CanvasAnnotation(string text, AnnotationKind kind = AnnotationKind.Note)
    {
        Text = text;
        Kind = kind;
    }
}

/// The freehand canvas: a reference picture, drawn layers that can be revised and undone,
/// and notes that survive every revision. Lists are replaced, never changed in place.
sealed record PortraitCanvas
{
    public PortraitRegions Regions { get; }
    public string Subject { get; set; }
    public ReferenceSnapshot? Reference { get; private set; }
    public IReadOnlyList<PortraitFeature> Features { get; private set; } = Array.Empty<PortraitFeature>();
    public IReadOnlyList<CanvasAnnotation> Annotations { get; private set; } = Array.Empty<CanvasAnnotation>();
    public bool AnnotationCaptureEnabled { get; private set; } = true;
    public int Revision { get; private set; }
    IReadOnlyList<IReadOnlyList<PortraitFeature>> history = Array.Empty<IReadOnlyList<PortraitFeature>>();

    public PortraitCanvas(string subject = "Subject", PortraitRegions? regions = null)
    {
        Regions = regions ?? PortraitRegions.Standard;
        Subject = subject;
    }

    void Remember() => history = history.Append(Features).ToList();

    public void SetReference(ReferenceSnapshot snapshot)
    {
        Reference = snapshot;
        Subject = snapshot.Subject;
        Revision++;
    }

    public void SetPortrait(string? subject, IReadOnlyList<PortraitFeature> features)
    {
        Remember();
        if (subject != null && subject.Trim().Length > 0) Subject = subject.Trim();
        var deduplicated = new List<PortraitFeature>();
        foreach (var feature in features)
        {
            int existing = deduplicated.FindIndex(f => f.Id == feature.Id);
            if (existing >= 0) deduplicated[existing] = feature;
            else deduplicated.Add(feature);
        }
        Features = deduplicated;
        Revision++;
    }

    public void Revise(IReadOnlyList<PortraitFeature>? add = null, IReadOnlyList<PortraitFeatureKind>? remove = null)
    {
        Remember();
        remove ??= Array.Empty<PortraitFeatureKind>();
        var removeKeys = remove.Select(PortraitFeature.LayerKey).ToHashSet();
        var features = Features.Where(f => !removeKeys.Contains(f.Id) && !remove.Contains(f.Kind)).ToList();
        foreach (var feature in add ?? Array.Empty<PortraitFeature>())
        {
            int existing = features.FindIndex(f => f.Id == feature.Id);
            if (existing >= 0) features[existing] = feature;
            else features.Add(feature);
        }
        Features = features;
        Revision++;
    }

    public void ClearDrawing()
    {
        Remember();
        Features = Array.Empty<PortraitFeature>();
        Revision++;
    }

    public bool UndoDrawing()
    {
        if (history.Count == 0) return false;
        Features = history[^1];
        history = history.Take(history.Count - 1).ToList();
        Revision++;
        return true;
    }

    public CanvasAnnotation AddAnnotation(string text, CanvasAnnotation.AnnotationKind kind = CanvasAnnotation.AnnotationKind.Note)
    {
        string trimmed = text.Trim();
        if (trimmed.Length == 0) throw new UserIssue("Annotation text cannot be empty.");
        if (kind == CanvasAnnotation.AnnotationKind.Transcript && !AnnotationCaptureEnabled)
            throw new UserIssue("Transcript annotation capture is stopped. Earlier annotations remain preserved.");
        var item = new CanvasAnnotation(trimmed, kind);
        Annotations = Annotations.Append(item).ToList();
        Revision++;
        return item;
    }

    public void SetAnnotationCapture(bool enabled) => AnnotationCaptureEnabled = enabled;

    static string F1(double value) => value.ToString("0.0", CultureInfo.InvariantCulture);
    static string Width(double value) => value.ToString("0.0###", CultureInfo.InvariantCulture);

    /// The drawing alone as an editable vector file: one group per layer, one polyline per stroke.
    public byte[] SvgData()
    {
        var box = Regions.DrawingRegion;
        var lines = new List<string>
        {
            $"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{(int)box.Width}\" height=\"{(int)box.Height}\" viewBox=\"0 0 {(int)box.Width} {(int)box.Height}\">",
            "  <rect width=\"100%\" height=\"100%\" fill=\"#FFFFFF\"/>"
        };
        foreach (var feature in Features)
        {
            lines.Add($"  <g id=\"{feature.Id}\">");
            foreach (var stroke in feature.Strokes.Where(s => s.Points.Count >= 2))
            {
                string coords = string.Join(" ", stroke.Points.Select(p => $"{F1(p.X * box.Width)},{F1(p.Y * box.Height)}"));
                lines.Add($"    <polyline fill=\"none\" stroke=\"{stroke.ColorHex}\" stroke-width=\"{Width(stroke.LineWidth)}\" stroke-linecap=\"round\" stroke-linejoin=\"round\" points=\"{coords}\"/>");
            }
            lines.Add("  </g>");
        }
        lines.Add("</svg>");
        return Encoding.UTF8.GetBytes(string.Join("\n", lines));
    }

    /// Reads the time back from a saved clock drawing by measuring where each hand points.
    public static (int Hour, int Minute)? ClockReading(string svg)
    {
        double? Turn(string id)
        {
            var match = Regex.Match(svg, "<g id=\"" + id + "\">\\s*<polyline[^>]*points=\"([-0-9.]+),([-0-9.]+) ([-0-9.]+),([-0-9.]+)\"");
            if (!match.Success) return null;
            var n = Enumerable.Range(1, 4).Select(i => double.Parse(match.Groups[i].Value, CultureInfo.InvariantCulture)).ToArray();
            double turn = Math.Atan2(n[2] - n[0], -(n[3] - n[1])) / (2 * Math.PI);
            return turn < 0 ? turn + 1 : turn;
        }
        if (Turn("clock-hour-hand") is not double hour || Turn("clock-minute-hand") is not double minute) return null;
        int minutes = (int)Math.Round(minute * 60) % 60;
        // The hour hand sits between two marks, so the minutes settle which hour it has passed.
        int hours = (int)Math.Round(hour * 12 - minutes / 60.0) % 12;
        return (hours == 0 ? 12 : hours, minutes);
    }
}

sealed record PortraitArt(PortraitCanvas Canvas) : VisualArt
{
    public VisualScene Scene()
    {
        var regions = Canvas.Regions;
        const string ink = "#1F2633", quiet = "#6B7280";
        var items = new List<SceneItem>
        {
            new SceneBox(new(0, 0, regions.CanvasSize.Width, regions.CanvasSize.Height), Fill: new("#F5F7FA"), Id: "background"),
            new SceneText($"Portrait Studio · {Canvas.Subject}", new(24, 22, 640, 29), 24, 600, "#141A24", MinimumScale: 0.5, Id: "title"),
            new SceneText($"rev {Canvas.Revision} · {Canvas.Features.Count} layers · {Canvas.Annotations.Count} notes",
                new(regions.CanvasSize.Width - 24 - 320, 30, 320, 16), 13, 500, quiet, Align: SceneAlign.Trailing)
        };

        var reference = regions.ReferenceRegion;
        items.Add(new SceneBox(reference, 12, new("#FFFFFF"), Id: "reference"));
        items.Add(new SceneText("REFERENCE", new(reference.MinX + 14, reference.MinY + 14, 200, 14), 11, 700, quiet));
        var picture = new CGRect(reference.MinX + 14, reference.MinY + 38, reference.Width - 28, reference.Height - 38 - 14 - 26);
        if (Canvas.Reference is { } snapshot)
        {
            if (File.Exists(snapshot.ImagePath)) items.Add(new ScenePicture(snapshot.ImagePath, picture, 8));
            else
            {
                items.Add(new SceneBox(picture, 8, new("#808080", 0.18)));
                items.Add(new SceneText(snapshot.Subject, picture, 17, 600, ink, Align: SceneAlign.Center, Centered: true));
            }
            items.Add(new SceneText($"{snapshot.Subject} · {(int)snapshot.PixelSize.Width}×{(int)snapshot.PixelSize.Height}",
                new(picture.MinX, picture.MaxY + 10, picture.Width, 15), 12, 400, quiet, MinimumScale: 0.6));
        }
        else
        {
            items.Add(new SceneBox(picture, 8, Stroke: new(quiet, 1.5, 0.5, Dash: new[] { 6.0 })));
            items.Add(new SceneText("No reference captured", picture, 13, 400, quiet, Align: SceneAlign.Center, Centered: true));
        }

        var box = regions.DrawingRegion;
        items.Add(new SceneBox(box, 12, new("#FFFFFF"), new("#000000", 1, 0.12), "drawing"));
        foreach (var feature in Canvas.Features)
            foreach (var stroke in feature.Strokes)
                items.Add(new SceneLine(stroke.Points.Select(p => new CGPoint(box.MinX + p.X * box.Width, box.MinY + p.Y * box.Height)).ToList(),
                    Stroke: new(Hex.TryParse(stroke.ColorHex, out _) ? stroke.ColorHex : "#000000", stroke.LineWidth, Round: true), Id: feature.Id));

        var notes = regions.AnnotationRegion;
        items.Add(new SceneBox(notes, 12, new("#FFFFFF"), Id: "annotations"));
        items.Add(new SceneText("ANNOTATIONS", new(notes.MinX + 14, notes.MinY + 14, 150, 14), 11, 700, quiet));
        if (!Canvas.AnnotationCaptureEnabled)
            items.Add(new SceneText("PAUSED", new(notes.MaxX - 14 - 70, notes.MinY + 14, 70, 14), 10, 700, "#FF9500", Align: SceneAlign.Trailing));
        double y = notes.MinY + 38, width = notes.Width - 28;
        if (Canvas.Annotations.Count == 0)
            items.Add(new SceneText("Persistent notes and task list stay separate from portrait revisions.",
                new(notes.MinX + 14, y, width, 48), 12, 400, quiet, Lines: 3));
        foreach (var item in Canvas.Annotations)
        {
            if (y > notes.MaxY - 30) break;
            string bullet = item.Kind == CanvasAnnotation.AnnotationKind.Task ? (item.Completed ? "[x]" : "[ ]") : "•";
            int rows = Math.Clamp((int)Math.Ceiling(item.Text.Length * 6.6 / (width - 26)), 1, 4);
            items.Add(new SceneText(bullet, new(notes.MinX + 14, y, 22, 16), 12, 700, ink));
            items.Add(new SceneText(item.Text, new(notes.MinX + 40, y, width - 26, rows * 17), 13, 400, ink, Lines: rows));
            y += rows * 17 + 10;
        }
        return new(regions.CanvasSize, items);
    }
}
