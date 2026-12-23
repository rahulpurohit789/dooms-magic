namespace DoomsMagic;

public class VisualSceneTests
{
    static byte[] Pattern(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int at = (y * width + x) * 4;
                (pixels[at], pixels[at + 1], pixels[at + 2], pixels[at + 3]) = ((byte)(x * 7), (byte)(y * 5), (byte)((x / 8 + y / 8) % 2 * 200), 255);
            }
        return pixels;
    }

    [Fact]
    public void PngRoundTripsPixelsAndRejectsOtherData()
    {
        var pixels = Pattern(37, 21);
        byte[] png = Png.Encode(pixels, 37, 21);
        Assert.Equal((37, 21), Png.Size(png));
        var decoded = Png.Decode(png);
        Assert.Equal((37, 21), (decoded.Width, decoded.Height));
        Assert.Equal(pixels, decoded.Rgba);
        Assert.Equal(pixels.AsSpan((5 * 37 + 3) * 4, 16).ToArray(), Png.Crop(pixels, 37, 3, 5, 4, 2).AsSpan(0, 16).ToArray());
        Assert.Null(Png.Size(new byte[] { 1, 2, 3 }));
        Assert.Throws<UserIssue>(() => Png.Decode(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4 }));
        Assert.Throws<UserIssue>(() => Png.Decode(png[..(png.Length / 2)]));
    }

    [Fact]
    public void PngDecodesFilteredRowsWithoutAlpha()
    {
        // Two rows of three red-green-blue pixels using the Sub and Up filters.
        byte[] rows = { 1, 10, 20, 30, 5, 5, 5, 5, 5, 5, 2, 1, 1, 1, 1, 1, 1, 1, 1, 1 };
        using var packed = new MemoryStream();
        using (var deflate = new System.IO.Compression.ZLibStream(packed, System.IO.Compression.CompressionLevel.Fastest, true)) deflate.Write(rows);
        byte[] wrapped = Png.Encode(new byte[4], 1, 1);
        byte[] header = wrapped[..33];
        header[19] = 3;
        header[23] = 2;
        header[25] = 2;
        byte[] data = packed.ToArray();
        var file = new List<byte>(header);
        file.AddRange(new byte[] { (byte)(data.Length >> 24), (byte)(data.Length >> 16), (byte)(data.Length >> 8), (byte)data.Length });
        file.AddRange(Encoding.ASCII.GetBytes("IDAT"));
        file.AddRange(data);
        file.AddRange(new byte[16]);
        var image = Png.Decode(file.ToArray());
        Assert.Equal(new byte[] { 10, 20, 30, 255, 15, 25, 35, 255, 20, 30, 40, 255, 11, 21, 31, 255, 16, 26, 36, 255, 21, 31, 41, 255 }, image.Rgba);
    }

    [Fact]
    public void JpegFramesAreWellFormedAndTheTransformMatchesTheDefinition()
    {
        byte[] jpeg = Jpeg.Encode(Pattern(37, 21), 37, 21);
        Assert.Equal(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }, jpeg[..4]);
        Assert.Equal(new byte[] { 0xFF, 0xD9 }, jpeg[^2..]);
        int frame = Enumerable.Range(0, jpeg.Length - 1).First(i => jpeg[i] == 0xFF && jpeg[i + 1] == 0xC0);
        Assert.Equal((21, 37), ((jpeg[frame + 5] << 8) | jpeg[frame + 6], (jpeg[frame + 7] << 8) | jpeg[frame + 8]));
        Assert.True(Jpeg.Encode(Pattern(37, 21), 37, 21, 30).Length < jpeg.Length);
        Assert.Throws<UserIssue>(() => Jpeg.Encode(new byte[8], 4, 4));

        var block = Enumerable.Range(0, 64).Select(i => (double)((i * 37 + i / 8 * 11) % 255 - 128)).ToArray();
        var fast = (double[])block.Clone();
        Jpeg.Transform(fast);
        double[] scale = { 1.0, 1.387039845, 1.306562965, 1.175875602, 1.0, 0.785694958, 0.541196100, 0.275899379 };
        for (int v = 0; v < 8; v++)
            for (int u = 0; u < 8; u++)
            {
                double sum = 0;
                for (int y = 0; y < 8; y++)
                    for (int x = 0; x < 8; x++)
                        sum += block[y * 8 + x] * Math.Cos((2 * x + 1) * u * Math.PI / 16) * Math.Cos((2 * y + 1) * v * Math.PI / 16);
                double expected = 0.25 * (u == 0 ? Math.Sqrt(0.5) : 1) * (v == 0 ? Math.Sqrt(0.5) : 1) * sum;
                Assert.Equal(expected, fast[v * 8 + u] / (scale[u] * scale[v] * 8), 4);
            }
    }

    [Fact]
    public void MotionJpegClipsReportTheirFramesRateAndLength()
    {
        byte[] frame = Jpeg.Encode(Pattern(40, 24), 40, 24), odd = frame.Concat(new byte[] { 0 }).ToArray();
        byte[] clip = MotionJpeg.Write(new[] { frame, odd, frame }, 40, 24, 5);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(clip, 0, 4));
        Assert.Equal(clip.Length - 8, BitConverter.ToInt32(clip, 4));
        var inspected = MotionJpeg.Inspect(clip)!.Value;
        Assert.Equal((3, 5d, 40, 24), (inspected.Frames, inspected.Fps, inspected.Width, inspected.Height));
        Assert.Equal(0.6, inspected.Duration, 6);
        Assert.Contains("MJPG", Encoding.ASCII.GetString(clip, 0, 256));
        Assert.Contains("idx1", Encoding.ASCII.GetString(clip[^64..]));
        Assert.Null(MotionJpeg.Inspect(Encoding.ASCII.GetBytes("FAKE-AVI-not a clip")));
        Assert.Throws<UserIssue>(() => MotionJpeg.Write(Array.Empty<byte[]>(), 40, 24, 5));
    }

    [Fact]
    public async Task RecorderRefusesBadDurationsFramesAndCaptureAccess()
    {
        var denied = new LiveRegionVideoRecorder(new MissingScreenCaptureProvider());
        var display = new DesktopDisplay(1, new CGRect(0, 0, 100, 100));
        var half = new CGRect(0.1, 0.1, 0.5, 0.5);
        string file = Path.Combine(Path.GetTempPath(), "doomsmagic-clip-" + Guid.NewGuid().ToString("N")[..8] + ".avi");
        Assert.Contains("between 0.5 and 30", (await Assert.ThrowsAsync<UserIssue>(() => denied.RecordRegion(half, 0.2, display, file, default))).Message);
        Assert.Contains("between 0.5 and 30", (await Assert.ThrowsAsync<UserIssue>(() => denied.RecordRegion(half, 31, display, file, default))).Message);
        Assert.Contains("screen capture", (await Assert.ThrowsAsync<UserIssue>(() => denied.RecordRegion(half, 1, display, file, default))).Message);
        Assert.False(File.Exists(file));
        Assert.Equal(new CGRect(10, 20, 50, 25), VisualGeometry.CropPixels(new CGRect(0.1, 0.4, 0.5, 0.5), 100, 50));
        Assert.Equal(64, VisualGeometry.Sha256Hex(new byte[] { 1 }).Length);
    }

    [Fact]
    public void ScenesPaintToPixelsAndWriteSvg()
    {
        var scene = new VisualScene(new CGSize(40, 20), new SceneItem[]
        {
            new SceneBox(new CGRect(0, 0, 40, 20), Fill: new ScenePaint("#000000"), Id: "background"),
            new SceneBox(new CGRect(10, 5, 20, 10), 2, new ScenePaint("#FF0000"), Id: "card"),
            new SceneLine(new CGPoint[] { new(0, 19), new(40, 19) }, Stroke: new SceneStroke("#00FF00", 2)),
            new SceneArc(new CGPoint(20, 10), 4, 0, 0.5, new SceneStroke("#0000FF", 1)),
            new SceneText("A & B", new CGRect(0, 0, 40, 10), 8)
        });
        var (pixels, width, height) = scene.Paint(2);
        Assert.Equal((80, 40), (width, height));
        int centre = (20 * 80 + 30) * 4, corner = (2 * 80 + 2) * 4, floor = (38 * 80 + 40) * 4;
        Assert.Equal((255, 0, 0), (pixels[centre], pixels[centre + 1], pixels[centre + 2]));
        Assert.Equal((0, 0, 0), (pixels[corner], pixels[corner + 1], pixels[corner + 2]));
        Assert.Equal((0, 255, 0), (pixels[floor], pixels[floor + 1], pixels[floor + 2]));

        var rendered = ChartArtRenderer.RenderPNG(scene, 2);
        Assert.Equal(new CGSize(80, 40), rendered.Size);
        Assert.Equal(pixels, Png.Decode(rendered.Data).Rgba);
        Assert.Throws<UserIssue>(() => ChartArtRenderer.RenderPNG(scene, 0));

        string svg = scene.Svg();
        Assert.StartsWith("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"40\" height=\"20\"", svg);
        Assert.Contains("<rect id=\"card\" x=\"10\" y=\"5\" width=\"20\" height=\"10\" rx=\"2\" fill=\"#FF0000\"/>", svg);
        Assert.Contains("A &amp; B</text>", svg);
        Assert.Contains("<path d=\"M 20 6 A 4 4 0 0 1 20 14\"", svg);
        Assert.EndsWith("</svg>", svg);
    }

    [Fact]
    public void RouteOverlayLayoutKeepsBandsInsideThePlot()
    {
        var profile = new ElevationPoint[] { new(0, 100), new(10, 600), new(20, 300) };
        var bands = new OverlayBand[] { new("Day 1", start: 0, end: 10), new("Day 2", start: 10, end: 20) };
        var art = new RouteOverlayArt(new RouteOverlayData("Ridge", profile, bands));
        Assert.True(art.Validation.IsConsistent);
        Assert.Equal(new CGRect(100, 149, 876, 379), art.Plot);
        var frames = art.BandFrames();
        Assert.Equal(new CGRect(100, 149, 438, 379), frames[0]);
        Assert.Equal(976, frames[1].MaxX, 6);
        var line = art.ProfileLine();
        Assert.Equal(new CGPoint(538, 149), line[1]);
        Assert.Equal(528 - 379 / 6.0, line[0].Y, 6);
        Assert.Equal(528 - 379 / 2.0, line[2].Y, 6);
        Assert.Equal("2 bands over 20.0 mi (peak 600 ft) — verified consistent.", art.Validation.Summary);

        var beyond = new RouteOverlayArt(new RouteOverlayData("Ridge", profile, new OverlayBand[] { new("Far", start: 15, end: 40) }, declaredHighPoint: 900));
        Assert.Equal(328, beyond.Plot.Height);
        Assert.Equal(976, beyond.BandFrames()[0].MaxX, 6);
        Assert.Contains("Declared high point (900 ft) differs from profile peak (600 ft).", beyond.Validation.Warnings);
        Assert.Contains("Overlay starts at 15.0 mi after profile start (0.0 mi).", beyond.Validation.Warnings);
        Assert.Contains("Overlay extends to 40.0 mi past profile end (20.0 mi).", beyond.Validation.Warnings);
        Assert.Contains(beyond.Scene().Items.OfType<SceneText>(), t => t.Text == "CHECK");
        Assert.Throws<UserIssue>(() => new RouteOverlayData(" ", profile, bands));
        Assert.Throws<UserIssue>(() => new RouteOverlayData("Ridge", profile, bands, RouteUnit.Feet));
        Assert.Throws<UserIssue>(() => new RouteOverlayData("Ridge", profile[..1], bands));
        Assert.Throws<UserIssue>(() => new RouteOverlayData("Ridge", profile, Array.Empty<OverlayBand>()));
        Assert.Throws<UserIssue>(() => new RouteOverlayData("Ridge", profile, new OverlayBand[] { new("Back", start: 5, end: 5) }));
    }

    [Fact]
    public void DiagramLayoutCentresTiersAndGrowsTheCanvas()
    {
        var diagram = new LiveDiagram();
        Assert.Throws<UserIssue>(() => diagram.Ingest("Early"));
        diagram.Start("  Latency  ");
        Assert.Equal("Latency", diagram.Title);
        diagram.Ingest("Model", "Speed");
        var revision = diagram.Ingest("Network", "Speed");
        Assert.Equal((2, 1, 1), (revision.Revision, revision.AddedNodes.Count, revision.AddedEdges));
        Assert.Equal(new CGRect(382, 64, 196, 64), diagram.Nodes[0].Frame);
        Assert.Equal(new CGRect(268, 204, 196, 64), diagram.Nodes[1].Frame);
        Assert.Equal(new CGRect(496, 204, 196, 64), diagram.Nodes[2].Frame);
        Assert.Equal(new CGSize(960, 560), new DiagramArt(diagram).Canvas);

        var again = diagram.Ingest("model", "Speed");
        Assert.Equal((0, 1, 0, 3), (again.AddedNodes.Count, again.UpdatedNodes.Count, again.AddedEdges, diagram.Nodes.Count));
        foreach (string topic in new[] { "Client", "Cache", "Queue", "Disk" }) diagram.Ingest(topic, "Speed");
        Assert.Equal(48, diagram.Nodes[1].Frame.MinX);
        Assert.Equal(1432, diagram.Viewport.Width);
        Assert.Equal(new CGSize(1432, 560), new DiagramArt(diagram).Canvas);
        diagram.Ingest("Budget", isSummary: true);
        Assert.Equal("#DC2626", diagram.Nodes[^1].ColorHex);
        Assert.Equal(2, diagram.Nodes[^1].Tier);
        Assert.Equal("caf\u00e9-latency-2", LiveDiagram.NodeID("  Caf\u00e9: Latency #2 "));
        Assert.Equal("node", LiveDiagram.NodeID(" -- "));
        // Vowel signs, tone marks and superscripts keep two different words apart.
        Assert.NotEqual(LiveDiagram.NodeID("किताब"), LiveDiagram.NodeID("कातिब"));
        Assert.Equal("किताब", LiveDiagram.NodeID("किताब"));
        Assert.NotEqual(LiveDiagram.NodeID("ไม้"), LiveDiagram.NodeID("ไม่"));
        Assert.Equal("x²", LiveDiagram.NodeID("x²"));
        Assert.Equal("No diagram node named \"Missing\" to revise.", Assert.Throws<UserIssue>(() => diagram.ReviseNode("Missing", "X")).Message);

        var scene = new DiagramArt(diagram).Scene();
        Assert.Equal(diagram.Nodes.Count, scene.Items.OfType<SceneBox>().Count(b => b.Id?.StartsWith("node-") == true));
        Assert.Equal(diagram.Edges.Count, scene.Items.OfType<SceneLine>().Count());
        Assert.Contains(scene.Items.OfType<SceneText>(), t => t.Text == $"LIVE · rev {diagram.Revision}");
        diagram.Stop();
        Assert.Contains(new DiagramArt(diagram).Scene().Items.OfType<SceneText>(), t => t.Text.StartsWith("STOPPED"));
    }

    [Fact]
    public void ClockDrawingReadsBackTheTimeItWasSetTo()
    {
        var canvas = new PortraitCanvas();
        foreach (var (hour, minute) in new[] { (10, 10), (3, 45), (12, 0), (0, 30), (23, 59), (6, 5) })
        {
            canvas.SetPortrait("Clock", PortraitFeature.ClockFace(hour, minute));
            string svg = Encoding.UTF8.GetString(canvas.SvgData());
            Assert.Equal((hour % 12 == 0 ? 12 : hour % 12, minute), PortraitCanvas.ClockReading(svg));
            Assert.Equal(4, canvas.Features.Count);
        }
        var face = PortraitFeature.ClockFace(10, 10);
        var hand = face[3].Strokes[0].Points;
        Assert.Equal(new CGPoint(0.5, 0.5), hand[0]);
        Assert.True(hand[1].X > 0.5 && hand[1].Y < 0.5);
        Assert.Equal(12, face[1].Strokes.Count);
        Assert.Throws<UserIssue>(() => PortraitFeature.ClockFace(24, 0));
        Assert.Null(PortraitCanvas.ClockReading("<svg/>"));

        string folder = Path.Combine(Path.GetTempPath(), "doomsmagic-clock-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var tools = new VisualTools(new MissingScreenCaptureProvider(), new LiveRegionVideoRecorder(new MissingScreenCaptureProvider()), folder);
            string url = tools.DrawClock();
            Assert.EndsWith(".svg", url);
            Assert.Equal(url, tools.LastArtifactURL);
            Assert.Equal((10, 10), PortraitCanvas.ClockReading(File.ReadAllText(url)));
            Assert.Equal((1560, 930), Png.Size(File.ReadAllBytes(Directory.GetFiles(folder, "Portrait-Canvas-*.png").Single())));
            Assert.Equal("Clock", tools.Portrait.Subject);
        }
        finally { Directory.Delete(folder, true); }
    }
}
