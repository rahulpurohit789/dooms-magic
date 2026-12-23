using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace DoomsMagic;

// The window half of the side desk: a panel that never takes focus, the keyboard,
// the clipboard or the pointer away from the display the person is working on.
sealed partial class SideDesk
{
    Window? panel;
    readonly Desktop pointer=new();

    public SideDesk(Forms.Screen display) : this(SystemDisplays.Display(display)) { }

    /// The request without its placement words, or nothing when it does not name another display.
    public static string? Request(string words)
    {
        var request=new DisplayRequest(words);
        return request.Secondary ? request.Prompt : null;
    }
    public static Step? Note(string words,Step? previous)=>DisplayRequest.Note(words,previous);

    partial void ScreenMatches(DisplayDescriptor descriptor,ref bool matches)
    {
        var display=descriptor.Desktop;
        matches=SystemDisplays.Screen(display) is { } screen && SystemDisplays.Area(screen.Bounds)==display.Bounds;
    }

    partial void OrderOut()
    {
        var window=panel;
        panel=null;
        window?.Close();
        pointer.Clear();
    }

    partial void Present(Step content,object? image,DisplayDescriptor descriptor)
    {
        var frame=PanelFrame(descriptor);
        double scale=descriptor.Scale;
        if (panel==null)
        {
            var created=new Window { ShowActivated=false,ShowInTaskbar=false,WindowStyle=WindowStyle.None,
                ResizeMode=ResizeMode.NoResize,AllowsTransparency=true,Background=Brushes.Transparent,Topmost=true,
                Focusable=false,WindowStartupLocation=WindowStartupLocation.Manual };
            created.Closed+=(_,_)=>{ if (panel==created) { panel=null; IsOpen=false; pointer.Clear(); } };
            created.SourceInitialized+=(_,_)=>Desktop.NoActivate(new WindowInteropHelper(created).Handle);
            panel=created;
        }
        var window=panel;
        window.Width=frame.Width/scale;
        window.Height=frame.Height/scale;
        window.Left=frame.X/scale;
        window.Top=frame.Y/scale;
        var view=new DockPanel {Margin=new(28)};
        var heading=new DockPanel {Margin=new(0,0,0,22)};
        var close=Glyph("",Close,"Close second display window");
        close.Focusable=false;
        DockPanel.SetDock(close,Dock.Right);
        heading.Children.Add(close);
        heading.Children.Add(new Mark(32));
        heading.Children.Add(new TextBlock {Text=content.Title??"Doom's Magic",FontSize=20,Margin=new(12,1,0,0),
            FontWeight=FontWeights.SemiBold,TextTrimming=TextTrimming.CharacterEllipsis});
        DockPanel.SetDock(heading,Dock.Top);
        view.Children.Add(heading);
        var picture=image as ImageSource ?? (content.Action is "bar" or "pie" or "donut" ? Tools.Render(content) : null);
        if (picture!=null) view.Children.Add(new Image {Source=picture});
        else view.Children.Add(new ScrollViewer {Content=new TextBlock {Text=content.Text,TextWrapping=TextWrapping.Wrap,
            FontSize=24,LineHeight=34},VerticalScrollBarVisibility=ScrollBarVisibility.Auto,Focusable=false});
        window.Content=new Border {Child=view,Background=Brushes.White,CornerRadius=new(24)};
        window.Show();
        // Place the panel in the pixels of its own display, whatever scale the other displays use.
        nint handle=new WindowInteropHelper(window).Handle;
        const uint noZOrder=0x0004,noActivate=0x0010;
        SetWindowPos(handle,0,(int)Math.Round(frame.X),(int)Math.Round(frame.Y),
            (int)Math.Round(frame.Width),(int)Math.Round(frame.Height),noZOrder|noActivate);
        var move=new TranslateTransform();
        view.RenderTransform=move;
        Ease(move,TranslateTransform.YProperty,16,0,300);
        var bounds=descriptor.Bounds;
        pointer.Screen=new((int)bounds.X,(int)bounds.Y,(int)bounds.Width,(int)bounds.Height);
        pointer.Show(new("point","",.73,.25));
    }

    [DllImport("user32")] static extern bool SetWindowPos(nint window,nint after,int x,int y,int width,int height,uint flags);

#if DEBUG
    [StructLayout(LayoutKind.Sequential)] struct Edges { public int Left,Top,Right,Bottom; }
    [DllImport("user32")] static extern bool GetWindowRect(nint window,out Edges edges);
    [DllImport("user32")] static extern int GetWindowLong(nint window,int index);

    sealed class Scripted : DisplayTopologyProviding
    {
        public DisplayTopology? Topology;
        public DisplayTopology CurrentTopology()=>Topology??DisplayTopology.Current();
    }

    /// Keeps a picture of the panel with the check report.
    static void Snap(Window window,string name)
    {
        if (window.Content is not FrameworkElement view) return;
        window.UpdateLayout();
        int width=(int)Math.Ceiling(view.ActualWidth),height=(int)Math.Ceiling(view.ActualHeight);
        if (width<=0 || height<=0) return;
        var visual=new DrawingVisual();
        using (var context=visual.RenderOpen())
        {
            context.DrawRectangle(Brushes.Gainsboro,null,new Rect(0,0,width,height));
            context.DrawRectangle(new VisualBrush(view),null,new Rect(0,0,width,height));
        }
        var bitmap=new System.Windows.Media.Imaging.RenderTargetBitmap(width,height,96,96,PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder=new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        string folder=Path.Combine(Environment.CurrentDirectory,"artifacts");
        Directory.CreateDirectory(folder);
        using var file=File.Create(Path.Combine(folder,name+".png"));
        encoder.Save(file);
    }

    [Check]
    static async Task SidePanelKeepsFocusCursorAndContentAcrossDisplayChanges()
    {
        var topology=DisplayTopology.Current();
        var host=SystemDisplays.Host();
        // With one display the panel is exercised on that display. A real second display is used when present.
        var resolution=DisplayRequest.ResolveSecondary(host,topology,allowSingleDisplayFallback:true);
        if (resolution.IsFallback) Checks.Skip("Drawing on a real second display needs a second display");
        var target=resolution.Display;
        var descriptor=topology.Descriptor(target.Id)!;
        var provider=new Scripted();
        var control=new HumanControlCoordinator(secureInputCheck:()=>false);
        var side=new SideDesk(target,provider);
        var cursor=Forms.Cursor.Position;
        nint foreground=Desktop.Foreground();
        var note=new Step("document",Title:"Notes",Text:"Launch at noon");
        try
        {
            side.Show(note,host:resolution.IsFallback ? null : host,control:control);
            await Task.Delay(350);
            nint handle=new WindowInteropHelper(side.panel!).Handle;
            Checks.Check(side.IsOpen && side.panel!.IsVisible && side.LastFocusCheck?.Preserved==true &&
                Desktop.Foreground()==foreground && Forms.Cursor.Position==cursor && !side.panel.IsActive,
                "The side panel opens without taking focus, the active window or the cursor");
            Checks.Check((GetWindowLong(handle,-20)&0x08000000)!=0,"The side panel can never become the active window");
            GetWindowRect(handle,out var edges);
            var placed=new CGRect(edges.Left,edges.Top,edges.Right-edges.Left,edges.Bottom-edges.Top);
            var expected=PanelFrame(descriptor);
            Checks.Check(descriptor.VisibleFrame.Contains(placed.InsetBy(2,2)) &&
                Math.Abs(placed.MidX-expected.MidX)<=2 && Math.Abs(placed.MidY-expected.MidY)<=2,
                $"The side panel is centered inside its display's work area at {descriptor.Scale:0.##}× scale");
            Snap(side.panel!,"sidedesk-note");
            string folder=Path.Combine(Environment.CurrentDirectory,"artifacts");
            File.WriteAllLines(Path.Combine(folder,"sidedesk-placement.txt"),new[]
            {
                $"display {descriptor.Id} \"{descriptor.Name}\" work area {descriptor.VisibleFrame.X},{descriptor.VisibleFrame.Y} {descriptor.VisibleFrame.Width}x{descriptor.VisibleFrame.Height} scale {descriptor.Scale:0.##}",
                $"panel expected {expected.X},{expected.Y} {expected.Width}x{expected.Height}",
                $"panel placed {placed.X},{placed.Y} {placed.Width}x{placed.Height}",
                $"second display {(resolution.IsFallback ? "absent, drawn on the main display" : "present")}",
                $"focus preserved {side.LastFocusCheck?.Preserved} cursor unchanged {Forms.Cursor.Position==cursor}"
            });
            var chart=Tools.Data(new Step("bar",Labels:new[]{"May","June"},Values:new[]{32d,45d}),null);
            side.Show(chart,host:resolution.IsFallback ? null : host,control:control);
            await Task.Delay(350);
            Checks.Check(side.IsOpen && side.LastContent==chart && Desktop.Foreground()==foreground && Forms.Cursor.Position==cursor,
                "A chart replaces the note in the same panel without taking focus");
            Snap(side.panel!,"sidedesk-chart");
            side.Show(note,host:resolution.IsFallback ? null : host,control:control);
            Checks.Check(control.Owner is ControlOwner.Idle && control.LastContention==null &&
                control.ObserveHumanTyping(host.Id)==null,
                "Drawing on the side panel never claims the shared pointer or keyboard");

            // The display disappears: the window closes and the content waits for a retry.
            var seen=new List<SideDeskTopologyEvent>();
            side.ObserveDisplayChanges(host,seen.Add);
            provider.Topology=new(topology.Displays.Where(d=>d.Id!=target.Id || resolution.IsFallback)
                .Select(d=>d.Id==target.Id ? new DisplayDescriptor(d.Id,d.Bounds,d.Frame,d.VisibleFrame,d.IsMain,d.IsBuiltin,
                    true,null,true,d.Name,d.Scale) : d));
            DisplayTopology.NotifyScreenParametersChanged();
            Checks.Check(seen.Count==1 && seen[0] is SideDeskTopologyEvent.Disconnected {PreservedContent:true}
                or SideDeskTopologyEvent.BecameMirrored {PreservedContent:true} or SideDeskTopologyEvent.Invalid {PreservedContent:true} &&
                !side.IsOpen && side.panel==null && side.LastContent==note,
                "A display that disconnects or becomes mirrored closes the panel and keeps its content");
            string issue="";
            try { side.Show(note,host:host); } catch (UserIssue e) { issue=e.Message; }
            Checks.Check(issue.Length>0 && !side.IsOpen,"Nothing is drawn while the display is unavailable: "+issue);

            // The display returns and the same content opens again.
            provider.Topology=null;
            side.Show(side.LastContent!,host:resolution.IsFallback ? null : host);
            await Task.Delay(200);
            Checks.Check(side.IsOpen && side.panel!=null && Desktop.Foreground()==foreground && Forms.Cursor.Position==cursor,
                "The content opens again after the display returns, still without taking focus");
            var payload=side.HandoffToPrimary();
            Checks.Check(payload?.Content==note && !side.IsOpen && side.panel==null,
                "Handing back to the main display closes the panel and returns its content");
        }
        finally { side.Close(); }
    }
#endif
}
