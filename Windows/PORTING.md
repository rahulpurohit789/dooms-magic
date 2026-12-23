# Porting Doom's Magic features to Windows

The Mac app in `Sources/DoomsMagic` is the reference. The Windows app in this folder follows it file by file, so a feature that exists on the Mac can be found, compared and tested the same way here.

## Layout

| Folder | What lives there | Where it runs |
| --- | --- | --- |
| `Core/` | Platform-neutral logic: parsers, policies, planners, stores, models. No WPF, Windows Forms, Win32 or audio libraries. | Compiled into the app and into the tests. |
| `*.cs` beside the project | The Windows half: WPF views, UI Automation, input, capture, audio, windows and overlays. | Windows only. |
| `Tests/` | xunit tests for everything in `Core/`. | Linux, macOS and Windows. |
| `Checks.cs` and `[Check]` methods | Checks that need a real desktop: windows, focus, UI Automation, capture, animation. | Inside the app on Windows with `--test`. |

## Build and test

Any system with the .NET 8 SDK from Microsoft can compile the app and run the Core tests. The app itself only runs on Windows.

```sh
dotnet test Windows/Tests
dotnet build Windows/DoomsMagic.csproj
```

On Windows, from this folder:

```powershell
dotnet build DoomsMagic.csproj
.\bin\Debug\net8.0-windows\win-x64\DoomsMagic.exe --test "$PWD\checks.txt" --animate
Get-Content .\checks.txt
```

The same two steps run for every push in `.github/workflows/windows.yml`.

## Rules for a port

1. **One Swift file becomes one C# file with the same name.** `IntentPlanner.swift` becomes `Core/IntentPlanner.cs` when it is pure logic. Platform code keeps the name beside the project, for example `SoundMonitor.cs`. When a Swift file mixes both, the logic goes to `Core/` and the platform half implements a small interface declared there.
2. **Keep the names.** Types keep their Swift names. Members keep their names in PascalCase. Enum cases become PascalCase members. This is what lets call sites be compared with the Mac sources.
3. **Keep the behavior and the words.** Grammars, limits, timings, status texts and error messages match the Mac sources. Only platform words change: Command becomes Ctrl, Mac becomes Windows, System Settings becomes Settings.
4. **Port the tests with the code.** Every XCTest file becomes an xunit file under `Tests/` with the same test names. Behavior that needs a desktop gets a `[Check]` method next to the feature instead.
5. **Core stays neutral.** If a file in `Core/` does not compile in `Tests/`, it does not belong in `Core/`. Never give a Core type the name of a WPF or Windows Forms type such as Point, Rect, Size, Color, Path, Window, Control, Timeline or Clock, because the app would silently pick the wrong one.
6. **No shared helpers by accident.** Extension methods live only in `Core/Foundation.cs`. A helper a file needs stays private to its type. A Swift `private` or `fileprivate` type becomes a C# `file` type or a nested private type.
7. **Safety does not get ported away.** One input lane for the whole desktop. Check the target again right before input. Review before anything consequential. Drafts stay drafts. Keys stay in Credential Manager and never reach a file, a log or a prompt.

## Names that differ

Some Mac names would collide with .NET or with code that already exists here. These are the Windows names.

| Mac | Windows |
| --- | --- |
| `Action`, `Action.Kind` | `Step`, with the kind as the `Action` text: point, highlight, click, scroll, type, key, done |
| `UserIssue` | `UserIssue` (an exception) |
| `Settings`, `ModelProfile` | `Profile` |
| `Provider` enum | `Profile.Kind` and the `Profile.Chat`, `Anthropic`, `Gemini`, `Tools`, `Custom` constants |
| `ModelLibrary` | `Preferences` |
| `Client` | `Provider` |
| `Vault` on Keychain | `Vault` on Credential Manager |
| `NativeControl`, `NamedClick` | `Desktop.Landmark`, `Desktop.NamedRequest` |
| `MacCommand`, `MacTools`, `Calculator` | `Step`, `Tools`, `Tools.Calculate` |
| `RuneMark` | `Mark` |
| `ReplyBubble` | `Bubble` |
| `VoiceSettings`, `ElevenLabs` | `SpeechSettings`, `Voice` |
| `MovieEdit`, `MovieState`, `MovieStudio` | `Edit`, `Movie`, `Studio` |
| `Session`, `Controls`, `DoomsMagicApp` | `Bar` and `Program` |
| `CGPoint`, `CGSize`, `CGRect` | the same names, in `Core/Foundation.cs` |
| `UserDefaults` | the same name, saved as `defaults.json` in the Doom's Magic data folder |
| `EventTrigger` | `SignalTrigger`, because WPF has `System.Windows.EventTrigger` |

## Swift to C#

| Swift | C# |
| --- | --- |
| `struct` with value semantics | `record` or `readonly record struct` |
| `enum` with raw values | `enum`, serialized as camelCase text by `Json` |
| `enum` with associated values | an abstract `record` with one nested sealed record per case |
| `throws` with `UserIssue` | `throw new UserIssue(...)` |
| `async`, `Task.checkCancellation()` | `Task`, and a `CancellationToken` as the last parameter |
| `@MainActor` | used from the interface thread, no locking of its own |
| `@Published`, `ObservableObject` | an `event Action? Changed` raised after the state changes |
| `Date`, `TimeInterval`, `Duration` | `DateTimeOffset`, seconds as `double`, `TimeSpan` |
| `UUID`, `Data`, `URL` | `Guid`, `byte[]`, `Uri` |
| `Codable` | `Json.Encode` and `Json.Decode` |
| injected clocks and closures | the same, as `Func<>` parameters, so tests never sleep |

## Checks on a real desktop

A check is any static method with no parameters marked `[Check]`. It returns nothing or a `Task`, reports each result with `Checks.Check(condition, "what was proven")` and cleans up every window it opens. Checks run one after another on the interface thread, after the base suite, and only in Debug builds, so wrap them in `#if DEBUG`.

```csharp
#if DEBUG
static partial class RuleChecks
{
    [Check]
    static async Task SavedRulesSurviveARestart()
    {
        // open the view, act, then
        Checks.Check(reopened.Rules.Count == 1, "A saved rule is still there after a restart");
    }
}
#endif
```
