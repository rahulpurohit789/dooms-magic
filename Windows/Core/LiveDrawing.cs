namespace DoomsMagic;

enum LiveDrawingKind { Diagram, Clock }

/// A drawing an assistant keeps on screen while it changes: the live diagram or the vector clock.
/// The diagram is laid out as the same scene its PNG export paints, and the clock from the same
/// objects its SVG file is written from, so the window and the saved file show the same thing.
sealed record LiveDrawing(LiveDrawingKind Kind, string Title, VisualScene Scene)
{
    public static LiveDrawing Diagram(LiveDiagram diagram) =>
        new(LiveDrawingKind.Diagram, diagram.Title, new DiagramArt(diagram).Scene());

    public static LiveDrawing Clock(VectorDocument document) =>
        new(LiveDrawingKind.Clock, document.DisplayTitle, new VectorArt(document.State).Scene());

    /// What a conversation tool request leaves on screen: the diagram once it starts and after each
    /// addition, revision or stop, and the vector document after each edit once something is drawn on it.
    /// An export only writes a file, so it shows nothing new.
    public static LiveDrawing? After(ConversationTool tool, Worker worker) => tool switch
    {
        ConversationTool.Visual { Intent: VisualIntent.StartLiveDiagram or VisualIntent.AddDiagramTopic
            or VisualIntent.ReviseDiagramTopic or VisualIntent.StopLiveDiagram } => Diagram(worker.Visual.Diagram),
        ConversationTool.Editing when worker.HasEditor && worker.Editor.ActiveDomain == EditingDomain.Vector &&
            (worker.Editor.Vector.State.Objects.Count > 0 || worker.Tools.Shown(LiveDrawingKind.Clock) != null) =>
            Clock(worker.Editor.Vector),
        _ => null
    };
}

/// The vector document laid out as shapes: one per object, in the order and at the places its SVG file has them.
sealed record VectorArt(VectorDocumentState State) : VisualArt
{
    public VisualScene Scene()
    {
        static ScenePaint? Paint(string hex) => Hex.TryParse(hex, out _) ? new(hex) : null;
        static SceneStroke? Line(string hex, double width) => width > 0 && Hex.TryParse(hex, out _) ? new(hex, width, Round: true) : null;
        var items = new List<SceneItem> { new SceneBox(new(0, 0, State.Width, State.Height), Fill: new("#FFFFFF"), Id: "background") };
        foreach (var item in State.Objects)
        {
            double radius = item.Radius ?? 0;
            items.Add(item.Kind switch
            {
                VectorObjectKind.Circle => new SceneOval(new(item.X - radius, item.Y - radius, radius * 2, radius * 2),
                    Paint(item.Fill), Line(item.Stroke, item.StrokeWidth), item.Id),
                VectorObjectKind.Line => new SceneLine(new CGPoint[] { new(item.X, item.Y), new(item.X2 ?? item.X, item.Y2 ?? item.Y) },
                    Stroke: Line(item.Stroke, item.StrokeWidth), Id: item.Id),
                // The file centres each numeral on its point with a 36 point font.
                _ => new SceneText(item.Text ?? "", new(item.X - 40, item.Y - 26, 80, 52), 36, 400,
                    Hex.TryParse(item.Fill, out _) ? item.Fill : "#000000", Align: SceneAlign.Center, Centered: true, Id: item.Id)
            });
        }
        return new(new(State.Width, State.Height), items);
    }
}

partial class Tools
{
    IReadOnlyList<LiveDrawing> drawings = Array.Empty<LiveDrawing>();
    (Step? Output, string Context) beforeDrawing;

    /// The drawings this assistant shows, one of each kind, the latest last.
    public IReadOnlyList<LiveDrawing> Drawings => drawings;

    public LiveDrawing? Shown(LiveDrawingKind kind) => drawings.FirstOrDefault(drawing => drawing.Kind == kind);

    /// The drawing “open that on the other screen” moves: the latest one, unless a chart, note,
    /// calculation or answer was kept after it.
    public LiveDrawing? LastDrawing =>
        drawings.Count > 0 && ReferenceEquals(LastOutput, beforeDrawing.Output) && Context == beforeDrawing.Context ? drawings[^1] : null;

    /// Shows a drawing in this assistant's window for its kind. A revision replaces the one shown before.
    public void Show(LiveDrawing? drawing, Desktop display)
    {
        if (drawing == null) return;
        drawings = drawings.Where(shown => shown.Kind != drawing.Kind).Append(drawing).ToList();
        beforeDrawing = (LastOutput, Context);
        Present(drawing, display);
    }

    // The window belongs to the Windows half. Without it this does nothing.
    partial void Present(LiveDrawing drawing, Desktop display);
}
