using System.Globalization;

namespace DoomsMagic;

/// A language and region by identifier, such as en-US or zh-Hans-CN. The identifier is kept as written.
readonly record struct Locale(string Identifier)
{
    public static Locale Current =>
        new(CultureInfo.CurrentCulture.Name is { Length: > 0 } name ? name : "en-US");

    /// The language subtag in lowercase, such as zh for zh-Hans-CN.
    public string? LanguageCode
    {
        get
        {
            string first = Identifier.Split('-', '_')[0];
            return first.Length is >= 2 and <= 8 && first.All(char.IsAsciiLetter) ? first.ToLowerInvariant() : null;
        }
    }

    public override string ToString() => Identifier;
}
