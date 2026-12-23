namespace DoomsMagic;

/// Shows one file selected in File Explorer. The Windows half asks the shell, which reuses a window
/// that already shows the folder, and otherwise starts File Explorer with these arguments.
static partial class FileReveal
{
    /// The arguments that open the folder of a file in File Explorer with the file selected. The path is
    /// quoted inside the one argument, so spaces and commas in it are kept.
    public static string ExplorerArguments(string path) => $"/select,\"{path.Trim('"')}\"";
}
