global using Xunit;
using System.Runtime.CompilerServices;

namespace DoomsMagic;

static class TestSetup
{
    // Keep test runs away from the real profile folder and saved settings.
    [ModuleInitializer]
    internal static void Isolate()
    {
        AppPaths.Data = Path.Combine(Path.GetTempPath(), "doomsmagic-tests-" + Guid.NewGuid().ToString("N"));
        UserDefaults.Standard = new UserDefaults();
        ProductivityTools.DefaultFolder = Path.Combine(AppPaths.Data, "Productivity home");
    }
}
