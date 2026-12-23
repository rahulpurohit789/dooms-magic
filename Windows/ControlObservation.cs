using System.Windows.Automation;

namespace DoomsMagic;

/// Observe a small set of local changes without taking a screenshot or
/// forwarding the contents of a UI Automation tree to a model.
sealed record ControlObservation
{
    readonly int app;
    readonly AppWindowState? window;
    readonly string? value;
    readonly bool? enabled;
    readonly bool? expanded;
    readonly bool? selected;

    ControlObservation(int app, AppWindowState? window, string? value, bool? enabled, bool? expanded, bool? selected)
    {
        this.app = app; this.window = window; this.value = value;
        this.enabled = enabled; this.expanded = expanded; this.selected = selected;
    }

    /// Reads the state of a control beside the front app and its window. The value is the
    /// checked state of a toggle. The text of a field is never read.
    public static async Task<ControlObservation> Capture(NativeControl control, Workspace workspace,
        CancellationToken token = default)
    {
        int app = workspace.Front;
        var window = workspace.Windows.FirstOrDefault(item => item.Pid == workspace.Front);
        (string? Value, bool? Enabled, bool? Expanded, bool? Selected) state = default;
        try
        {
            state = await Desktop.Bounded(() =>
            {
                var element = control.Element;
                string? value = null;
                bool? enabled = null, expanded = null, selected = null;
                try
                {
                    enabled = element.Current.IsEnabled;
                    if (element.TryGetCurrentPattern(TogglePattern.Pattern, out object toggle))
                        value = ((TogglePattern)toggle).Current.ToggleState.ToString();
                    if (element.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out object expand))
                        expanded = ((ExpandCollapsePattern)expand).Current.ExpandCollapseState == ExpandCollapseState.Expanded;
                    if (element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object selection))
                        selected = ((SelectionItemPattern)selection).Current.IsSelected;
                }
                catch (Exception e) when (e is ElementNotAvailableException or InvalidOperationException
                    or System.Runtime.InteropServices.COMException) { }
                return (value, enabled, expanded, selected);
            }, token, 300);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception) { }
        return new(app, window, state.Value, state.Enabled, state.Expanded, state.Selected);
    }
}
