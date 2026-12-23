namespace DoomsMagic;

// The part of first-run setup that needs no window: what is remembered between launches.
sealed partial class AccessSetup
{
    public const string CompletedKey = "finishedAccessSetup";
    public const string AutomaticKey = "automaticDesktopActions";

    public static bool NeedsSetup(UserDefaults? defaults = null) =>
        !(defaults ?? UserDefaults.Standard).Bool(CompletedKey);

    /// Automatic desktop approval is its own choice. It starts off and no grant turns it on.
    public static bool Automatic(UserDefaults? defaults = null) =>
        (defaults ?? UserDefaults.Standard).Bool(AutomaticKey);
}
