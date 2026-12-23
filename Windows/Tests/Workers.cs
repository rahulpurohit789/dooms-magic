namespace DoomsMagic;

public class Workers
{
    [Fact]
    public void TestSpokenAssignments()
    {
        foreach (string text in new[]
        {
            "While you're doing that, can u open Safari too?",
            "While you are doing that, can you open Safari too?",
            "Meanwhile, open Safari.", "Also, open Safari", "/parallel open Safari"
        })
        {
            var task = new Assignment(text);
            Assert.True(task.Parallel);
            Assert.Equal("open Safari", task.Prompt.Trim('.', ',', '!', '?', ';', ':'));
        }
        Assert.False(new Assignment("Tell me what you're doing").Parallel);
        Assert.False(new Assignment("Also").Parallel);
    }

    [Fact]
    public void TestTypedAndSpokenWorkers()
    {
        var team = new WorkerCoordinator();
        var first = Run(team, "Can you hear me?", "Yes, I can hear you", CorrectionSource.Spoken);
        Assert.Same(first, team.Selected);
        Assert.Equal("Yes, I can hear you", first.Result?.Text);

        var second = Run(team, "While you're doing that, can you hear me too?", "I can read your message");
        Assert.Same(second, team.Selected);
        Assert.NotSame(first, second);
        Assert.Equal(2, team.Workers.Count);

        team.Select(first);
        first.Result = first.Result! with { Style = new ReplyStyle("#FF334F") };
        Assert.Equal("#FF334F", team.Current.Result?.Style.Color);
        Assert.Null(second.Result?.Style.Color);

        team.RemoveWorker(first.Id);
        Assert.Same(second, team.Selected);
        team.StopAll();
        Assert.Empty(team.Workers);
        Assert.Equal(2, team.Archive.Count);
    }

    [Fact]
    public void TestAssistantOwnership() => MainActor.Run(async () =>
    {
        var team = new WorkerCoordinator();
        var first = team.Current;
        Assert.Same(first, Run(team, "Can you hear me?", "I can read your message"));
        var second = Run(team, "/parallel can you hear me?", "I can read your message");
        Assert.Same(second, team.Current);
        Assert.Same(first, team.Assistants[0]);
        Assert.NotSame(first, second);
        first.Draft = "Left";
        second.Draft = "Right";

        var size = new CGSize(1000, 900);
        var leave = new TaskCompletionSource();
        first.Sleep = (_, token) => leave.Task.WaitAsync(token);
        first.Fly(new Step("point", X: 0.2, Y: 0.3), size, duration: 0.01);
        second.Fly(new Step("point", X: 0.8, Y: 0.7), size);
        Assert.Equal(200, first.Flight?.Target.X);
        Assert.Equal(800, second.Flight?.Target.X);
        leave.SetResult();
        while (first.Flight != null) await Task.Yield();
        Assert.Null(first.Flight);
        Assert.NotNull(second.Flight);

        first.Result = null;
        Assert.NotNull(second.Result);
        Assert.Null(first.Result);
        team.Select(first);
        Assert.Equal("Left", team.Current.Draft);
        team.RemoveWorker(first.Id);
        Assert.Equal("Right", team.Current.Draft);
        Assert.NotNull(second.Flight);
        team.StopAll();
        Assert.Null(second.Flight);
    });

    [Fact]
    public void TestCancelledWaiterReleasesNextWorker() => MainActor.Run(async () =>
    {
        var lane = new WorkLane();
        var order = new List<int>();
        var release = new TaskCompletionSource();
        var owner = lane.Run(async () =>
        {
            order.Add(1);
            await release.Task;
            order.Add(2);
        });
        while (order.Count == 0) await Task.Yield();
        using var stop = new CancellationTokenSource();
        var waiter = lane.Run(() => { order.Add(3); return Task.CompletedTask; }, stop.Token);
        var next = lane.Run(() => { order.Add(4); return Task.CompletedTask; });
        await Task.Yield();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter);
        release.SetResult();
        await owner;
        await next;
        Assert.Equal(new[] { 1, 2, 4 }, order);
    });

    [Fact]
    public void TestRepeatedActionAcrossSmallScreenChanges()
    {
        var step = new Step("click", X: 0.25, Y: 0.6);
        var first = new Attempt(step, Enumerable.Repeat((byte)12, 1024).ToArray(), 7);
        byte[] frame = (byte[])first.Pixels.Clone();
        frame[3] = 250;
        var near = new Step("click", "Try again", X: 0.251, Y: 0.6);
        Assert.True(new Attempt(near, frame, 7).Repeats(first));
        Assert.False(new Attempt(near, frame, 8).Repeats(first));
        Assert.False(new Attempt(near, Enumerable.Repeat((byte)45, 1024).ToArray(), 7).Repeats(first));
    }

    // What the bar does with one request: route it, run it on the chosen worker and keep the reply.
    static Worker Run(WorkerCoordinator team, string input, string reply,
        CorrectionSource source = CorrectionSource.Typed)
    {
        var decision = Assert.IsType<WorkerRouteDecision.RunOnWorker>(team.Route(input, source: source));
        ulong generation = decision.Worker.BeginTask(decision.Prompt);
        Assert.True(decision.Worker.Complete(new Reply(reply), generation));
        return decision.Worker;
    }
}
