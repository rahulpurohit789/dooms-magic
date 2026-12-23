#if DEBUG
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Drawing = System.Drawing;

namespace DoomsMagic;

// Runs every transition of the mark, the composer and the pointer on a real desktop,
// measures frame pacing while each one plays and keeps a picture of each state.
static class MotionReport
{
    // What a transition must hold on any machine, including a virtual one that draws in
    // software. Windows shows 60 frames a second there, one every 16.7 ms.
    // The median says the animation runs at the display rate. The 95th percentile allows
    // a missed frame but not a habit of them. The last two catch a frozen interface.
    public const double MedianLimit = 0.020, P95Limit = 0.050, WorstLimit = 0.250, StallLimit = 0.250;

    [DllImport("user32")] static extern nint GetDC(nint window);
    [DllImport("user32")] static extern int ReleaseDC(nint window, nint dc);
    [DllImport("gdi32")] static extern bool BitBlt(nint target, int x, int y, int width, int height, nint source, int sourceX, int sourceY, uint operation);

    static readonly List<string> lines = new();
    static string Report => Program.Option("--test") ?? "checks.txt";
    public static string Folder
    {
        get
        {
            string folder = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(Report))!, "artifacts");
            Directory.CreateDirectory(folder);
            return folder;
        }
    }

    /// Records the pacing of a transition and holds it to the limits above.
    public static void Add(FrameSummary summary, bool own = true)
    {
        lines.Add(summary.Line);
        Checks.Check(summary.Frames > 0, "Frame pacing · " + summary.Line);
        // Transitions that create a whole bar window are recorded but judged by the session that owns them.
        if (!own) return;
        if (summary.Median > MedianLimit || summary.P95 > P95Limit || summary.Worst > WorstLimit || summary.LongestStall > StallLimit)
            throw new Exception("Frame pacing outside its limits · " + summary.Line);
    }

    /// A measurement worth keeping that is neither a pass nor a failure.
    public static void Note(string line)
    {
        lines.Add(line);
        File.AppendAllText(Report, "NOTE  " + line + "\n");
    }

    /// A check that needs hardware this machine does not have.
    public static void Skip(string message)
    {
        lines.Add("SKIP  " + message);
        Checks.Skip(message);
    }

    public static void Save()
    {
        var header = new[]
        {
            $"Doom's Magic motion  ·  {Environment.OSVersion}  ·  {DateTime.UtcNow:u}",
            $"Render tier {RenderCapability.Tier >> 16}  ·  animations {(Animate ? "on" : "reduced")}  ·  " +
            $"{Forms.Screen.AllScreens.Length} display(s), primary {Forms.Screen.PrimaryScreen!.Bounds.Width}x{Forms.Screen.PrimaryScreen.Bounds.Height}",
            "Each line: frames counted, median, 95th percentile and worst interval between frames, longest interface stall, frames slower than 45 per second.",
            FormattableString.Invariant($"Limits: median {MedianLimit * 1000:F0} ms, 95th percentile {P95Limit * 1000:F0} ms, worst frame {WorstLimit * 1000:F0} ms, longest stall {StallLimit * 1000:F0} ms."),
            ""
        };
        File.WriteAllLines(Path.Combine(Folder, "motion.txt"), header.Concat(lines));
    }

    /// Saves the pixels of a screen rectangle as they are composed on the display.
    public static Drawing.Bitmap Snap(string? name, Drawing.Rectangle pixels)
    {
        pixels.Intersect(Forms.SystemInformation.VirtualScreen);
        if (pixels.Width < 1 || pixels.Height < 1) pixels = new(0, 0, 1, 1);
        var bitmap = new Drawing.Bitmap(pixels.Width, pixels.Height);
        using (var g = Drawing.Graphics.FromImage(bitmap))
        {
            // Copy with layered windows included, which is how Doom's Magic's own windows are drawn.
            nint screen = GetDC(0), target = g.GetHdc();
            try { BitBlt(target, 0, 0, pixels.Width, pixels.Height, screen, pixels.Left, pixels.Top, 0x00CC0020 | 0x40000000); }
            finally
            {
                g.ReleaseHdc(target);
                ReleaseDC(0, screen);
            }
        }
        if (name != null) bitmap.Save(Path.Combine(Folder, "motion-" + name + ".png"), Drawing.Imaging.ImageFormat.Png);
        return bitmap;
    }

    public static readonly Drawing.Color BackdropInk = Drawing.Color.FromArgb(255, 255, 0, 255);

    public static bool Near(Drawing.Color a, Drawing.Color b, int tolerance = 12) =>
        Math.Abs(a.R - b.R) <= tolerance && Math.Abs(a.G - b.G) <= tolerance && Math.Abs(a.B - b.B) <= tolerance;

    /// Opens an opaque window to draw over, so a transparent pixel is one that still shows its color.
    /// Open it before the window under test, which then sits above it.
    public static async Task<(Window window, nint handle)> Backdrop(Drawing.Rectangle pixels, double scale)
    {
        var window = new Window
        {
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, ShowActivated = false, Topmost = true,
            Background = new SolidColorBrush(Color.FromRgb(255, 0, 255)), Title = "Doom's Magic check backdrop",
            Left = pixels.Left / scale, Top = pixels.Top / scale, Width = pixels.Width / scale, Height = pixels.Height / scale
        };
        window.Show();
        await Task.Delay(250);
        return (window, new WindowInteropHelper(window).Handle);
    }

    /// The share of a picture, in percent, whose pixels pass a test.
    public static double Share(Drawing.Bitmap picture, Func<Drawing.Color, bool> test)
    {
        int count = 0;
        for (int y = 0; y < picture.Height; y++)
            for (int x = 0; x < picture.Width; x++)
                if (test(picture.GetPixel(x, y))) count++;
        return count * 100.0 / (picture.Width * picture.Height);
    }

    /// How many pixels differ between two pictures of the same rectangle.
    public static int Difference(Drawing.Bitmap a, Drawing.Bitmap b)
    {
        int count = 0;
        for (int y = 0; y < Math.Min(a.Height, b.Height); y++)
            for (int x = 0; x < Math.Min(a.Width, b.Width); x++)
                if (a.GetPixel(x, y) != b.GetPixel(x, y)) count++;
        return count;
    }
}

static class GuidanceChecks
{
    [DllImport("user32")] static extern nint WindowFromPoint(Drawing.Point point);
    [DllImport("user32")] static extern int GetWindowLong(nint window, int index);
    static readonly Drawing.Color backdropInk = MotionReport.BackdropInk;
    static bool Near(Drawing.Color a, Drawing.Color b, int tolerance = 12) => MotionReport.Near(a, b, tolerance);

    static async Task<(Window window, nint handle, Drawing.Rectangle pixels)> Backdrop(Drawing.Rectangle screen, double scale)
    {
        var pixels = new Drawing.Rectangle(screen.Left + screen.Width / 8, screen.Top + screen.Height / 4, screen.Width * 3 / 4, screen.Height / 2);
        var (window, handle) = await MotionReport.Backdrop(pixels, scale);
        return (window, handle, pixels);
    }

    // Flies a pointer over the backdrop and proves its windows are small, see-through and never take a click.
    static async Task<bool> Prove(string mode, Drawing.Rectangle screen, bool must)
    {
        var desktop = new Desktop { Screen = screen };
        double scale = OverlayWindow.Scale;
        var (backdrop, below, area) = await Backdrop(screen, scale);
        try
        {
            double x = (area.Left + area.Width * .5 - screen.Left) / screen.Width, y = (area.Top + area.Height * .5 - screen.Top) / screen.Height;
            desktop.Show(new("click", "", x, y), null);
            await Task.Delay(1150);
            var windows = desktop.GuideWindows;
            if (windows.Length != 1) throw new Exception($"{mode}: a click shows {windows.Length} windows instead of one pointer window");
            var (handle, placed) = windows[0];
            var tip = new Drawing.Point(screen.Left + (int)(x * screen.Width), screen.Top + (int)(y * screen.Height));
            using var shot = MotionReport.Snap("pointer-" + mode, area);
            Drawing.Color At(double px, double py) => shot.GetPixel(Math.Clamp((int)px - area.Left, 0, area.Width - 1), Math.Clamp((int)py - area.Top, 0, area.Height - 1));
            bool small = placed.Width <= 100 * scale && placed.Height <= 100 * scale;
            bool clear = Near(At(placed.MinX + 3, placed.MinY + 3), backdropInk) && Near(At(placed.MaxX - 4, placed.MinY + 3), backdropInk)
                && Near(At(placed.MinX + 3, placed.MaxY - 4), backdropInk) && Near(At(placed.MaxX - 4, placed.MaxY - 4), backdropInk);
            // The arrow body is black a few units down and right of its tip.
            bool drawn = Near(At(tip.X + 7 * scale, tip.Y + 8 * scale), Drawing.Color.Black, 40);
            int style = GetWindowLong(handle, -20);
            bool through = WindowFromPoint(new(tip.X + (int)(7 * scale), tip.Y + (int)(8 * scale))) == below
                && (style & 0x20) != 0 && (style & 0x08000000) != 0 && (style & 0x80) != 0;
            string facts = FormattableString.Invariant(
                $"{mode} pointer window {placed.Width:F0}x{placed.Height:F0} px on a {screen.Width}x{screen.Height} display: small {small}, transparent around the pointer {clear}, pointer drawn {drawn}, click-through {through}");
            bool good = small && clear && drawn && through;
            if (must) Checks.Check(good, facts);
            else MotionReport.Note(facts);
            desktop.Clear();
            await Task.Delay(260);
            if (must)
            {
                using var after = MotionReport.Snap(null, area);
                Checks.Check(!desktop.Guiding && desktop.GuideWindows.Length == 0 &&
                    Near(after.GetPixel(tip.X + (int)(7 * scale) - area.Left, tip.Y + (int)(8 * scale) - area.Top), backdropInk),
                    "A dismissed pointer fades out and leaves nothing on the display");
            }
            return good;
        }
        finally
        {
            desktop.Clear();
            backdrop.Close();
        }
    }

    [Check(Order = 110)]
    static async Task GuidanceWindowsAreSmallTransparentAndClickThrough()
    {
        var primary = Forms.Screen.PrimaryScreen!.Bounds;
        await Prove("layered", primary, true);

        // A highlight and a note each get their own window, sized to what they show.
        var desktop = new Desktop { Screen = primary };
        double scale = OverlayWindow.Scale;
        var (backdrop, _, area) = await Backdrop(primary, scale);
        try
        {
            desktop.Show(new("highlight", "", .3, .35, .2, .15), null);
            await Task.Delay(1100);
            var parts = desktop.GuideWindows;
            using (var shot = MotionReport.Snap("highlight", area))
            {
                var box = parts.Length == 2 ? parts[1].Pixels : default;
                var edge = shot.GetPixel((int)box.MidX - area.Left, (int)(box.MinY + 4 * scale) - area.Top);
                var inside = shot.GetPixel((int)box.MidX - area.Left, (int)box.MidY - area.Top);
                var outside = shot.GetPixel((int)(box.MaxX + 6) - area.Left, (int)box.MidY - area.Top);
                Checks.Check(parts.Length == 2 && Math.Abs(box.Width - (.2 * primary.Width + 8 * scale)) <= 3 &&
                    edge.B > 200 && edge.G > 140 && edge.R < 120 && !Near(inside, backdropInk, 4) && Near(inside, backdropInk, 60) && Near(outside, backdropInk),
                    "A highlight is a cyan outline with a light tint, in a window the size of its box");
            }
            desktop.Show(new("point", "The active app’s menus live here.", .62, .5), null);
            await Task.Delay(1300);
            parts = desktop.GuideWindows;
            using (var shot = MotionReport.Snap("note", area))
            {
                var note = parts.Length == 2 ? parts[1].Pixels : default;
                long share = (long)(note.Width * note.Height * 100 / ((double)primary.Width * primary.Height));
                int white = 0;
                for (int px = (int)note.MinX; px < (int)note.MaxX; px += 3)
                    for (int py = (int)note.MinY; py < (int)note.MaxY; py += 3)
                        if (shot.GetPixel(Math.Clamp(px - area.Left, 0, area.Width - 1), Math.Clamp(py - area.Top, 0, area.Height - 1)) is { R: > 235, G: > 235, B: > 235 }) white++;
                Checks.Check(parts.Length == 2 && white > 400 && note.Width < 560 * scale && note.Height < 360 * scale &&
                    Near(shot.GetPixel((int)note.MinX + 2 - area.Left, (int)note.MinY + 2 - area.Top), backdropInk, 40),
                    $"A note and its arrow share one small window ({note.Width:F0}x{note.Height:F0} px, {share}% of the display)");
                MotionReport.Note($"note window {note.Width:F0}x{note.Height:F0} px, {share}% of the display; the old overlay covered 100%");
            }
            desktop.Clear();
            await Task.Delay(260);
        }
        finally
        {
            desktop.Clear();
            backdrop.Close();
        }

        // In the air the pointer window itself travels, a little every frame, along a rising arc.
        var flyer = new Desktop { Screen = primary };
        flyer.Show(new("point", "", .15, .5), null);
        await Task.Delay(1000);
        double startX = flyer.GuideWindows[0].Pixels.MidX, level = flyer.GuideWindows[0].Pixels.MidY, highest = level;
        var places = new List<double>();
        flyer.Show(new("point", "", .85, .5), null);
        for (int i = 0; i < 30; i++)
        {
            var now = flyer.GuideWindows[0].Pixels;
            if (places.Count == 0 || now.MidX != places[^1]) places.Add(now.MidX);
            highest = Math.Min(highest, now.MidY);
            await Task.Delay(12);
        }
        await Task.Delay(700);
        var landed = flyer.GuideWindows[0].Pixels;
        Checks.Check(places.Count >= 6 && places.SequenceEqual(places.OrderBy(v => v)) && highest < level - 20 * scale &&
            Math.Abs(landed.MidX - startX - .7 * primary.Width) <= 2 && Math.Abs(landed.MidY - level) <= 1 && landed.Size == flyer.GuideWindows[0].Pixels.Size,
            FormattableString.Invariant($"A flight moves one small window along an arc: {places.Count} places seen, {level - highest:F0} px rise, landing on target"));
        flyer.Clear();
        await Task.Delay(260);

        // Every display, including ones left of or above the primary display.
        var others = Forms.Screen.AllScreens.Where(s => !s.Primary).ToArray();
        if (others.Length == 0)
            MotionReport.Skip("Pointer on a second display with a negative origin: this machine has one display. The pixel mapping is covered by the Core tests.");
        foreach (var other in others)
            Checks.Check(await Prove($"display-{other.Bounds.Left}-{other.Bounds.Top}", other.Bounds, false),
                $"Pointer lands on the display at {other.Bounds.Left},{other.Bounds.Top}");

        MotionReport.Save();
    }
}

partial class Bar
{
    Drawing.Rectangle Pixels(FrameworkElement? part = null)
    {
        part ??= this;
        var origin = part.PointToScreen(new Point(0, 0));
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        return new((int)origin.X, (int)origin.Y, (int)Math.Ceiling(part.ActualWidth * scale), (int)Math.Ceiling(part.ActualHeight * scale));
    }

    Drawing.Rectangle Around(double x, double y, int reach = 170)
    {
        var s = desktop.Screen;
        return new(s.Left + (int)(x * s.Width) - reach, s.Top + (int)(y * s.Height) - reach, reach * 2, reach * 2);
    }

    // The bar the base suite opened is still on screen. Checks that read pixels need the display to themselves.
    static void Alone()
    {
        foreach (var other in Application.Current.Windows.OfType<Bar>().Where(bar => bar.IsVisible).ToList()) other.Hide();
    }

    // A backdrop under the top center of the display, where the bar opens.
    static Task<(Window window, nint handle)> BarBackdrop()
    {
        Alone();
        var screen = Forms.Screen.FromPoint(Forms.Cursor.Position).Bounds;
        double scale = VisualTreeHelper.GetDpi(Application.Current.Windows.OfType<Bar>().First()).DpiScaleX;
        return MotionReport.Backdrop(new(screen.Left + screen.Width / 2 - (int)(330 * scale), screen.Top, (int)(660 * scale), (int)(260 * scale)), scale);
    }

    static async Task<Bar> Opened()
    {
        Alone();
        var bar = new Bar(new());
        bar.Open(expand: false);
        await Task.Delay(700);
        return bar;
    }

    void Finish()
    {
        ResetSession();
        Hide();
        Dispose();
        MotionReport.Save();
    }

    [Check(Order = 100)]
    static async Task MotionPacingAcrossTransitions()
    {
        Alone();
        var bar = new Bar(new());
        try
        {
            MotionReport.Add(await FramePacing.Measure("invoke", 0.6, () => bar.Open(expand: false), 3, bar.Hide), own: false);
            bar.Open(expand: false);
            MotionReport.Add(await FramePacing.Measure("home idle", 1.5));
            MotionReport.Snap("home", bar.Pixels()).Dispose();
            MotionReport.Add(await FramePacing.Measure("unfold", 0.45, () => bar.SetExpanded(true), 3, () => bar.SetExpanded(false)));
            bar.SetExpanded(true);
            await Task.Delay(450);
            MotionReport.Snap("unfolded", bar.Pixels()).Dispose();
            MotionReport.Add(await FramePacing.Measure("fold", 0.45, () => bar.SetExpanded(false), 3, () => bar.SetExpanded(true)));
            bar.SetExpanded(false);
            await Task.Delay(450);

            // A microphone level that rises and falls, the way speech does.
            var voice = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
            var spoken = Stopwatch.StartNew();
            voice.Tick += (_, _) => bar.logo.Level = .5 + .5 * Math.Sin(spoken.Elapsed.TotalSeconds * 9);
            bar.logo.State = MarkState.Listening;
            voice.Start();
            MotionReport.Add(await FramePacing.Measure("listen", 1.5));
            MotionReport.Snap("listening", bar.Pixels()).Dispose();
            voice.Stop();
            bar.logo.Level = 0;
            bar.logo.State = null;

            // How long the interface thread spends starting each kind of flight.
            foreach (var step in new Step[] { new("click", "", .5, .5), new("highlight", "", .3, .4, .2, .15), new("point", "Look here", .6, .5) })
            {
                var clock = Stopwatch.StartNew();
                bar.desktop.Show(step);
                double shown = clock.Elapsed.TotalMilliseconds;
                await Dispatcher.Yield(DispatcherPriority.ContextIdle);
                MotionReport.Note(FormattableString.Invariant($"start a {step.Action} flight: {shown:F1} ms to build, {clock.Elapsed.TotalMilliseconds:F1} ms until its first frame is laid out and drawn"));
                await Task.Delay(300);
                bar.desktop.Clear();
                await Task.Delay(300);
            }
            MotionReport.Add(await FramePacing.Measure("act: pointer to a highlight", 1.1,
                () => bar.desktop.Show(new("highlight", "", .3, .4, .2, .15)), 3, bar.desktop.Clear));
            MotionReport.Add(await FramePacing.Measure("act: pointer to a note", 1.2,
                () => bar.desktop.Show(new("point", "Look here", .6, .5)), 3, bar.desktop.Clear));
            MotionReport.Add(await FramePacing.Measure("act: pointer to a click", 1.0,
                () => bar.desktop.Show(new("click", "", .45, .6)), 3, bar.desktop.Clear));
            // A changed target: the pointer leaves from where it rests and the old one fades.
            bar.desktop.Show(new("point", "", .2, .3));
            await Task.Delay(400);
            MotionReport.Add(await FramePacing.Measure("act: changed target", 0.9, () => bar.desktop.Show(new("click", "", .7, .65))));
            MotionReport.Add(await FramePacing.Measure("dismiss pointer", 0.4, bar.desktop.Clear, 3, () => bar.desktop.Show(new("click", "", .5, .5))));
            bar.desktop.Clear();

            MotionReport.Add(await FramePacing.Measure("think", 0.5, () => bar.Submit("/demo")));
            MotionReport.Snap("working", bar.Pixels()).Dispose();
            MotionReport.Add(await FramePacing.Measure("second assistant", 1.6,
                () => bar.Submit("while you are doing that, can u /demo too")), own: false);
            MotionReport.Snap("two-assistants", bar.desktop.Screen with { Height = (int)(220 * VisualTreeHelper.GetDpi(bar).DpiScaleY) }).Dispose();
            MotionReport.Add(await FramePacing.Measure("stop", 0.5, bar.ResetSession), own: false);
            MotionReport.Add(await FramePacing.Measure("complete: reply", 0.9, () => bar.Submit("Can you hear me?"), 3, bar.Reset));
            bar.Submit("Can you hear me?");
            await Task.Delay(900);
            MotionReport.Snap("reply", bar.Pixels()).Dispose();
            MotionReport.Add(await FramePacing.Measure("dismiss reply", 0.4, bar.StopSelected));
        }
        finally { bar.Finish(); }
    }

    [Check(Order = 101)]
    static async Task MarkStatesAnimateDistinctly()
    {
        var (backdrop, _) = await BarBackdrop();
        var bar = await Opened();
        try
        {
            using (var home = MotionReport.Snap(null, bar.Pixels(bar.logo)))
            {
                double ink = MotionReport.Share(home, c => c.R < 40 && c.G < 40 && c.B < 40);
                double outline = MotionReport.Share(home, c => c.R > 215 && c.G > 215 && c.B > 215);
                double clear = MotionReport.Share(home, c => MotionReport.Near(c, MotionReport.BackdropInk));
                Checks.Check(ink is > 3 and < 60 && outline > 1 && clear > 15, FormattableString.Invariant(
                    $"The home mark is two black strokes with a white outline on a clear window: {ink:F0}% ink, {outline:F0}% outline, {clear:F0}% clear"));
            }
            bar.SetExpanded(true);
            await Task.Delay(500);
            using (var field = MotionReport.Snap("command-field", bar.Pixels(bar.composer)))
            {
                double pill = MotionReport.Share(field, c => c.R > 225 && c.G > 225 && c.B > 225);
                var corner = field.GetPixel(1, 1);
                Checks.Check(pill > 50 && MotionReport.Near(corner, MotionReport.BackdropInk, 40) && bar.composer.Clip == null, FormattableString.Invariant(
                    $"The command field is revealed whole with rounded, clear corners: {pill:F0}% field"));
            }
            bar.SetExpanded(false);
            await Task.Delay(500);
            var seen = new List<string>();
            foreach (var state in MarkState.All)
            {
                bar.logo.State = state;
                bar.logo.Level = state == MarkState.Listening ? .6 : 0;
                var pacing = await FramePacing.Measure("mark " + state.Name, 0.8);
                MotionReport.Add(pacing);
                using var first = MotionReport.Snap("mark-" + state.Name, bar.Pixels(bar.logo));
                await Task.Delay(170);
                using var second = MotionReport.Snap(null, bar.Pixels(bar.logo));
                int moved = MotionReport.Difference(first, second);
                if (state == MarkState.Error) Checks.Check(moved == 0, "An error holds the mark perfectly still");
                else if (moved == 0) throw new Exception($"The mark does not move while {state.Name}");
                else seen.Add(state.Name);
            }
            Checks.Check(seen.Count == 6, "The mark moves while " + string.Join(", ", seen));
            bar.logo.Level = 0;

            // Review and retry come from what the assistant is doing, not from a switch.
            bar.worker.Status = "Reconnecting…";
            bar.Refresh();
            Checks.Check(bar.logo.Shown == MarkState.Retrying && bar.status.IsVisible, "A reconnect shows the hesitant retry rhythm and its status");
            bar.worker.Status = "";
            bar.review.Visibility = Visibility.Visible;
            await Task.Delay(50);
            Checks.Check(bar.logo.Shown == MarkState.Review, "Waiting for review calms the mark");
            bar.review.Visibility = Visibility.Collapsed;
            await Task.Delay(600);
            Checks.Check(bar.logo.Shown == MarkState.Idle && !bar.status.IsVisible, "The mark returns home when nothing is pending");
        }
        finally
        {
            bar.Finish();
            backdrop.Close();
        }
    }

    [Check(Order = 102)]
    static async Task ReducedMotionShowsEachChangeAtOnce()
    {
        var bar = await Opened();
        SetReduce(true);
        try
        {
            await Task.Delay(120);
            using (var first = MotionReport.Snap(null, bar.Pixels(bar.logo)))
            {
                await Task.Delay(200);
                using var second = MotionReport.Snap(null, bar.Pixels(bar.logo));
                Checks.Check(MotionReport.Difference(first, second) == 0, "Reduced motion: the mark rests");
            }
            bar.SetExpanded(true);
            Checks.Check(bar.logoScale.ScaleX == 1 && bar.fieldScale.ScaleX == 1 && bar.composer.IsVisible, "Reduced motion: the mark keeps its size and the field takes its place at once");
            await Task.Delay(200);
            Checks.Check(bar.composer.Opacity == 1 && bar.draft.IsKeyboardFocused, "Reduced motion: the field fades in within a tenth of a second");
            bar.SetExpanded(false);
            await Task.Delay(200);
            Checks.Check(!bar.composer.IsVisible && bar.logoScale.ScaleX == 1, "Reduced motion: the field folds without sliding");

            var screen = bar.desktop.Screen;
            bar.desktop.Show(new("click", "", .5, .5), null);
            var windows = bar.desktop.GuideWindows;
            double scale = VisualTreeHelper.GetDpi(bar).DpiScaleX;
            double tip = windows.Length == 1 ? windows[0].Pixels.MinX + FlightWindows.PointerReach * scale : double.NaN;
            Checks.Check(Math.Abs(tip - (screen.Left + screen.Width * .5)) <= 2, "Reduced motion: the pointer is at its target without a flight");
            await Task.Delay(150);
            MotionReport.Snap("reduced-click", bar.Around(.5, .5, 60)).Dispose();
            bar.desktop.Clear();
            Checks.Check(bar.desktop.GuideWindows.Length == 0, "Reduced motion: a dismissed pointer is gone at once");
        }
        finally
        {
            SetReduce(null);
            bar.Finish();
        }
        Checks.Check(Animate == (Environment.GetCommandLineArgs().Contains("--animate") || SystemParameters.ClientAreaAnimation),
            "Motion follows the Windows animation setting again");
    }

    [Check(Order = 103)]
    static async Task HoverDragMinimizeAndQuit()
    {
        var bar = await Opened();
        try
        {
            bar.Hover(true);
            await Task.Delay(220);
            Checks.Check(Math.Abs(bar.hover.ScaleX - Motion.HoverScale) < .001, "Hovering lifts the mark by four percent");
            bar.Hover(false);
            await Task.Delay(220);
            Checks.Check(bar.hover.ScaleX == 1, "Leaving the mark sets it down");

            double scale = VisualTreeHelper.GetDpi(bar).DpiScaleX;
            var area = Forms.Screen.FromRectangle(bar.desktop.Screen).WorkingArea;
            double home = bar.Left + bar.Width / 2, top = bar.Top;
            // Drag the mark along the top edge in small steps, the way a hand does.
            var pacing = FramePacing.Start("drag");
            for (int step = 1; step <= 40; step++)
            {
                bar.Actions.OnDrag!(new CGSize(-step * 40, step % 3), false);
                await Task.Delay(15);
            }
            bar.Actions.OnDrag!(new CGSize(-1600, 0), true);
            MotionReport.Add(pacing.Stop());
            double left = area.Left / scale + CompactWidth / 2 + 14;
            Checks.Check(bar.dock is PanelDock.TopLeft && Math.Abs(bar.Left + bar.Width / 2 - left) <= 1 && Math.Abs(bar.Top - (area.Top / scale + 2)) <= 1,
                "A drag to the corner snaps the mark to the top left of the work area");
            MotionReport.Snap("docked-left", new(area.Left, area.Top, (int)(260 * scale), (int)(130 * scale))).Dispose();
            bar.Actions.OnDrag!(new CGSize(300, 260), true);
            Checks.Check(bar.dock is PanelDock.Custom && bar.Top > top + 200, "A drag into the desktop leaves the mark where it was dropped");
            bar.ArrangeAgents();
            Checks.Check(bar.dock is PanelDock.Custom && bar.Top > top + 200, "A dropped mark stays put when the bar is arranged again");
            var items = new ContextMenu();
            bar.FillMarkMenu(items);
            var titles = items.Items.OfType<MenuItem>().Select(item => (string)item.Header).ToList();
            Checks.Check(titles.Contains("Reset Position") && titles.Contains("Start Listening") && titles.Contains("Minimize") &&
                titles.Contains("Manage Models…") && titles.Contains("Voice Settings…") && titles[^1] == "Quit Doom's Magic" &&
                !titles.Contains("Send Feedback…") && !titles.Contains("Stop All") && !titles.Contains("Fold Command Field"),
                "The mark's menu offers what applies: " + string.Join(", ", titles));
            bar.Actions.OnResetPosition!();
            Checks.Check(bar.dock == null && Math.Abs(bar.Left + bar.Width / 2 - home) <= 1 && bar.Top == top, "Reset Position returns the mark to the top center");

            // Minimize hides the mark and leaves the draft and the task alone.
            bar.draft.Text = "Press New Game";
            bar.worker.Prompt = "Play 2048 autonomously";
            bar.Actions.OnMinimize!();
            Checks.Check(!bar.IsVisible && bar.draft.Text == "Press New Game" && bar.worker.Prompt == "Play 2048 autonomously",
                "Minimize hides the mark without touching the draft or the task");
            bar.Open(expand: false);
            await Task.Delay(500);
            Checks.Check(bar.IsVisible && bar.root.Opacity == 1 && bar.appear.ScaleX == 1, "Invoking again brings the mark back at full size");

            // The close button puts a lone, folded mark away through the same hook.
            bool minimized = false;
            bar.Actions = new ControlActions(onMinimize: () => minimized = true);
            bar.close.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Checks.Check(minimized && bar.IsVisible && (string)bar.close.ToolTip == "Minimize Doom's Magic", "The close button minimizes a lone mark");
            bar.SetExpanded(true);
            bar.close.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Checks.Check(!bar.expanded && bar.IsVisible, "With the field open the close button folds it first");
            await Task.Delay(400);

            bool feedback = false, quit = false;
            bar.Actions = new ControlActions(onSendFeedback: () => feedback = true, onQuit: () => quit = true);
            bar.FillMarkMenu(items);
            foreach (var item in items.Items.OfType<MenuItem>().Where(item => (string)item.Header is "Send Feedback…" or "Quit Doom's Magic"))
                item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Checks.Check(feedback && quit, "Send Feedback appears only with its hook, and Quit goes through the session's quit");
        }
        finally { bar.Finish(); }
    }

    // The session half of TestFoldAndMinimizePreserveIndependentMicAndTaskState.
    [Check(Order = 104)]
    static async Task FoldingKeepsTheDraftTheMicrophoneAndTheTask()
    {
        var bar = await Opened();
        try
        {
            bar.mic = new CancellationTokenSource();
            bar.SetExpanded(true);
            bar.draft.Text = "Press New Game";
            bar.worker.Prompt = "Play 2048 autonomously";
            bar.worker.Status = "Clicking New Game";
            bar.Refresh();
            await Task.Delay(450);
            bar.SetExpanded(false);
            await Task.Delay(450);
            Checks.Check(!bar.expanded && bar.mic != null && bar.draft.Text == "Press New Game" &&
                bar.worker.Prompt == "Play 2048 autonomously" && bar.worker.Status == "Clicking New Game" &&
                bar.badge.Text == "Clicking New Game" && bar.status.IsVisible,
                "Folding keeps the draft, the microphone and the task");
            MotionReport.Snap("progress", bar.Pixels()).Dispose();
        }
        finally
        {
            bar.mic = null;
            bar.Finish();
        }
    }

    // The hosting half of TestControlsAndMotionBaselineSignaturesRenderCleanly.
    [Check(Order = 105)]
    static async Task ControlsMarkImageAndFlightRender()
    {
        var image = Mark.MenuImage();
        var pixels = new byte[image.PixelWidth * image.PixelHeight * 4];
        image.CopyPixels(pixels, image.PixelWidth * 4, 0);
        int solid = 0, clear = 0;
        for (int i = 3; i < pixels.Length; i += 4) { if (pixels[i] > 250) solid++; else if (pixels[i] == 0) clear++; }
        using (var file = File.Create(Path.Combine(MotionReport.Folder, "motion-mark-image.png")))
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            encoder.Save(file);
        }
        Checks.Check(image.PixelWidth == 54 && image.PixelHeight == 54 && solid > 200 && clear > 800, "The mark renders as a still image for a menu or tray");

        var arrow = Desktop.Arrow();
        arrow.Measure(new Size(40, 40));
        Checks.Check(arrow.DesiredSize.Width == 19 && !arrow.IsHitTestVisible, "A resting pointer is 19 units and never takes the mouse");

        // Two assistants each fly their own pointer. Changing one target leaves the other alone.
        var screen = Forms.Screen.PrimaryScreen!.Bounds;
        var first = new Desktop { Screen = screen, WorkerLabel = "W1" };
        var second = first.Fork();
        first.Show(new("click", "New Game", .25, .30), null);
        second.Show(new("point", "Clock hand", .75, .60), null);
        await Task.Delay(1300);
        MotionReport.Snap("two-pointers", new(screen.Left, screen.Top + screen.Height / 5, screen.Width, screen.Height * 3 / 5)).Dispose();
        var a = first.GuideWindows;
        var b = second.GuideWindows;
        Checks.Check(a.Length == 1 && b.Length == 2 && a[0].Handle != b[0].Handle && a[0].Pixels.MidX < screen.Left + screen.Width * .4 &&
            b[0].Pixels.MidX > screen.Left + screen.Width * .6 && a[0].Pixels.Width > b[0].Pixels.Width,
            "Two assistants fly separate pointers, and a named one carries its label");
        first.Show(new("click", "", .5, .5), null);
        await Task.Delay(1100);
        Checks.Check(first.Cursor.Flight!.Origin == new CGPoint(Math.Min(first.Cursor.AvailableSize.Width - 1, first.Cursor.AvailableSize.Width * .25),
            first.Cursor.AvailableSize.Height * .30) && second.GuideWindows[0].Pixels == b[0].Pixels,
            "A changed target starts from the previous one and leaves the other pointer alone");
        first.Clear();
        Checks.Check(!first.Guiding && second.Guiding, "Clearing one pointer leaves the other");
        second.Clear();
        await Task.Delay(260);
        MotionReport.Save();
    }

    // Model replies arrive on background threads and the microphone delivers a level thirty
    // times a second. Neither may hold up the mark.
    [Check(Order = 106)]
    static async Task PacingHoldsWhileTheModelAndMicrophoneWork()
    {
        var bar = await Opened();
        using var stop = new CancellationTokenSource();
        var voice = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        try
        {
            // Stand-ins for reply decoding and audio analysis, one thread each.
            var load = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
            {
                var text = new StringBuilder();
                while (!stop.IsCancellationRequested)
                {
                    text.Clear();
                    for (int i = 0; i < 400; i++) text.Append("{\"action\":\"point\",\"x\":0.5,\"y\":0.2,\"message\":\"Here\"}\n");
                    foreach (string line in text.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)) JsonNode.Parse(line);
                    Thread.Sleep(2);
                }
            })).ToArray();
            var spoken = Stopwatch.StartNew();
            int ticks = 0;
            voice.Tick += (_, _) =>
            {
                bar.logo.Level = Math.Abs(Math.Sin(spoken.Elapsed.TotalSeconds * 7)) * .8;
                // Progress text changes a few times a second while a task runs.
                if (++ticks % 8 != 0) return;
                bar.worker.Status = "Step " + ticks / 8;
                bar.Refresh();
            };
            bar.mic = new CancellationTokenSource();
            bar.Refresh();
            voice.Start();
            MotionReport.Add(await FramePacing.Measure("listen and think under load", 2.5));
            MotionReport.Add(await FramePacing.Measure("pointer flight under load", 1.1,
                () => bar.desktop.Show(new("click", "", .4, .55)), 3, bar.desktop.Clear));
            MotionReport.Add(await FramePacing.Measure("fold and unfold under load", 0.45,
                () => bar.SetExpanded(!bar.expanded), 4));
            Checks.Check(bar.logo.Metrics.Frames > 100, FormattableString.Invariant(
                $"The mark kept its own clock under load: {bar.logo.Metrics.Frames} frames, average {bar.logo.Metrics.AverageDelta * 1000:F1} ms, slow {bar.logo.Metrics.DroppedFrames}"));
            stop.Cancel();
            await Task.WhenAny(Task.WhenAll(load), Task.Delay(2000));
        }
        finally
        {
            stop.Cancel();
            voice.Stop();
            bar.mic = null;
            bar.worker.Status = "";
            bar.Finish();
        }
    }
}
#endif
