using System.Globalization;

namespace DoomsMagic;

sealed record ChartData
{
    public string Action { get; }
    public string Title { get; }
    public string[] Labels { get; }
    public double[] Values { get; }

    public ChartData(Step command, ChartData? previous)
    {
        Action = command.Action;
        string title = command.Title ?? previous?.Title ?? "Overview";
        Title = Characters.Prefix(title, 70);
        Labels = command.Labels ?? previous?.Labels ?? Array.Empty<string>();
        Values = command.Values ?? previous?.Values ?? Array.Empty<double>();
        if (Labels.Length is < 2 or > 8 || Values.Length != Labels.Length ||
            !Values.All(value => value >= 0 && value <= 1e12) || !(Values.Sum() > 0))
            throw new UserIssue("Provide two to eight labeled, nonnegative values.");
    }

    /// Numbers as they appear on a chart: grouped thousands and up to three decimals.
    public static string Number(double value) => value.ToString("#,##0.###", CultureInfo.CurrentCulture);
}

/// Something that can be laid out as shapes: a chart, a diagram or a canvas.
interface VisualArt
{
    VisualScene Scene();
}

sealed record ChartArt(ChartData Data) : VisualArt
{
    public static readonly CGSize Canvas = new(1040, 620);
    public static readonly string[] Colors =
        { "#45D6C4", "#8C8CFF", "#FF9E5E", "#F5669E", "#0A84FF", "#FFD60A", "#30D158", "#BF5AF2" };
    internal const string BackgroundTop = "#172439", BackgroundBottom = "#0A0F1F";
    /// Where the ring or pie sits. A pie reaches the outer edge of the donut's ring.
    public static readonly CGPoint Centre = new(248, 356.5);
    public const double PieRadius = 158 + 63 / 2.0;

    double Sum => Data.Values.Sum();
    double Maximum => Data.Values.Length == 0 ? 1 : Data.Values.Max();

    /// One bar per value. The tallest is 314 high and none is thinner than a hairline.
    public IReadOnlyList<CGRect> Bars()
    {
        int count = Data.Values.Length;
        double column = (924 - 24.0 * (count - 1)) / count, width = Math.Min(142, column);
        return Data.Values.Select((value, index) =>
        {
            double height = Math.Max(1, 314 * value / Maximum);
            return new CGRect(58 + index * (column + 24) + (column - width) / 2, 517 - height, width, height);
        }).ToList();
    }

    /// Where each ring segment starts and ends, as fractions of a turn, with a small gap between neighbours.
    public IReadOnlyList<(double From, double To)> Segments()
    {
        double start = 0;
        return Data.Values.Select(value =>
        {
            double from = start, end = start + value / Sum;
            start = end;
            return (from, Math.Max(from, end - 0.004));
        }).ToList();
    }

    /// The filled wedges of a pie, one per value: each starts at the centre and follows the rim of its segment.
    public IReadOnlyList<IReadOnlyList<CGPoint>> Wedges() => Segments().Select(segment =>
    {
        int steps = Math.Max(2, (int)Math.Ceiling((segment.To - segment.From) * 360));
        var points = new List<CGPoint> { Centre };
        for (int i = 0; i <= steps; i++)
        {
            double angle = (segment.From + (segment.To - segment.From) * i / steps) * 2 * Math.PI - Math.PI / 2;
            points.Add(new(Centre.X + PieRadius * Math.Cos(angle), Centre.Y + PieRadius * Math.Sin(angle)));
        }
        return (IReadOnlyList<CGPoint>)points;
    }).ToList();

    /// A share with one decimal, in the person's own number format, as the Mac formats a percent.
    public static string Percent(double fraction) => fraction.ToString("P1", CultureInfo.CurrentCulture);

    public VisualScene Scene()
    {
        var items = new List<SceneItem>
        {
            new SceneBox(new(0, 0, Canvas.Width, Canvas.Height), Fill: new(BackgroundTop, End: BackgroundBottom, Diagonal: true), Id: "background")
        };
        bool bar = Data.Action == "bar";
        items.Add(new SceneText(Data.Title, new(58, bar ? 64 : 73.5, 924, 53), 44, 600, MinimumScale: 0.5, Id: "title"));
        if (bar)
        {
            var bars = Bars();
            int count = bars.Count;
            double column = (924 - 24.0 * (count - 1)) / count;
            for (int i = 0; i < count; i++)
            {
                double x = 58 + i * (column + 24);
                items.Add(new SceneText(ChartData.Number(Data.Values[i]), new(x, bars[i].MinY - 46, column, 32), 27, 600,
                    Align: SceneAlign.Center, MinimumScale: 0.45));
                items.Add(new SceneBox(bars[i], 12, new(Colors[i]), Id: "bar-" + i));
                items.Add(new SceneText(Data.Labels[i], new(x, 531, column, 25), 21, 500, Opacity: 0.85,
                    Align: SceneAlign.Center, MinimumScale: 0.45));
            }
        }
        else
        {
            var centre = Centre;
            var segments = Segments();
            bool pie = Data.Action == "pie";
            var wedges = pie ? Wedges() : null;
            for (int i = 0; i < segments.Count; i++)
                if (segments[i].To > segments[i].From)
                    items.Add(wedges != null ? new SceneLine(wedges[i], true, new(Colors[i]), Id: "wedge-" + i)
                        : new SceneArc(centre, 158, segments[i].From, segments[i].To, new(Colors[i], 63), Id: "segment-" + i));
            if (!pie)
            {
                items.Add(new SceneText("Total", new(centre.X - 112, centre.Y - 38, 224, 24), 17, Opacity: 0.7, Align: SceneAlign.Center));
                items.Add(new SceneText(ChartData.Number(Sum), new(centre.X - 112, centre.Y - 14, 224, 52), 43, 600,
                    Align: SceneAlign.Center, MinimumScale: 0.4));
            }
            int count = Data.Labels.Length, rows = count + (pie ? 1 : 0);
            double top = centre.Y - (rows * 27 + (rows - 1) * 17) / 2.0;
            for (int i = 0; i < count; i++)
            {
                double y = top + i * 44;
                items.Add(new SceneOval(new(520, y + 6, 15, 15), new(Colors[i])));
                items.Add(new SceneText(Data.Labels[i], new(551, y, 190, 27), 22, MinimumScale: 0.5));
                items.Add(new SceneText(ChartData.Number(Data.Values[i]), new(745, y, 126, 27), 22, 700,
                    Align: SceneAlign.Trailing, MinimumScale: 0.5));
                items.Add(new SceneText(Percent(Data.Values[i] / Sum), new(887, y, 95, 27), 22, Opacity: 0.72,
                    Align: SceneAlign.Trailing, MinimumScale: 0.5));
            }
            if (pie)
            {
                // A pie has no centre to hold the total, so it closes the legend instead.
                double y = top + count * 44;
                items.Add(new SceneBox(new(520, y - 9, 462, 1), Fill: new("#FFFFFF", 0.18)));
                items.Add(new SceneText("Total", new(551, y, 190, 27), 22, Opacity: 0.7, MinimumScale: 0.5));
                items.Add(new SceneText(ChartData.Number(Sum), new(745, y, 126, 27), 22, 700,
                    Align: SceneAlign.Trailing, MinimumScale: 0.5));
            }
        }
        return new(Canvas, items);
    }
}

enum RouteUnit { Miles, Kilometers, Feet, Meters }

static class RouteUnits
{
    public static string Symbol(RouteUnit unit) => unit switch
    {
        RouteUnit.Miles => "mi", RouteUnit.Kilometers => "km", RouteUnit.Feet => "ft", _ => "m"
    };
    public static bool IsDistance(RouteUnit unit) => unit is RouteUnit.Miles or RouteUnit.Kilometers;
    public static bool IsElevation(RouteUnit unit) => unit is RouteUnit.Feet or RouteUnit.Meters;

    /// Null when the two units measure different things.
    public static double? Convert(RouteUnit from, double value, RouteUnit to)
    {
        if (from == to) return value;
        return (from, to) switch
        {
            (RouteUnit.Miles, RouteUnit.Kilometers) => value * 1.609344,
            (RouteUnit.Kilometers, RouteUnit.Miles) => value / 1.609344,
            (RouteUnit.Feet, RouteUnit.Meters) => value * 0.3048,
            (RouteUnit.Meters, RouteUnit.Feet) => value / 0.3048,
            _ => null
        };
    }
}

readonly record struct ElevationPoint(double Distance, double Elevation);

sealed record OverlayBand
{
    public string Id { get; }
    public string Label { get; }
    public string? Detail { get; }
    public double Start { get; }
    public double End { get; }
    public RouteUnit? Unit { get; }

    public OverlayBand(string label, string? detail = null, double start = 0, double end = 0, RouteUnit? unit = null, string? id = null)
    {
        Id = id ?? label.ToLowerInvariant().Replace(" ", "-");
        Label = label;
        Detail = detail;
        Start = start;
        End = end;
        Unit = unit;
    }
}

sealed record OverlayValidation(bool IsConsistent, int BandCount, double ProfileDistance, double ProfileHighPoint,
    RouteUnit DistanceUnit, RouteUnit ElevationUnit, double? MileageMismatch, double? HighPointMismatch,
    double CoverageRatio, IReadOnlyList<string> Warnings)
{
    public string Summary
    {
        get
        {
            string stem = $"{BandCount} bands over {RouteOverlayData.F1(ProfileDistance)} {RouteUnits.Symbol(DistanceUnit)} " +
                $"(peak {RouteOverlayData.Whole(ProfileHighPoint)} {RouteUnits.Symbol(ElevationUnit)})";
            return Warnings.Count == 0 ? $"{stem} — verified consistent."
                : $"{stem} — {Warnings.Count} warning(s): " + string.Join(" ", Warnings);
        }
    }
}

sealed record RouteOverlayData
{
    public string Title { get; }
    public RouteUnit DistanceUnit { get; }
    public RouteUnit ElevationUnit { get; }
    public double? DeclaredTotalDistance { get; }
    public double? DeclaredHighPoint { get; }
    public IReadOnlyList<ElevationPoint> Profile { get; }
    public IReadOnlyList<OverlayBand> Bands { get; }

    public RouteOverlayData(string title, IReadOnlyList<ElevationPoint> profile, IReadOnlyList<OverlayBand> bands,
        RouteUnit distanceUnit = RouteUnit.Miles, RouteUnit elevationUnit = RouteUnit.Feet,
        double? declaredTotalDistance = null, double? declaredHighPoint = null)
    {
        string trimmed = title.Trim();
        trimmed = Characters.Prefix(trimmed, 80);
        if (trimmed.Length == 0) throw new UserIssue("Route overlay requires a title.");
        if (!RouteUnits.IsDistance(distanceUnit)) throw new UserIssue("Distance unit must be miles or kilometers.");
        if (!RouteUnits.IsElevation(elevationUnit)) throw new UserIssue("Elevation unit must be feet or meters.");
        if (profile.Count < 2) throw new UserIssue("Elevation profile requires at least two points.");
        if (!profile.All(p => double.IsFinite(p.Distance) && p.Distance >= 0 && double.IsFinite(p.Elevation)))
            throw new UserIssue("Elevation points must contain finite values and nonnegative distances.");
        var sorted = profile.OrderBy(p => p.Distance).ToList();
        if (!(sorted[^1].Distance > sorted[0].Distance)) throw new UserIssue("Elevation profile must span a positive distance.");
        if (bands.Count is 0 or > 12) throw new UserIssue("Provide between one and twelve overlay bands.");
        if (!bands.All(b => b.Label.Trim().Length > 0 && double.IsFinite(b.Start) && double.IsFinite(b.End) && b.End > b.Start))
            throw new UserIssue("Each overlay band needs a label and a positive start-to-end span.");
        Title = trimmed;
        DistanceUnit = distanceUnit;
        ElevationUnit = elevationUnit;
        DeclaredTotalDistance = declaredTotalDistance;
        DeclaredHighPoint = declaredHighPoint;
        Profile = sorted;
        Bands = bands.OrderBy(b => b.Start).ToList();
    }

    // "F1" and "F0" round the exact value as printf's %.1f and %.0f do on the Mac.
    internal static string F1(double value) => value.ToString("F1", CultureInfo.InvariantCulture);
    internal static string F0(double value) => value.ToString("F0", CultureInfo.InvariantCulture);
    /// The summary's peak, which the Mac rounds half away from zero.
    internal static string Whole(double value) => Math.Round(value, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture);

    /// Compares the bands with the profile they sit on: totals, units, overlaps, gaps and coverage.
    public OverlayValidation Validate()
    {
        double minDistance = Profile[0].Distance, maxDistance = Profile[^1].Distance;
        double profileDistance = Math.Max(0, maxDistance - minDistance);
        double profileHighPoint = Profile.Max(p => p.Elevation);
        string distance = RouteUnits.Symbol(DistanceUnit), elevation = RouteUnits.Symbol(ElevationUnit);
        var warnings = new List<string>();

        double? mileageMismatch = null;
        if (DeclaredTotalDistance is double declaredTotal)
        {
            double delta = Math.Abs(declaredTotal - profileDistance);
            if (delta > 0.1)
            {
                mileageMismatch = delta;
                warnings.Add($"Route overview ({F1(declaredTotal)} {distance}) differs from elevation profile ({F1(profileDistance)} {distance}) by {F1(delta)} {distance}.");
            }
        }

        double? highPointMismatch = null;
        if (DeclaredHighPoint is double declaredHigh)
        {
            double delta = Math.Abs(declaredHigh - profileHighPoint);
            if (delta > 1.0)
            {
                highPointMismatch = delta;
                warnings.Add($"Declared high point ({F0(declaredHigh)} {elevation}) differs from profile peak ({F0(profileHighPoint)} {elevation}).");
            }
        }

        foreach (var band in Bands)
            if (band.Unit is RouteUnit unit && unit != DistanceUnit)
                warnings.Add($"Band \"{band.Label}\" uses {RouteUnits.Symbol(unit)} instead of {distance}.");

        for (int index = 1; index < Bands.Count; index++)
        {
            var (previous, current) = (Bands[index - 1], Bands[index]);
            if (current.Start < previous.End - 0.01)
                warnings.Add($"Band \"{current.Label}\" overlaps \"{previous.Label}\".");
            else if (current.Start > previous.End + 0.05)
                warnings.Add($"Gap of {F1(current.Start - previous.End)} {distance} between \"{previous.Label}\" and \"{current.Label}\".");
        }

        double bandMin = Bands[0].Start, bandMax = Bands[^1].End;
        if (bandMin > minDistance + 0.1)
            warnings.Add($"Overlay starts at {F1(bandMin)} {distance} after profile start ({F1(minDistance)} {distance}).");
        if (bandMax < maxDistance - 0.1)
            warnings.Add($"Itinerary ends early at {F1(bandMax)} {distance} (profile reaches {F1(maxDistance)} {distance}).");
        else if (bandMax > maxDistance + 0.1)
            warnings.Add($"Overlay extends to {F1(bandMax)} {distance} past profile end ({F1(maxDistance)} {distance}).");

        double covered = Math.Max(0, Math.Min(bandMax, maxDistance) - Math.Max(bandMin, minDistance));
        double coverageRatio = profileDistance > 0 ? covered / profileDistance : 0;

        return new(warnings.Count == 0, Bands.Count, profileDistance, profileHighPoint, DistanceUnit, ElevationUnit,
            mileageMismatch, highPointMismatch, coverageRatio, warnings);
    }
}

sealed record RouteOverlayArt : VisualArt
{
    public RouteOverlayData Data { get; }
    public OverlayValidation Validation { get; }
    public static readonly string[] BandColors = { "#45D6C4", "#8C8CFF", "#FF9E5E", "#F5669E", "#73D17A", "#F2D159" };

    public RouteOverlayArt(RouteOverlayData data)
    {
        Data = data;
        Validation = data.Validate();
    }

    bool Warns => !Validation.IsConsistent && Validation.Warnings.Count > 0;

    /// The area the profile is drawn in, on the 1040 by 620 canvas. A warning row below makes it shorter.
    public CGRect Plot
    {
        get
        {
            double height = Warns ? 420 : 471;
            return new(44 + 56, 105 + 44, Math.Max(1, 952 - 76), Math.Max(1, height - 92));
        }
    }

    (double MinD, double MaxD, double MinE, double MaxE) Range()
    {
        double minD = Data.Profile[0].Distance, maxD = Math.Max(minD + 0.001, Data.Profile[^1].Distance);
        double minE = Math.Min(0, Data.Profile.Min(p => p.Elevation)), maxE = Math.Max(minE + 1, Data.Profile.Max(p => p.Elevation));
        return (minD, maxD, minE, maxE);
    }

    /// Where each band sits across the plot. Bands outside the profile are clipped to it.
    public IReadOnlyList<CGRect> BandFrames()
    {
        var (plot, (minD, maxD, _, _)) = (Plot, Range());
        return Data.Bands.Select(band =>
        {
            double start = Math.Clamp((band.Start - minD) / (maxD - minD), 0, 1);
            double end = Math.Max(start, Math.Min(1, (band.End - minD) / (maxD - minD)));
            return new CGRect(plot.MinX + start * plot.Width, plot.MinY, Math.Max(2, (end - start) * plot.Width), plot.Height);
        }).ToList();
    }

    /// The elevation line, one point per profile entry, in canvas coordinates.
    public IReadOnlyList<CGPoint> ProfileLine()
    {
        var (plot, (minD, maxD, minE, maxE)) = (Plot, Range());
        return Data.Profile.Select(p => new CGPoint(plot.MinX + (p.Distance - minD) / (maxD - minD) * plot.Width,
            plot.MaxY - (p.Elevation - minE) / (maxE - minE) * plot.Height)).ToList();
    }

    public VisualScene Scene()
    {
        var (plot, (minD, maxD, minE, maxE)) = (Plot, Range());
        string distance = RouteUnits.Symbol(Data.DistanceUnit), elevation = RouteUnits.Symbol(Data.ElevationUnit);
        var items = new List<SceneItem>
        {
            new SceneBox(new(0, 0, 1040, 620), Fill: new(ChartArt.BackgroundTop, End: ChartArt.BackgroundBottom, Diagonal: true), Id: "background"),
            new SceneText(Data.Title, new(44, 44, 620, 43), 36, 600, MinimumScale: 0.5, Id: "title"),
            new SceneText($"{RouteOverlayData.F1(Validation.ProfileDistance)} {distance} · Peak {RouteOverlayData.F0(Validation.ProfileHighPoint)} {elevation}",
                new(676, 62, 320, 22), 18, 500, Opacity: 0.8, Align: SceneAlign.Trailing)
        };
        var frames = BandFrames();
        for (int i = 0; i < frames.Count; i++)
        {
            var (band, frame, color) = (Data.Bands[i], frames[i], BandColors[i % BandColors.Length]);
            items.Add(new SceneBox(frame, Fill: new(color, 0.22), Id: "band-" + band.Id));
            items.Add(new SceneBox(new(frame.MinX, frame.MinY, 1.5, frame.Height), Fill: new(color, 0.65)));
            var label = new CGRect(frame.MinX + 3, 105 + 4, Math.Max(40, frame.Width - 6), 19);
            items.Add(new SceneText(band.Label, label, 15, 600, color, Align: SceneAlign.Center, MinimumScale: 0.5));
            if (band.Detail != null)
                items.Add(new SceneText(band.Detail, label.OffsetBy(0, 20), 12, 500, Opacity: 0.8, Align: SceneAlign.Center, MinimumScale: 0.5));
        }
        var line = ProfileLine();
        var area = new List<CGPoint> { new(line[0].X, plot.MaxY) };
        area.AddRange(line);
        area.Add(new(line[^1].X, plot.MaxY));
        items.Add(new SceneLine(area, true, new("#FFFFFF", 0.28, "#FFFFFF", 0.04), Id: "profile-area"));
        items.Add(new SceneLine(line, Stroke: new("#FFFFFF", 3, Round: true), Id: "profile"));
        items.Add(new SceneText($"{RouteOverlayData.F0(maxE)} {elevation}", new(44, plot.MinY - 8, 54, 16), 13, Opacity: 0.7));
        items.Add(new SceneText($"{RouteOverlayData.F0(minE)} {elevation}", new(44, plot.MaxY - 8, 54, 16), 13, Opacity: 0.7));
        items.Add(new SceneText($"{RouteOverlayData.F1(minD)} {distance}", new(plot.MinX, plot.MaxY + 12, 120, 16), 13, Opacity: 0.75));
        items.Add(new SceneText($"{RouteOverlayData.F1(maxD)} {distance}", new(plot.MaxX - 120, plot.MaxY + 12, 120, 16), 13, Opacity: 0.75, Align: SceneAlign.Trailing));
        if (Warns)
        {
            items.Add(new SceneBox(new(44, 543, 952, 33), 10, new("#FF9500", 0.16), Id: "warning"));
            items.Add(new SceneBox(new(58, 549, 58, 21), 10.5, new("#FF9500", 0.9)));
            items.Add(new SceneText("CHECK", new(58, 549, 58, 21), 12, 700, "#000000", Align: SceneAlign.Center, Centered: true));
            items.Add(new SceneText(Validation.Warnings[0], new(126, 549, 856, 21), 14, 500, MinimumScale: 0.6, Centered: true));
        }
        return new(new(1040, 620), items);
    }
}

static class ChartArtRenderer
{
    /// The Windows app installs its text-capable renderer here. Without one, shapes are painted by Core alone.
    public static Func<VisualScene, double, (byte[] Data, CGSize Size)>? Platform { get; set; }

    public static (byte[] Data, CGSize Size) RenderPNG(VisualArt view, double scale = 1.5) => RenderPNG(view.Scene(), scale);

    public static (byte[] Data, CGSize Size) RenderPNG(VisualScene scene, double scale = 1.5)
    {
        if (!(scale > 0) || scene.Size.Width < 1 || scene.Size.Height < 1) throw new UserIssue("Could not render visual to PNG.");
        if (Platform != null) return Platform(scene, scale);
        var (pixels, width, height) = scene.Paint(scale);
        return (Png.Encode(pixels, width, height), new(width, height));
    }
}
