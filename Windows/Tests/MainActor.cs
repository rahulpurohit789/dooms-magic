using System.Collections.Concurrent;

namespace DoomsMagic;

/// Runs a test the way the interface thread runs the app: every continuation on one thread.
static class MainActor
{
    public static void Run(Func<Task> test)
    {
        var previous = SynchronizationContext.Current;
        var context = new Pump();
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            var task = test();
            task.ContinueWith(_ => context.Complete(), TaskScheduler.Default);
            context.RunUntilComplete(TimeSpan.FromSeconds(30));
            task.GetAwaiter().GetResult();
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }

    sealed class Pump : SynchronizationContext
    {
        readonly BlockingCollection<(SendOrPostCallback callback, object? state)> queue = new();

        // Work a finished test left behind, such as a reply still being read aloud, is dropped.
        public override void Post(SendOrPostCallback callback, object? state)
        {
            try { queue.Add((callback, state)); }
            catch (InvalidOperationException) when (queue.IsAddingCompleted) { }
        }
        public override void Send(SendOrPostCallback callback, object? state) => callback(state);
        public void Complete() => queue.CompleteAdding();

        public void RunUntilComplete(TimeSpan limit)
        {
            using var timeout = new CancellationTokenSource(limit);
            try
            {
                foreach (var (callback, state) in queue.GetConsumingEnumerable(timeout.Token)) callback(state);
            }
            catch (OperationCanceledException) { throw new TimeoutException("The test did not finish on the interface thread."); }
        }
    }
}
