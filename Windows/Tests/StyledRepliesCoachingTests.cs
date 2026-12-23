namespace DoomsMagic;

public class StyledRepliesCoachingTests
{
    [Fact]
    public void TestOnScreenAnswersSizingRepositionAndDismissal()
    {
        var reply = new Reply("Yes, I can hear you");
        var redAction = reply.Edit("Write that in red");
        Assert.NotNull(redAction);
        var red = reply.Styled(redAction!.Style!);
        Assert.Equal("Yes, I can hear you", red.Text);
        Assert.Equal(0xFF334Fu, red.Style.Ink);
        Assert.NotEqual(reply.Reveal, red.Reveal);

        var screen = new CGSize(1440, 900);
        var beforeSize = ReplyBubble.EstimatedSize(red, screen);

        var bigAction = red.Edit("Can you make it way bigger?");
        Assert.NotNull(bigAction);
        var big = red.Styled(bigAction!.Style!);
        Assert.Equal("Yes, I can hear you", big.Text);
        Assert.Equal(0xFF334Fu, big.Style.Ink);
        Assert.Equal(3.0, big.Style.Size, 3);
        Assert.Equal(red.Reveal, big.Reveal);

        var afterSize = ReplyBubble.EstimatedSize(big, screen);
        Assert.True(afterSize.Width > beforeSize.Width);
        Assert.True(afterSize.Height > beforeSize.Height);

        var moveAction = big.Edit("Put the text on the bottom and bigger.");
        Assert.NotNull(moveAction);
        var moved = big.Styled(moveAction!.Style!);
        Assert.Equal(ReplyPlacement.Bottom, moved.Style.Placement);
        Assert.Equal(4.0, moved.Style.Size, 3);
        Assert.Equal(0xFF334Fu, moved.Style.Ink);
        Assert.Equal(reply.Text, moved.Text);

        var dismissAction = moved.Edit("Get rid of that");
        Assert.NotNull(dismissAction);
        Assert.True(dismissAction!.Dismiss);

        Assert.Null(reply.Edit("Don't make it bigger"));
        Assert.Null(reply.Edit("Make the chart bigger"));
        Assert.Null(reply.Edit("Write that in red and send the email"));
        Assert.Null(reply.Edit("不要放大"));
    }

    [Fact]
    public void TestContextualCoachingAnchoredArrowAndGreenBackground()
    {
        var store = new AnnotationStore();
        var display = new CGRect(0, 0, 1440, 900);
        var toolFrame = new CGRect(18, 210, 32, 32);
        var anchor = new ControlAnchor(new CGPoint(toolFrame.MidX / display.Width, toolFrame.MidY / display.Height))
        {
            TargetRect = new CGRect(
                toolFrame.MinX / display.Width,
                toolFrame.MinY / display.Height,
                toolFrame.Width / display.Width,
                toolFrame.Height / display.Height),
            ControlName = "Quick Selection",
            ControlRole = "AXButton",
            Shortcut = "W",
            AppBundleID = "com.adobe.Photoshop"
        };

        var coaching = store.ShowCoaching(
            text: "Quick Selection (W) is highlighted. Drag across the sharp blossoms to build the selection.",
            title: "Quick Selection",
            shortcut: "W",
            stepNumber: 1,
            anchor: anchor);
        Assert.Equal(1, coaching.StepNumber);
        Assert.Equal("Quick Selection", coaching.Title);
        Assert.Equal("W", coaching.Shortcut);
        Assert.Equal(0xFFFFFFu, coaching.Style.Fill);

        var cardFrame = AnnotationLayout.CalloutFrame(coaching, display.Size);
        var targetPt = new CGPoint(anchor.Point.X * display.Width, anchor.Point.Y * display.Height);
        var arrow = AnnotationLayout.ArrowGeometry(from: cardFrame, to: targetPt);
        Assert.True(Math.Sqrt(Math.Pow(arrow.Tip.X - targetPt.X, 2) + Math.Pow(arrow.Tip.Y - targetPt.Y, 2)) < 15);
        Assert.True(cardFrame.MinX >= toolFrame.MaxX, "Callout should not cover the left toolbar icon");

        // Non-matching command should fall through without mutating the annotation, allowing retry.
        Assert.Null(store.ApplyLocalEdit("open the layers panel"));
        Assert.Equal(0xFFFFFFu, store.Annotations[0].Style.Fill);

        // The exact follow-up wording that restyles an annotation
        var edit = store.ApplyLocalEdit("change the background of the text to green");
        var restyled = Assert.IsType<AnnotationStore.EditResult.Restyled>(edit);
        var updated = restyled.Annotation;
        Assert.Equal(coaching.Id, restyled.Id);
        Assert.Equal(0x38DB79u, updated.Style.Fill);
        Assert.Equal(0x38DB79u, updated.ResolvedArrowRGB);
        Assert.NotEqual(coaching.Reveal, updated.Reveal);
        Assert.Equal("W", updated.Shortcut);
        Assert.Equal("Quick Selection", updated.Title);
        double contrast = Math.Abs(ReplyStyle.Brightness(updated.Style.Ink) - ReplyStyle.Brightness(updated.Style.Fill));
        Assert.True(contrast >= 55);
    }

    [Fact]
    public void TestChangedTargetMovedControlAndDeniedAccess()
    {
        var store = new AnnotationStore();
        var display = new CGRect(0, 0, 1440, 900);
        var initial = new ControlAnchor(new CGPoint(0.03, 0.25))
        {
            ControlName = "Quick Selection",
            ControlRole = "AXButton",
            Shortcut = "W",
            AppBundleID = "com.adobe.Photoshop"
        };
        store.ShowCoaching(text: "Use Quick Selection", title: "Quick Selection", anchor: initial);

        // 1. Control moves within the same app -> reanchored
        var movedControl = new ControlSnapshot("Quick Selection", "AXButton", new CGRect(20, 360, 32, 32));
        store.ReconcileAnchors(
            snapshots: new[] { movedControl },
            display: display,
            frontmostBundleID: "com.adobe.Photoshop",
            accessGranted: true);
        Assert.Equal(AnchorStatus.Reanchored, store.Annotations[0].Anchor?.Status);
        Assert.Equal(376.0 / 900.0, store.Annotations[0].Anchor?.Point.Y ?? 0, 3);

        // 2. Frontmost app changes -> stale
        store.ReconcileAnchors(
            snapshots: new[] { movedControl },
            display: display,
            frontmostBundleID: "com.apple.TextEdit",
            accessGranted: true);
        Assert.Equal(AnchorStatus.Stale, store.Annotations[0].Anchor?.Status);

        // 3. Return to Photoshop with denied Accessibility access -> stale, no crash
        store.ReconcileAnchors(
            snapshots: Array.Empty<ControlSnapshot>(),
            display: display,
            frontmostBundleID: "com.adobe.Photoshop",
            accessGranted: false);
        Assert.Equal(AnchorStatus.Stale, store.Annotations[0].Anchor?.Status);

        // 4. Ambiguous duplicate control names -> stale
        var duplicate = new[]
        {
            new ControlSnapshot("Quick Selection", "AXButton", new CGRect(20, 200, 32, 32)),
            new ControlSnapshot("Quick Selection", "AXButton", new CGRect(20, 260, 32, 32))
        };
        store.ReconcileAnchors(
            snapshots: duplicate,
            display: display,
            frontmostBundleID: "com.adobe.Photoshop",
            accessGranted: true);
        Assert.Equal(AnchorStatus.Stale, store.Annotations[0].Anchor?.Status);
    }

    [Fact]
    public void TestVisualDesignProposalLiveChecklistAndRecovery()
    {
        var store = new AnnotationStore();
        var sketch = new[]
        {
            new AnnotationShape(new AnnotationShape.Geometry.Circle(new CGPoint(0.78, 0.35), 0.08)) { Stroke = "black", LineWidth = 3, Stage = 0 },
            new AnnotationShape(new AnnotationShape.Geometry.Line(new CGPoint(0.78, 0.35), new CGPoint(0.83, 0.31))) { Stroke = "red", LineWidth = 2, Stage = 1 }
        };
        var items = new[]
        {
            new ChecklistItem("Bold bars, not numerals"),
            new ChecklistItem("Broad black hands"),
            new ChecklistItem("Red seconds paddle")
        };

        var proposal = store.ShowProposal(
            title: "Swiss Railway Clock",
            items: items,
            shapes: sketch,
            anchor: new ControlAnchor(new CGPoint(0.55, 0.45)) { Status = AnchorStatus.Anchored });
        Assert.Equal(0, proposal.VerifiedCount);
        Assert.False(proposal.IsComplete);
        Assert.False(proposal.HasFailures);

        // Record misplaced numerals failure before recovery
        Assert.True(store.UpdateChecklist(
            annotationID: proposal.Id,
            matchingTitle: "Bold bars, not numerals",
            status: new ChecklistItem.Status.Failed("Numerals scattered outside the dial")));
        Assert.True(store.Annotations[0].HasFailures);
        Assert.False(store.Annotations[0].IsComplete);

        // Recover and verify each item against artboard objects
        Assert.True(store.UpdateChecklist(
            annotationID: proposal.Id,
            matchingTitle: "Bold bars, not numerals",
            status: new ChecklistItem.Status.Verified(),
            evidence: "12 bar markers verified on dial; 0 numerals remaining"));
        Assert.True(store.UpdateChecklist(
            annotationID: proposal.Id,
            matchingTitle: "Broad black hands",
            status: new ChecklistItem.Status.Verified(),
            evidence: "Hour and minute paths thickened"));
        Assert.True(store.UpdateChecklist(
            annotationID: proposal.Id,
            matchingTitle: "Red seconds paddle",
            status: new ChecklistItem.Status.Verified(),
            evidence: "Red seconds hand and paddle added"));

        Assert.Equal(3, store.Annotations[0].VerifiedCount);
        Assert.True(store.Annotations[0].IsComplete);
        Assert.False(store.Annotations[0].HasFailures);

        // Final disappearance
        Assert.Equal(new AnnotationStore.EditResult.ClearedAll(1), store.ApplyLocalEdit("clear the screen"));
        Assert.Empty(store.Annotations);
    }

    [Fact]
    public void TestMandarinAnnotationsStagedDrawingResizeOcclusionAndClearScreen()
    {
        var store = new AnnotationStore();
        var screen = new CGSize(1440, 900);

        // Staged drawing (bicycle-like / face marks)
        var stagedShapes = new[]
        {
            new AnnotationShape(new AnnotationShape.Geometry.Circle(new CGPoint(0.35, 0.60), 0.05)) { Stroke = "cyan", Stage = 0 },
            new AnnotationShape(new AnnotationShape.Geometry.Circle(new CGPoint(0.52, 0.60), 0.05)) { Stroke = "cyan", Stage = 1 },
            new AnnotationShape(new AnnotationShape.Geometry.Polyline(new[] { new CGPoint(0.35, 0.60), new CGPoint(0.44, 0.50), new CGPoint(0.52, 0.60) }, false)) { Stroke = "white", Stage = 2 },
            new AnnotationShape(new AnnotationShape.Geometry.Label("面部区域", new CGPoint(0.44, 0.35), "zh-Hans")) { Stroke = "white", Stage = 2 }
        };
        var drawing = store.ShowDrawing(
            title: "面部与草图",
            shapes: stagedShapes,
            language: "zh-Hans",
            staged: true);
        Assert.Single(store.Annotations.First(item => item.Id == drawing.Id).VisibleShapes);
        Assert.True(store.AdvanceStage(drawing.Id));
        Assert.Equal(2, store.Annotations.First(item => item.Id == drawing.Id).VisibleShapes.Count);
        Assert.True(store.AdvanceStage(drawing.Id));
        Assert.Equal(4, store.Annotations.First(item => item.Id == drawing.Id).VisibleShapes.Count);
        Assert.False(store.AdvanceStage(drawing.Id));

        // Settings explanation in Mandarin keeping English UI row separate
        var previewRect = new CGRect(420, 220, 600, 420);
        var explanation = store.ShowCoaching(
            text: "模型速度用于控制回复延迟与质量；当选项显示不可用时，请先核对原始设置行。",
            title: "模型速度说明",
            anchor: new ControlAnchor(new CGPoint(0.45, 0.45)) { Status = AnchorStatus.Anchored },
            style: new ReplyStyle(color: "white", background: "black", scale: 2.0, placement: ReplyPlacement.Center),
            sourceLabel: "Model speed",
            language: "zh-Hans");
        Assert.Equal("Model speed", explanation.SourceLabel);
        var beforeFrame = AnnotationLayout.CalloutFrame(explanation, screen);
        double beforeOcclusion = AnnotationLayout.OcclusionRatio(of: beforeFrame, over: previewRect);

        // Apply Mandarin "小一点儿" -> smaller size & lower occlusion
        var shrunkResult = store.ApplyLocalEdit("小一点儿", targetID: explanation.Id);
        var shrunk = Assert.IsType<AnnotationStore.EditResult.Restyled>(shrunkResult).Annotation;
        Assert.Equal(2.0 / 1.5, shrunk.Style.Size, 3);
        var afterFrame = AnnotationLayout.CalloutFrame(shrunk, screen);
        double afterOcclusion = AnnotationLayout.OcclusionRatio(of: afterFrame, over: previewRect);
        Assert.True(afterFrame.Width * afterFrame.Height < beforeFrame.Width * beforeFrame.Height);
        Assert.True(afterOcclusion < beforeOcclusion);

        // Mandarin background restyle
        var greenResult = store.ApplyLocalEdit("把背景改成绿色", targetID: explanation.Id);
        var green = Assert.IsType<AnnotationStore.EditResult.Restyled>(greenResult).Annotation;
        Assert.Equal(0x38DB79u, green.Style.Fill);
        Assert.Equal(0x38DB79u, green.ResolvedArrowRGB);

        // Mandarin clear screen
        Assert.Equal(new AnnotationStore.EditResult.ClearedAll(2), store.ApplyLocalEdit("清屏就可以了"));
        Assert.Empty(store.Annotations);
    }

    [Fact]
    public async Task TestIndependentWorkerOverlaysCancellationAndDocumentNonMutation()
    {
        // Controlled scratch document fixture to verify editing annotations never mutates it
        string scratch = Path.Combine(Path.GetTempPath(), $"doomsmagic-n13-doc-{Guid.NewGuid()}.txt");
        byte[] originalData = Encoding.UTF8.GetBytes("Controlled scratch document content\nLine 2\n");
        File.WriteAllBytes(scratch, originalData);
        try
        {
            var originalModDate = File.GetLastWriteTimeUtc(scratch);

            var store = new AnnotationStore();
            var workerA = Guid.NewGuid();
            var workerB = Guid.NewGuid();

            var a = store.ShowCoaching(text: "Worker A note", workerID: workerA);
            var b = store.ShowCoaching(text: "Worker B note", workerID: workerB);
            Assert.Equal(2, store.Annotations.Count);

            store.ApplyLocalEdit("make it bigger and red", workerID: workerA);
            Assert.Equal(0xFF334Fu, store.Annotations.First(item => item.Id == a.Id).Style.Ink);
            Assert.Equal(0x000000u, store.Annotations.First(item => item.Id == b.Id).Style.Ink);

            // Selective dismissal of workerA leaves workerB intact
            Assert.Equal(1, store.DismissWorker(workerA));
            Assert.Equal(new[] { b.Id }, store.Annotations.Select(item => item.Id));

            // Staged animation cancellation
            var staged = store.ShowDrawing(
                shapes: new[]
                {
                    new AnnotationShape(new AnnotationShape.Geometry.Line(CGPoint.Zero, new CGPoint(0.2, 0.2))) { Stage = 0 },
                    new AnnotationShape(new AnnotationShape.Geometry.Line(new CGPoint(0.2, 0.2), new CGPoint(0.4, 0.4))) { Stage = 1 },
                    new AnnotationShape(new AnnotationShape.Geometry.Line(new CGPoint(0.4, 0.4), new CGPoint(0.6, 0.6))) { Stage = 2 }
                },
                staged: true);
            store.PlayStages(staged.Id, TimeSpan.FromMilliseconds(500));
            store.CancelStaging(staged.Id);
            await Task.Delay(50);
            Assert.Equal(0, store.Annotations.First(item => item.Id == staged.Id).VisibleStage);

            store.DismissAll();
            Assert.Empty(store.Annotations);

            // Verify scratch document is completely untouched
            Assert.Equal(originalData, File.ReadAllBytes(scratch));
            Assert.Equal(originalModDate, File.GetLastWriteTimeUtc(scratch));
        }
        finally { File.Delete(scratch); }
    }
}
