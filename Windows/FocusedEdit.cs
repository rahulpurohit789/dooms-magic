using System.Runtime.InteropServices;

namespace DoomsMagic;

sealed partial record FocusedEdit
{
    /// The editable selection of the control that has the keyboard focus in the app in front.
    /// Classic edit controls are read and changed with their own messages, which replace exactly
    /// the selection and keep the control's undo. Every other field goes through the text and
    /// value patterns of UI Automation.
    public sealed class Selection
    {
        public string Value { get; }
        public (int Location, int Length) Range { get; }
        /// How the text gets in: the edit control itself, the field's value, or reviewed typing.
        public string Route { get; }
        readonly nint edit;
        readonly IUIAutomation? automation;
        readonly IUIAutomationElement? field;

        const int WM_GETTEXT = 0x000D, WM_GETTEXTLENGTH = 0x000E, EM_GETSEL = 0x00B0, EM_REPLACESEL = 0x00C2;
        const int GWL_STYLE = -16, ES_PASSWORD = 0x0020, ES_READONLY = 0x0800, SMTO_ABORTIFHUNG = 0x0002;
        const int ProcessId = 30002, ControlType = 30003, IsEnabled = 30010, IsPassword = 30019;
        const int EditControl = 50004, DocumentControl = 50030, ValuePattern = 10002, TextPattern = 10014, IsReadOnlyAttribute = 40015;
        const int Start = 0, End = 1, Character = 0;

        [StructLayout(LayoutKind.Sequential)]
        struct GuiThreadInfo
        {
            public int Size, Flags;
            public nint Active, Focus, Capture, MenuOwner, MoveSize, Caret;
            public int Left, Top, Right, Bottom;
        }

        [DllImport("user32.dll")] static extern nint GetForegroundWindow();
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint window, out int process);
        [DllImport("user32.dll")] static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(nint window, StringBuilder name, int count);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] static extern nint GetWindowLongPtr(nint window, int index);
        [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode)]
        static extern nint SendMessageTimeout(nint window, int message, nint w, nint l, int flags, int milliseconds, out nint result);
        [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode)]
        static extern nint SendMessageTimeout(nint window, int message, nint w, StringBuilder l, int flags, int milliseconds, out nint result);
        [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode)]
        static extern nint SendMessageTimeout(nint window, int message, nint w, string l, int flags, int milliseconds, out nint result);
        [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
        static extern nint SendMessageTimeout(nint window, int message, out int w, out int l, int flags, int milliseconds, out nint result);

        // The parts of the UI Automation client interfaces this type calls. Unused entries only keep the order.
        [ComImport, Guid("ff48dba4-60ef-4201-aa87-54103eef594e")]
        class CUIAutomation { }

        [ComImport, Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IUIAutomation
        {
            [PreserveSig] int CompareElements(IUIAutomationElement first, IUIAutomationElement second, out int same);
            void CompareRuntimeIds();
            void GetRootElement();
            void ElementFromHandle();
            void ElementFromPoint();
            [PreserveSig] int GetFocusedElement(out IUIAutomationElement? element);
        }

        [ComImport, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IUIAutomationElement
        {
            void SetFocus();
            void GetRuntimeId();
            void FindFirst();
            void FindAll();
            void FindFirstBuildCache();
            void FindAllBuildCache();
            void BuildUpdatedCache();
            [PreserveSig] int GetCurrentPropertyValue(int property, out object? value);
            void GetCurrentPropertyValueEx();
            void GetCachedPropertyValue();
            void GetCachedPropertyValueEx();
            void GetCurrentPatternAs();
            void GetCachedPatternAs();
            [PreserveSig] int GetCurrentPattern(int pattern, [MarshalAs(UnmanagedType.IUnknown)] out object? found);
        }

        [ComImport, Guid("32eba289-3583-42c9-9c59-3b6d9a1e9b6a"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IUIAutomationTextPattern
        {
            void RangeFromPoint();
            void RangeFromChild();
            [PreserveSig] int GetSelection(out IUIAutomationTextRangeArray? ranges);
            void GetVisibleRanges();
            [PreserveSig] int GetDocumentRange(out IUIAutomationTextRange? range);
        }

        [ComImport, Guid("ce4ae76a-e717-4c98-81ea-47371d028eb6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IUIAutomationTextRangeArray
        {
            [PreserveSig] int GetLength(out int length);
            [PreserveSig] int GetElement(int index, out IUIAutomationTextRange? element);
        }

        [ComImport, Guid("a543cc6a-f4ae-494b-8239-c814481187a8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IUIAutomationTextRange
        {
            [PreserveSig] int Clone(out IUIAutomationTextRange? copy);
            void Compare();
            void CompareEndpoints();
            void ExpandToEnclosingUnit();
            void FindAttribute();
            void FindText();
            [PreserveSig] int GetAttributeValue(int attribute, out object? value);
            void GetBoundingRectangles();
            void GetEnclosingElement();
            [PreserveSig] int GetText(int maxLength, [MarshalAs(UnmanagedType.BStr)] out string? text);
            [PreserveSig] int Move(int unit, int count, out int moved);
            void MoveEndpointByUnit();
            [PreserveSig] int MoveEndpointByRange(int endpoint, IUIAutomationTextRange target, int targetEndpoint);
            [PreserveSig] int Select();
        }

        [ComImport, Guid("a94cd8b1-0844-4cd6-9d2d-640537ab39e9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IUIAutomationValuePattern
        {
            [PreserveSig] int SetValue([MarshalAs(UnmanagedType.BStr)] string value);
            [PreserveSig] int GetCurrentValue([MarshalAs(UnmanagedType.BStr)] out string? value);
            [PreserveSig] int GetCurrentIsReadOnly(out int readOnly);
        }

        static UserIssue Issue => new(NoField);
        static UserIssue Uncertain => new("Couldn’t verify the edit. Check the document before retrying.");

        /// The process that owns the window in front.
        public static int FrontProcess()
        {
            GetWindowThreadProcessId(GetForegroundWindow(), out int process);
            return process;
        }

        static string Normal(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');

        // Another app answers these calls, so they run off the interface thread and never wait long.
        static T Bounded<T>(Func<T> work)
        {
            var task = Task.Run(work);
            try
            {
                if (!task.Wait(TimeSpan.FromSeconds(3))) throw Issue;
                return task.Result;
            }
            catch (AggregateException e) when (e.InnerException is UserIssue issue) { throw issue; }
            catch (AggregateException e) when (e.InnerException is COMException or InvalidCastException or InvalidOperationException
                or ArgumentException or UnauthorizedAccessException or NotSupportedException)
            {
                throw Issue;
            }
        }

        public Selection(int pid)
        {
            // The keyboard belongs to the app in front. Doom's Magic never edits its own windows.
            nint front = GetForegroundWindow();
            uint thread = GetWindowThreadProcessId(front, out int owner);
            if (front == 0 || owner != pid || pid == Environment.ProcessId) throw Issue;
            var gui = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
            nint focus = GetGUIThreadInfo(thread, ref gui) ? gui.Focus : 0;
            if (focus != 0 && Classic(focus))
            {
                long style = GetWindowLongPtr(focus, GWL_STYLE);
                if ((style & (ES_READONLY | ES_PASSWORD)) != 0) throw Issue;
                edit = focus;
                Value = EditText(focus);
                Range = EditSelection(focus, Value.Length);
                Route = "edit control";
            }
            else
            {
                var read = Bounded(() => Automated(pid));
                (automation, field, Value, Range, Route) = read;
            }
            if (!Fits(Value, Range.Location, Range.Length)) throw Issue;
        }

        static T? Property<T>(IUIAutomationElement element, int property) where T : struct =>
            element.GetCurrentPropertyValue(property, out object? value) == 0 && value is T typed ? typed : null;

        static T? Pattern<T>(IUIAutomationElement element, int pattern) where T : class =>
            element.GetCurrentPattern(pattern, out object? found) == 0 ? found as T : null;

        static string TextOf(IUIAutomationTextRange range) =>
            range.GetText(-1, out string? text) == 0 ? text ?? "" : throw Issue;

        static (IUIAutomation, IUIAutomationElement, string, (int, int), string) Automated(int pid)
        {
            var client = (IUIAutomation)new CUIAutomation();
            if (client.GetFocusedElement(out var item) != 0 || item == null) throw Issue;
            int? kind = Property<int>(item, ControlType);
            if (Property<int>(item, ProcessId) != pid || Property<bool>(item, IsEnabled) != true || Property<bool>(item, IsPassword) != false ||
                kind != EditControl && kind != DocumentControl) throw Issue;
            var text = Pattern<IUIAutomationTextPattern>(item, TextPattern) ?? throw Issue;
            if (text.GetSelection(out var ranges) != 0 || ranges == null || ranges.GetLength(out int count) != 0 || count != 1 ||
                ranges.GetElement(0, out var selected) != 0 || selected == null) throw Issue;
            if (text.GetDocumentRange(out var document) != 0 || document == null) throw Issue;
            string value = TextOf(document);
            if (document.Clone(out var before) != 0 || before == null || before.MoveEndpointByRange(End, selected, Start) != 0) throw Issue;
            var range = (TextOf(before).Length, TextOf(selected).Length);
            bool settable = Pattern<IUIAutomationValuePattern>(item, ValuePattern) is { } setter &&
                setter.GetCurrentIsReadOnly(out int locked) == 0 && locked == 0;
            if (!settable && selected.GetAttributeValue(IsReadOnlyAttribute, out object? readOnly) == 0 && readOnly is true) throw Issue;
            return (client, item, value, range, settable ? "value" : "typing");
        }

        static bool Classic(nint window)
        {
            var name = new StringBuilder(128);
            GetClassName(window, name, name.Capacity);
            string kind = name.ToString();
            return kind.Equals("Edit", StringComparison.OrdinalIgnoreCase) || kind.Contains(".EDIT.", StringComparison.OrdinalIgnoreCase);
        }

        static string EditText(nint window)
        {
            if (SendMessageTimeout(window, WM_GETTEXTLENGTH, 0, 0, SMTO_ABORTIFHUNG, 1000, out nint length) == 0) throw Issue;
            var text = new StringBuilder((int)length + 2);
            if (SendMessageTimeout(window, WM_GETTEXT, text.Capacity, text, SMTO_ABORTIFHUNG, 1000, out _) == 0) throw Issue;
            return text.ToString();
        }

        static (int, int) EditSelection(nint window, int length)
        {
            int start, end;
            if (length < 0xFFFF)
            {
                // Short text fits in the answer itself, which needs no memory in the other process.
                if (SendMessageTimeout(window, EM_GETSEL, 0, 0, SMTO_ABORTIFHUNG, 1000, out nint packed) == 0) throw Issue;
                start = (int)(packed & 0xFFFF);
                end = (int)((packed >> 16) & 0xFFFF);
            }
            else if (SendMessageTimeout(window, EM_GETSEL, out start, out end, SMTO_ABORTIFHUNG, 1000, out _) == 0) throw Issue;
            return (Math.Min(start, end), Math.Abs(end - start));
        }

        public void Verify(int pid)
        {
            var current = new Selection(pid);
            bool same = edit != 0 ? edit == current.edit : current.field != null && field != null && automation != null &&
                Bounded(() => automation.CompareElements(field, current.field, out int equal) == 0 && equal != 0);
            if (FrontProcess() != pid || !same || Range != current.Range || !string.Equals(Value, current.Value, StringComparison.Ordinal))
                throw new UserIssue("The selection changed. Check the document and try again.");
        }

        /// Replaces the selection with the text and proves the field now holds the expected value.
        /// A field that only takes typed input uses `type`, the reviewed typing of the input lane.
        public async Task Insert(string text, int pid, Func<string, CancellationToken, Task>? type = null, CancellationToken token = default)
        {
            await Task.Run(() => Verify(pid), token);
            string expected = Replacing(Value, Range.Location, Range.Length, text);
            token.ThrowIfCancellationRequested();
            if (Route == "typing")
            {
                if (type == null) throw new UserIssue("This field only takes typed text. Allow actions, then try again.");
                await type(text, token);
            }
            else if (!await Task.Run(() => Place(text, expected), token)) throw Uncertain;
            for (int i = 0; i < 10; i++)
            {
                token.ThrowIfCancellationRequested();
                string? now = await Task.Run(Read, token);
                if (now != null && Normal(now) == Normal(expected)) return;
                await Task.Delay(50, token);
            }
            throw Uncertain;
        }

        bool Place(string text, string expected)
        {
            try
            {
                if (edit != 0) return SendMessageTimeout(edit, EM_REPLACESEL, 1, text, SMTO_ABORTIFHUNG, 2000, out _) != 0;
                return Bounded(() =>
                {
                    if (Pattern<IUIAutomationValuePattern>(field!, ValuePattern) is not { } setter || setter.SetValue(expected) != 0) return false;
                    // Leave the caret after the new text, where typing would have left it.
                    if (Pattern<IUIAutomationTextPattern>(field!, TextPattern) is { } pattern && pattern.GetDocumentRange(out var caret) == 0 &&
                        caret != null && caret.MoveEndpointByRange(End, caret, Start) == 0 &&
                        caret.Move(Character, Range.Location + text.Length, out _) == 0) caret.Select();
                    return true;
                });
            }
            catch (UserIssue) { return false; }
        }

        string? Read()
        {
            try
            {
                if (edit != 0) return EditText(edit);
                return Bounded(() =>
                {
                    if (Pattern<IUIAutomationTextPattern>(field!, TextPattern) is { } text && text.GetDocumentRange(out var document) == 0 &&
                        document != null) return TextOf(document);
                    return Pattern<IUIAutomationValuePattern>(field!, ValuePattern) is { } value &&
                        value.GetCurrentValue(out string? held) == 0 ? held : null;
                });
            }
            catch (UserIssue) { return null; }
        }
    }
}

#if DEBUG
static class FocusedEditChecks
{
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern nint FindWindowEx(nint parent, nint after, string? kind, string? title);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
    static extern nint SendMessageTimeout(nint window, int message, nint w, nint l, int flags, int milliseconds, out nint result);
    const int EM_SETSEL = 0x00B1, EM_SETREADONLY = 0x00CF;

    static void Send(nint window, int message, nint w, nint l) => SendMessageTimeout(window, message, w, l, 2, 2000, out _);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern nint CreateJobObject(nint security, string? name);
    [DllImport("kernel32.dll")] static extern bool SetInformationJobObject(nint job, int kind, byte[] info, int length);
    [DllImport("kernel32.dll")] static extern bool AssignProcessToJobObject(nint job, nint process);
    static nint leash;

    // Apps a check starts end with Doom's Magic, even if it stops without cleaning up.
    static void Tie(Process app)
    {
        if (leash == 0)
        {
            leash = CreateJobObject(0, null);
            var limits = new byte[144];
            BitConverter.GetBytes(0x2000).CopyTo(limits, 16);
            SetInformationJobObject(leash, 9, limits, limits.Length);
        }
        try { AssignProcessToJobObject(leash, app.Handle); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    // Starts another app and waits until its window holds the keyboard. Nothing when this desktop will not allow it.
    static async Task<(Process? App, nint Window)> Front(ProcessStartInfo info)
    {
        Process? app = null;
        try
        {
            app = Process.Start(info);
            if (app == null) return (null, 0);
            Tie(app);
            nint window = 0;
            for (int i = 0; i < 100 && window == 0 && !app.HasExited; i++)
            {
                await Task.Delay(100);
                app.Refresh();
                window = app.MainWindowHandle;
            }
            for (int i = 0; i < 30 && window != 0 && FocusedEdit.Selection.FrontProcess() != app.Id; i++)
            {
                SetForegroundWindow(window);
                await Task.Delay(100);
            }
            if (window != 0 && FocusedEdit.Selection.FrontProcess() == app.Id) return (app, window);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException) { }
        Quit(app);
        return (null, 0);
    }

    static void Quit(Process? app)
    {
        if (app == null) return;
        try
        {
            if (!app.HasExited) app.Kill(true);
            app.WaitForExit(3000);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }
        app.Dispose();
    }

    static Task<FocusedEdit.Selection> Read(int pid) => Task.Run(() => new FocusedEdit.Selection(pid)).WaitAsync(TimeSpan.FromSeconds(15));

    static async Task<string> Refused(Func<Task> work)
    {
        try { await work().WaitAsync(TimeSpan.FromSeconds(15)); }
        catch (UserIssue issue) { return issue.Message; }
        return "";
    }

    static ProcessStartInfo Script(string script) => new("powershell.exe")
    {
        UseShellExecute = false, CreateNoWindow = true,
        ArgumentList = { "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) }
    };

    [Check]
    static async Task TypingReplacesTheSelectionInAnotherApp()
    {
        Checks.Check(await Refused(() => Read(Environment.ProcessId)) == "Place the caret in an editable document or text field, then try again.",
            "Doom's Magic never offers its own windows for typing");
        // A classic multiline edit control in a process of its own.
        var (app, window) = await Front(Script("""
            Add-Type -AssemblyName System.Windows.Forms
            $t = New-Object Windows.Forms.TextBox
            $t.Multiline = $true; $t.Dock = 'Fill'
            $f = New-Object Windows.Forms.Form
            $f.Text = 'Doom's Magic edit check'; $f.Width = 420; $f.Height = 200; $f.Controls.Add($t)
            $f.Add_Shown({ $f.Activate(); $t.Focus() })
            [Windows.Forms.Application]::Run($f)
            """));
        if (app == null)
        {
            Checks.Skip("An edit control in another process did not take the keyboard here, so typing into it is not checked");
            return;
        }
        try
        {
            int pid = app.Id;
            nint field = FindWindowEx(window, 0, null, null);
            FocusedEdit.Selection? empty = null;
            string problem = "";
            for (int i = 0; i < 30 && empty?.Route != "edit control"; i++)
            {
                try { empty = await Read(pid); }
                catch (UserIssue issue) { problem = issue.Message; }
                if (empty?.Route != "edit control") await Task.Delay(100);
            }
            if (empty?.Route != "edit control" || field == 0)
            {
                Checks.Skip("The edit control did not hold the keyboard here: " + (empty?.Route ?? problem));
                return;
            }
            await empty.Insert("Dear team, hello there.", pid).WaitAsync(TimeSpan.FromSeconds(15));
            Send(field, EM_SETSEL, 11, 16);
            var selection = await Read(pid);
            var edit = FocusedEdit.Parse("Type “goodbye”")!;
            Checks.Check(selection is { Value: "Dear team, hello there.", Range: (11, 5) } &&
                edit.Review(selection.Range.Length, "Notepad") == "Replace selection with “goodbye” in Notepad",
                "Text placed at the caret of another app is read back with its selection for review");
            await selection.Insert(edit.Text, pid).WaitAsync(TimeSpan.FromSeconds(15));
            var after = await Read(pid);
            Checks.Check(after is { Value: "Dear team, goodbye there.", Range: (18, 0) }, "Only the reviewed selection is replaced");

            Send(field, EM_SETSEL, 0, 4);
            string moved = await Refused(() => after.Insert("old ", pid));
            Checks.Check(moved == "The selection changed. Check the document and try again." &&
                (await Read(pid)).Value == "Dear team, goodbye there.", "A selection that moved after review is refused and nothing is typed");

            Send(field, EM_SETREADONLY, 1, 0);
            Checks.Check((await Refused(() => Read(pid))).StartsWith("Place the caret"), "A read-only field is not offered for typing");
        }
        finally { Quit(app); }
    }

    [Check]
    static async Task TypingSetsTheValueOfAnAutomationTextField()
    {
        // A text field with no edit control behind it, in a process of its own.
        const string script = """
            Add-Type -AssemblyName PresentationFramework
            $t = New-Object Windows.Controls.TextBox
            $t.Text = 'Meet at noon'; $t.FontSize = 16; $t.Margin = 12
            $w = New-Object Windows.Window
            $w.Title = 'Doom's Magic field check'; $w.Width = 420; $w.Height = 140; $w.Content = $t
            $w.Add_ContentRendered({ $w.Activate(); $t.Focus(); $t.Select(8, 4) })
            $w.ShowDialog() | Out-Null
            """;
        var (app, _) = await Front(Script(script));
        if (app == null)
        {
            Checks.Skip("A text field in another process did not take the keyboard here, so typing through UI Automation is not checked");
            return;
        }
        try
        {
            int pid = app.Id;
            FocusedEdit.Selection? selection = null;
            string problem = "";
            for (int i = 0; i < 30 && selection?.Range != (8, 4); i++)
            {
                try { selection = await Read(pid); }
                catch (UserIssue issue) { problem = issue.Message; }
                if (selection?.Range != (8, 4)) await Task.Delay(100);
            }
            if (selection == null)
            {
                Checks.Skip("UI Automation did not expose the focused text field here: " + problem);
                return;
            }
            Checks.Check(selection is { Value: "Meet at noon", Range: (8, 4), Route: "value" },
                "A text field without a classic edit control is read through UI Automation");
            await selection.Insert("three", pid).WaitAsync(TimeSpan.FromSeconds(15));
            Checks.Check((await Read(pid)).Value == "Meet at three", "Its selection is replaced through the value pattern and verified");
        }
        finally { Quit(app); }
    }
}
#endif
