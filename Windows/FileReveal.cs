using System.ComponentModel;
using System.Runtime.InteropServices;

namespace DoomsMagic;

static partial class FileReveal
{
    [DllImport("shell32", CharSet = CharSet.Unicode)]
    static extern int SHParseDisplayName(string name, nint context, out nint item, uint wanted, out uint attributes);
    [DllImport("shell32")] static extern int SHOpenFolderAndSelectItems(nint folder, uint count, nint[]? items, uint flags);
    [DllImport("shell32")] static extern void ILFree(nint item);

    /// Selects the file in File Explorer, in the window that already shows its folder when there is one.
    public static void Select(string path)
    {
        string full = Path.GetFullPath(path);
        if (!File.Exists(full)) throw new UserIssue($"{Path.GetFileName(full)} is no longer in its folder.");
        // The shell's own calls want the interface thread.
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA && Application.Current?.Dispatcher is { } dispatcher)
        {
            dispatcher.Invoke(() => Select(full));
            return;
        }
        if (SHParseDisplayName(full, 0, out nint item, 0, out _) == 0)
            try { if (SHOpenFolderAndSelectItems(item, 0, null, 0) == 0) return; }
            finally { ILFree(item); }
        var explorer = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
            { Arguments = ExplorerArguments(full) };
        try { Process.Start(explorer)?.Dispose(); }
        catch (Win32Exception e) { throw new UserIssue($"Could not show {Path.GetFileName(full)} in File Explorer.", e); }
    }

    [DllImport("user32")] static extern nint GetForegroundWindow();
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetClassName(nint window, StringBuilder name, int count);

    /// The File Explorer window in front, once one is there, or nothing after a second.
    public static async Task<nint> Shown(CancellationToken token)
    {
        for (int i = 0; i < 40; i++)
        {
            nint front = GetForegroundWindow();
            var name = new StringBuilder(64);
            if (front != 0 && GetClassName(front, name, name.Capacity) > 0 && name.ToString() == "CabinetWClass") return front;
            await Task.Delay(25, token);
        }
        return 0;
    }
}
