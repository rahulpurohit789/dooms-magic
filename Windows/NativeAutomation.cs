using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace DoomsMagic;

/// The parts of the native UI Automation client that reading a selection needs, declared in
/// vtable order. Entries without a signature only keep the order. The client is free threaded,
/// so it is created and used on threads of the multithreaded apartment.
static class NativeAutomation
{
    /// How long the client waits for an app to connect and to answer one call.
    public const int ConnectionMilliseconds = 1000, TransactionMilliseconds = 2000;

    public static UserIssue Late => new("Couldn’t read the selection in time. Try again.");

    // Every read runs on one thread of the multithreaded apartment that owns the one client, so no
    // interface pointer ever crosses an apartment and reads never pile up on the thread pool. A read
    // that runs out of time is told to stop at its next call, and each call is bounded by the
    // client's timeouts, so an app that stops answering holds the thread for seconds at most.
    static readonly Lazy<BlockingCollection<Action>> reads = new(() =>
    {
        var queue = new BlockingCollection<Action>(4);
        var thread = new Thread(() => { foreach (var read in queue.GetConsumingEnumerable()) read(); })
            { IsBackground = true, Name = "UI Automation" };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        return queue;
    });
    static IUIAutomation? client;

    /// Runs one read on the automation thread. The caller waits at most the limit, and the read stops
    /// at its next step once the caller has stopped waiting.
    public static async Task<T> Run<T>(Func<IUIAutomation, CancellationToken, T> read, TimeSpan limit, CancellationToken token)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var abandon = new CancellationTokenSource();
        var stop = abandon.Token;
        if (!reads.Value.TryAdd(() =>
        {
            if (stop.IsCancellationRequested) { done.TrySetCanceled(); return; }
            try { done.TrySetResult(read(Client(), stop)); }
            catch (OperationCanceledException) { done.TrySetCanceled(); }
            catch (COMException e) when (e.HResult == TimedOut) { done.TrySetException(Late); }
            catch (Exception e) { done.TrySetException(e); }
        })) throw Late;
        try { return await done.Task.WaitAsync(limit, token); }
        catch (TimeoutException) { throw Late; }
        finally { abandon.Cancel(); }
    }

    /// UIA_E_TIMEOUT, what a call gives when the app does not answer within the client's timeouts.
    public const int TimedOut = unchecked((int)0x80131505);

    static IUIAutomation Client()
    {
        if (client != null) return client;
        var made = (IUIAutomation)new CUIAutomation8();
        Limit(made, ConnectionMilliseconds, TransactionMilliseconds);
        return client = made;
    }

    /// The connection and transaction timeouts the automation thread's client uses, read back from it.
    public static Task<(int Connection, int Transaction)> Limits() =>
        Run((made, _) => Limit(made, ConnectionMilliseconds, TransactionMilliseconds), TimeSpan.FromSeconds(5), default);

    // IUIAutomation2 adds AutoSetFocus, ConnectionTimeout and TransactionTimeout, a getter and a setter
    // each, after the 3 entries of IUnknown and the 55 of IUIAutomation: entries 60 to 63 get and set the two timeouts.
    static readonly Guid automation2 = new("34723aff-0c9d-49d0-9896-7ab52df8cd8a");
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int SetTimeout(nint self, int milliseconds);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int GetTimeout(nint self, out int milliseconds);

    static (int, int) Limit(IUIAutomation made, int connection, int transaction)
    {
        nint unknown = Marshal.GetIUnknownForObject(made);
        try
        {
            var id = automation2;
            if (Marshal.QueryInterface(unknown, ref id, out nint second) != 0) return (0, 0);
            try
            {
                nint table = Marshal.ReadIntPtr(second);
                T Entry<T>(int index) => Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(table, index * IntPtr.Size));
                int connected = 0, transacted = 0;
                bool set = Entry<SetTimeout>(61)(second, connection) == 0 && Entry<SetTimeout>(63)(second, transaction) == 0 &&
                    Entry<GetTimeout>(60)(second, out connected) == 0 && Entry<GetTimeout>(62)(second, out transacted) == 0;
                return set ? (connected, transacted) : (0, 0);
            }
            finally { Marshal.Release(second); }
        }
        finally { Marshal.Release(unknown); }
    }

    public const int ProcessIdProperty = 30002, IsSelectionPatternAvailable = 30037, IsTextPatternAvailable = 30040;
    public const int SelectionPattern = 10001, ValuePattern = 10002, GridItemPattern = 10007, TextPattern = 10014;
    public const int HeaderControl = 50034, HeaderItemControl = 50035;
    public const int TextSelectionChangedEvent = 20014;
    public const int Children = 2, Subtree = 7;

    [ComImport, Guid("ff48dba4-60ef-4201-aa87-54103eef594e")]
    public class CUIAutomation { }

    [ComImport, Guid("e22ad333-b25f-460c-83d0-0581107395c9")]
    public class CUIAutomation8 { }

    [ComImport, Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IUIAutomation
    {
        int CompareElements(IUIAutomationElement first, IUIAutomationElement second);
        void CompareRuntimeIds();
        IUIAutomationElement? GetRootElement();
        IUIAutomationElement? ElementFromHandle(nint window);
        void ElementFromPoint();
        IUIAutomationElement? GetFocusedElement();
        void GetRootElementBuildCache();
        void ElementFromHandleBuildCache();
        void ElementFromPointBuildCache();
        void GetFocusedElementBuildCache();
        void CreateTreeWalker();
        IUIAutomationTreeWalker GetControlViewWalker();
        void GetContentViewWalker();
        void GetRawViewWalker();
        void GetRawViewCondition();
        void GetControlViewCondition();
        void GetContentViewCondition();
        void CreateCacheRequest();
        IUIAutomationCondition CreateTrueCondition();
        void CreateFalseCondition();
        IUIAutomationCondition CreatePropertyCondition(int property, object value);
        void CreatePropertyConditionEx();
        void CreateAndCondition();
        void CreateAndConditionFromArray();
        void CreateAndConditionFromNativeArray();
        IUIAutomationCondition CreateOrCondition(IUIAutomationCondition first, IUIAutomationCondition second);
        void CreateOrConditionFromArray();
        void CreateOrConditionFromNativeArray();
        void CreateNotCondition();
        void AddAutomationEventHandler(int eventId, IUIAutomationElement element, int scope, nint cache, IUIAutomationEventHandler handler);
        void RemoveAutomationEventHandler();
        void AddPropertyChangedEventHandlerNativeArray();
        void AddPropertyChangedEventHandler();
        void RemovePropertyChangedEventHandler();
        void AddStructureChangedEventHandler();
        void RemoveStructureChangedEventHandler();
        void AddFocusChangedEventHandler(nint cache, IUIAutomationFocusChangedEventHandler handler);
        void RemoveFocusChangedEventHandler();
        void RemoveAllEventHandlers();
    }

    [ComImport, Guid("352ffba8-0973-437c-a61f-f64cafd81df9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IUIAutomationCondition { }

    [ComImport, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IUIAutomationElement
    {
        void SetFocus();
        void GetRuntimeId();
        void FindFirst();
        IUIAutomationElementArray? FindAll(int scope, IUIAutomationCondition condition);
        void FindFirstBuildCache();
        void FindAllBuildCache();
        void BuildUpdatedCache();
        void GetCurrentPropertyValue();
        void GetCurrentPropertyValueEx();
        void GetCachedPropertyValue();
        void GetCachedPropertyValueEx();
        void GetCurrentPatternAs();
        void GetCachedPatternAs();
        [return: MarshalAs(UnmanagedType.IUnknown)] object? GetCurrentPattern(int pattern);
        void GetCachedPattern();
        void GetCachedParent();
        void GetCachedChildren();
        int GetCurrentProcessId();
        int GetCurrentControlType();
        void GetCurrentLocalizedControlType();
        [return: MarshalAs(UnmanagedType.BStr)] string? GetCurrentName();
        void GetCurrentAcceleratorKey();
        void GetCurrentAccessKey();
        void GetCurrentHasKeyboardFocus();
        void GetCurrentIsKeyboardFocusable();
        int GetCurrentIsEnabled();
        void GetCurrentAutomationId();
        void GetCurrentClassName();
        void GetCurrentHelpText();
        void GetCurrentCulture();
        void GetCurrentIsControlElement();
        void GetCurrentIsContentElement();
        int GetCurrentIsPassword();
        void GetCurrentNativeWindowHandle();
        void GetCurrentItemType();
        int GetCurrentIsOffscreen();
        void GetCurrentOrientation();
        void GetCurrentFrameworkId();
        void GetCurrentIsRequiredForForm();
        void GetCurrentItemStatus();
        Bounds GetCurrentBoundingRectangle();
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Bounds { public int Left, Top, Right, Bottom; }

    [ComImport, Guid("14314595-b4bc-4055-95f2-58f2e42c9855"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IUIAutomationElementArray
    {
        int GetLength();
        IUIAutomationElement? GetElement(int index);
    }

    [ComImport, Guid("4042c624-389c-4afc-a630-9df854a541fc"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IUIAutomationTreeWalker
    {
        IUIAutomationElement? GetParentElement(IUIAutomationElement element);
    }

    [ComImport, Guid("32eba289-3583-42c9-9c59-3b6d9a1e9b6a"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IUIAutomationTextPattern
    {
        void RangeFromPoint();
        void RangeFromChild();
        IUIAutomationTextRangeArray? GetSelection();
        void GetVisibleRanges();
        IUIAutomationTextRange? GetDocumentRange();
    }

    [ComImport, Guid("ce4ae76a-e717-4c98-81ea-47371d028eb6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IUIAutomationTextRangeArray
    {
        int GetLength();
        IUIAutomationTextRange? GetElement(int index);
    }

    [ComImport, Guid("a543cc6a-f4ae-494b-8239-c814481187a8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IUIAutomationTextRange
    {
        void Clone();
        void Compare();
        void CompareEndpoints();
        void ExpandToEnclosingUnit();
        void FindAttribute();
        void FindText();
        void GetAttributeValue();
        void GetBoundingRectangles();
        void GetEnclosingElement();
        [return: MarshalAs(UnmanagedType.BStr)] string? GetText(int maxLength);
    }

    [ComImport, Guid("5ed5202e-b2ac-47a6-b638-4b0bf140d78e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IUIAutomationSelectionPattern
    {
        IUIAutomationElementArray? GetCurrentSelection();
    }

    [ComImport, Guid("78f8ef57-66c3-4e09-bd7c-e79b2004894d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IUIAutomationGridItemPattern
    {
        void GetCurrentContainingGrid();
        int GetCurrentRow();
        int GetCurrentColumn();
    }

    [ComImport, Guid("a94cd8b1-0844-4cd6-9d2d-640537ab39e9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IUIAutomationValuePattern
    {
        void SetValue();
        [return: MarshalAs(UnmanagedType.BStr)] string? GetCurrentValue();
    }

    [ComImport, Guid("146c3c17-f12e-4e22-8c27-f894b9b79c69"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IUIAutomationEventHandler
    {
        void HandleAutomationEvent(IUIAutomationElement sender, int eventId);
    }

    [ComImport, Guid("c270f6b5-5c69-4290-9745-7a7f97169468"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IUIAutomationFocusChangedEventHandler
    {
        void HandleFocusChangedEvent(IUIAutomationElement sender);
    }
}
