namespace DoomsMagic;

// The Windows packages one worker owns. Core keeps the task state.
sealed partial class Worker
{
    public SideDesk? Side { get; set; }

    partial void CloseSide()
    {
        Side?.Close();
        Side = null;
    }

    partial void SideOpen(ref bool open) => open = Side?.IsOpen == true;
}

#if DEBUG
static class WorkerChecks
{
    static async Task Within(Task task,string what)
    {
        if (await Task.WhenAny(task,Task.Delay(5000))!=task) throw new Exception("Timed out: "+what);
        await task;
    }

    [Check]
    static async Task ParallelRequestsBecomeIndependentWorkers()
    {
        var team = new WorkerCoordinator();
        var first = ((WorkerRouteDecision.RunOnWorker)team.Route("Draw a portrait")).Worker;
        ulong drawing = first.BeginTask("Draw a portrait");
        var finish = new TaskCompletionSource();
        first.Task = WorkerTask.Run(async _ => { await finish.Task; first.Complete(new Reply("Drawn"),drawing); });
        var portrait = first.Task!;
        first.Previous.Add("Draw a portrait");

        var decision = (WorkerRouteDecision.RunOnWorker)team.Route("While you're doing that, check the weather");
        var second = decision.Worker;
        Checks.Check(decision.Spawned && decision.Prompt=="check the weather" && team.Workers.Count==2 &&
            team.Selected==second && second!=first,"A parallel request starts a second worker and selects it");
        Checks.Check(second.Tools!=first.Tools && second.Tools.Context==first.Tools.Context &&
            second.Previous!=first.Previous && second.Previous.SequenceEqual(first.Previous),
            "The second worker starts from a copy of the first worker's tools and memory");
        second.Previous.Add("check the weather");
        ulong weather = second.BeginTask(decision.Prompt);
        second.Task = WorkerTask.Run(token => Task.Delay(Timeout.Infinite,token));
        var stopped = second.Task!;

        team.CancelWorker(second.Id,"Stopped by user");
        await Within(stopped.Value,"the stopped worker's task");
        Checks.Check(second.Status==WorkerStatus.Cancelled && !second.Running && !second.IsCurrent(weather) &&
            second.History[^1].CancellationReason=="Stopped by user","Stop ends only the selected worker");
        Checks.Check(first.Running && first.Status==WorkerStatus.Running && first.Previous.Count==1,
            "The first worker keeps running with its own work");
        finish.SetResult();
        await Within(portrait.Value,"the first worker's task");
        Checks.Check(first.Status==WorkerStatus.Completed && first.Result?.Text=="Drawn",
            "The first worker finishes after the other one was stopped");
        var report = team.Snapshot().FormattedReport(includeHistory:true);
        Checks.Check(report.Contains("[Completed] Draw a portrait") && report.Contains("reason: Stopped by user"),
            "The task list names finished and stopped work");
        team.StopAll();
        Checks.Check(team.Workers.Count==0 && team.Archive.Count==2 && team.Current==team.Standby,
            "Stopping everything keeps the history");
    }

    [Check]
    static async Task WorkersTakeTurnsOnTheDesktop()
    {
        var lane = new WorkLane();
        var team = new WorkerCoordinator();
        var first = team.SpawnWorker();
        var second = team.SpawnWorker(first);
        var third = team.SpawnWorker(first);
        var events = new List<string>();
        int inside = 0, peak = 0;
        int thread = Environment.CurrentManagedThreadId;
        Func<Task> Input(string name,Worker worker) => async () =>
        {
            peak = Math.Max(peak,++inside);
            events.Add(name+":"+(Environment.CurrentManagedThreadId==thread));
            await Task.Delay(60);
            lane.DidChangeDesktop(worker.Id);
            inside--;
        };
        int revision = lane.Revision;
        var one = lane.Run(first.Id,Input("first",first));
        Checks.Check(lane.Occupied && lane.ActiveWorkerID==first.Id,"The first worker holds the desktop");

        // Thinking and reading never wait for the desktop.
        second.BeginTask("Second task");
        second.RecordConfirmedChange("Prepared while the desktop was busy");
        second.SetStatus(WorkerStatus.Queued,"Waiting for desktop");
        var two = lane.Run(second.Id,Input("second",second));
        var three = lane.Run(third.Id,Input("third",third));
        Checks.Check(lane.WaitingWorkerIDs.SequenceEqual(new[]{second.Id,third.Id}) &&
            second.LastConfirmedChange!=null,"The second worker makes progress while it waits for the desktop");

        team.CancelWorker(second.Id,"Stopped by user",inputLane:lane);
        bool refused = false;
        try { await Within(two,"the stopped worker's turn"); }
        catch (OperationCanceledException) { refused = true; }
        await Within(Task.WhenAll(one,three),"the remaining turns");
        Checks.Check(refused && events.SequenceEqual(new[]{"first:True","third:True"}) && peak==1,
            "A stopped worker never touches the desktop and the others keep their order on the interface thread");
        Checks.Check(!lane.Occupied && lane.ActiveWorkerID==null && lane.Revision==revision+2 &&
            lane.LastChangedByWorkerID==third.Id && !lane.IsCurrent(revision),
            "The desktop is free again and remembers who changed it last");
        team.StopAll(inputLane:lane);
    }

    [Check]
    static async Task EachWorkerHasItsOwnPointer()
    {
        var team = new WorkerCoordinator();
        var first = team.SpawnWorker();
        var second = team.SpawnWorker(first);
        var size = new CGSize(1000,900);
        int moves = 0;
        first.Changed += () => moves++;
        first.Fly(new Step("point","Here",X:0.2,Y:0.3),size,duration:0.05);
        second.Fly(new Step("highlight",X:0.8,Y:0.7,Width:0.1,Height:0.1),size);
        Checks.Check(first.Flight is {Target.X:200,Callout:"Here"} && second.Flight is {Target.X:800,Highlight.Width:100} &&
            first.Flight.Origin==first.CursorHome,"Two workers point at different places");
        var limit = Stopwatch.StartNew();
        while (first.Flight!=null && limit.ElapsedMilliseconds<5000) await Task.Delay(20);
        Checks.Check(first.Flight==null && second.Flight!=null && moves>=2,
            "One pointer leaves on its own while the other stays");
        team.RemoveWorker(first.Id);
        Checks.Check(second.Flight!=null && team.Selected==second,"Closing one worker keeps the other pointer");
        team.StopAll();
        Checks.Check(second.Flight==null,"Stopping everything clears the pointers");
    }
}
#endif
