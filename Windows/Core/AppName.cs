using System.Text.RegularExpressions;

namespace DoomsMagic;

/// The app's name as people say it, in every way speech recognition writes it.
static class AppName
{
    public static readonly string[] Spoken = { "doom's magic", "doom\u2019s magic", "dooms magic", "doom magic", "doomsmagic" };
    public const string Pattern = @"doom['\u2019]?s?[ -]?magic";
    static readonly Regex written = new(@"\b" + Pattern + @"\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// The text with the name written as one word, for lists that compare word by word.
    public static string Folded(string text) => written.Replace(text, "doomsmagic");
}
