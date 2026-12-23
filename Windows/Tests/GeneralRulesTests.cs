namespace DoomsMagic;

public class GeneralRulesTests
{
    static UserDefaults MakeIsolatedDefaults() =>
        new(Path.Combine(AppPaths.Data, "rules-" + Guid.NewGuid().ToString("N") + ".json"));

    static T Unwrap<T>(T? value) where T : class
    {
        Assert.NotNull(value);
        return value!;
    }

    static RuleTrigger Instruction => new RuleTrigger.Instruction();
    static RuleScope Durable => new RuleScope.Durable();
    static RuleScope Session => new RuleScope.Session();

    [Fact]
    public void TestLegacyAndV1StoredRulePreservation()
    {
        var defaults = MakeIsolatedDefaults();

        // 1. Legacy soundRule.* key migration
        defaults.Set("Exit full screen", SoundCue.Snap.LegacyKey);
        var migrated = Rule.Load(defaults);
        Assert.Single(migrated);
        Assert.Equal(new RuleTrigger.Sound(SoundCue.Snap), migrated[0].Trigger);
        Assert.Equal("Exit full screen", migrated[0].Task);
        Assert.Equal(Durable, migrated[0].Scope);

        // 2. Stored v1 JSON without new optional fields (scope, speechCondition, markerPlacement, revision)
        const string v1JSON = """
        [
          {
            "id": "11111111-1111-1111-1111-111111111111",
            "trigger": { "instruction": {} },
            "task": "Use Outlook for email.",
            "enabled": true
          },
          {
            "id": "22222222-2222-2222-2222-222222222222",
            "trigger": { "phrase": { "_0": "morning" } },
            "task": "Open Calendar",
            "enabled": false
          }
        ]
        """;
        defaults.Set(Encoding.UTF8.GetBytes(v1JSON), Rule.StorageKey);
        var loaded = Rule.Load(defaults);
        Assert.Equal(2, loaded.Count);
        Assert.Equal("Use Outlook for email.", loaded[0].Task);
        Assert.Equal(Durable, loaded[0].Scope);
        Assert.Equal(0, loaded[0].Revision);
        Assert.Null(loaded[0].SpeechCondition);
        Assert.Equal(new RuleTrigger.Phrase("morning"), loaded[1].Trigger);
        Assert.False(loaded[1].Enabled);
    }

    [Fact]
    public void TestEditablePreferencesSaveReadbackFreshSessionConflictAndRemoval()
    {
        var defaults = MakeIsolatedDefaults();

        // Edit & save standing preference
        var firstLaunch = new RuleStore(defaults);
        var outlook = firstLaunch.Save(new Rule(Instruction, "Use Outlook for email.", scope: Durable));
        Assert.Single(firstLaunch.DurableRules);

        // Fresh session readback
        var freshLaunch = new RuleStore(defaults);
        Assert.Equal(new[] { "Use Outlook for email." }, freshLaunch.DurableRules.Select(rule => rule.Task));

        // Unspecified email draft resolves Outlook
        Assert.Equal("Outlook", freshLaunch.PreferredApp("email", request: "Draft an email to Sam about Friday"));
        string unspecifiedPrompt = freshLaunch.ModelRequest("Draft an email to Sam about Friday");
        Assert.Contains("Use Outlook for email.", unspecifiedPrompt);
        Assert.Contains("Current request: Draft an email to Sam about Friday", unspecifiedPrompt);

        // Single-turn explicit override respects current request without mutating stored rule
        Assert.Equal("Gmail", freshLaunch.PreferredApp("email", request: "Draft an email to Sam in Gmail"));
        Assert.Equal("Outlook", freshLaunch.PreferredApp("email"));

        // Conflict trial: add contradictory preference for email
        var gmail = freshLaunch.Save(new Rule(Instruction, "Use Gmail for email.", scope: Durable));
        Assert.Single(freshLaunch.Conflicts);
        Assert.Equal(RuleConflictKind.DomainPreference, freshLaunch.Conflicts[0].Kind);
        Assert.Equal("email", freshLaunch.Conflicts[0].Domain);
        Assert.Equal(gmail.Id, freshLaunch.Conflicts[0].Winner.Id);
        Assert.Equal(outlook.Id, freshLaunch.Conflicts[0].Loser.Id);
        Assert.Equal("Gmail", freshLaunch.PreferredApp("email"));

        // Resolved modelRequest includes only the winning preference
        string resolvedPrompt = freshLaunch.ModelRequest("Draft a reply to Leah");
        Assert.Contains("Use Gmail for email.", resolvedPrompt);
        Assert.DoesNotContain("Use Outlook for email.", resolvedPrompt);

        // Pause winning rule -> conflict clears and Outlook resumes
        freshLaunch.Pause(gmail.Id);
        Assert.Empty(freshLaunch.Conflicts);
        Assert.Equal("Outlook", freshLaunch.PreferredApp("email"));

        // Resume winning rule -> Gmail wins again
        freshLaunch.Resume(gmail.Id);
        Assert.Single(freshLaunch.Conflicts);
        Assert.Equal("Gmail", freshLaunch.PreferredApp("email"));

        // Removal trial: delete both and verify fresh session has zero residual preference
        freshLaunch.Remove(gmail.Id);
        freshLaunch.Remove(outlook.Id);
        var afterRemoval = new RuleStore(defaults);
        Assert.Empty(afterRemoval.Rules);
        Assert.Null(afterRemoval.PreferredApp("email"));
        Assert.Equal("Draft an email to Sam", afterRemoval.ModelRequest("Draft an email to Sam"));
    }

    [Fact]
    public void TestMemorySurfaceScoresAcrossRoundsDraftPauseResetAndFreshLaunch()
    {
        var defaults = MakeIsolatedDefaults();

        var store = new RuleStore(defaults);
        store.Save(new Rule(Instruction, "Use Outlook for email.", scope: Durable));
        store.Save(new Rule(Instruction, "Keep answers brief for this demo", scope: Session));

        // "give us a score of zero"
        var zeroCmd = Unwrap(RuleDirective.Parse("give us a score of zero"));
        store.Apply(zeroCmd);
        Assert.Equal(0, store.Memory.Score("Player 1"));
        Assert.Equal(0, store.Memory.Score("Player 2"));

        // Proceed to round 2 and update score; compare round 2 with round 1
        store.Apply(Unwrap(RuleDirective.Parse("next round")));
        store.Apply(Unwrap(RuleDirective.Parse("add 1 to Player 1's score")));
        var history = store.Memory.ScoreHistory();
        Assert.Equal(2, history.Count);
        Assert.Equal(1, history[0].Round);
        Assert.Equal(0, history[0].Scores["Player 1"]);
        Assert.Equal(2, history[1].Round);
        Assert.Equal(1, history[1].Scores["Player 1"]);
        Assert.Equal(0, history[1].Scores["Player 2"]);

        // Draft preserved across usage pause, separated from durable standing instructions in modelRequest
        store.Memory.SaveDraft("Meeting agenda: Q4 roadmap", key: "email-draft");
        Assert.Equal("Meeting agenda: Q4 roadmap", store.Memory.Draft(key: "email-draft"));
        string prompt = store.ModelRequest("Continue the round");
        Assert.Contains("Standing user instructions", prompt);
        Assert.Contains("Temporary session context (current task only):", prompt);
        Assert.Contains("Meeting agenda: Q4 roadmap", prompt);

        // Reset memory clears retained task state but preserves durable standing preferences
        Assert.False(store.Memory.IsEmpty);
        store.Apply(Unwrap(RuleDirective.Parse("Reset Doom's Magic's memory")));
        Assert.True(store.Memory.IsEmpty);
        Assert.Empty(store.Memory.ScoreHistory());
        Assert.Null(store.Memory.Draft(key: "email-draft"));
        Assert.Equal(new[] { "Use Outlook for email." }, store.DurableRules.Select(rule => rule.Task));

        // Fresh launch persistence check: durable rules survive, session rules and task memory do not
        var relaunched = new RuleStore(defaults);
        Assert.Equal(new[] { "Use Outlook for email." }, relaunched.DurableRules.Select(rule => rule.Task));
        Assert.Empty(relaunched.SessionRules);
        Assert.True(relaunched.Memory.IsEmpty);
    }

    [Fact]
    public void TestConditionalSpeechMarkerDuringUnrelatedTaskRepositionAndStop()
    {
        var defaults = MakeIsolatedDefaults();

        var store = new RuleStore(defaults);

        // Trigger phrasing
        var directive = Unwrap(RuleDirective.Parse(
            "Every time that I say something that sounds like a false start or a filler word, can you please mark it on top of my head?"));
        var saved = Assert.IsType<RuleDirectiveResult.SavedSpeechMarker>(store.Apply(directive));
        var markerRule = saved.Rule;
        Assert.Equal(new SpeechMarkerCondition.FillerOrFalseStart(), markerRule.Condition);
        Assert.Equal(new MarkerPlacement.AboveSpeaker("my head"), markerRule.Placement);
        Assert.Equal(Session, markerRule.Scope);

        // Bind speaker attribution to Alex for multi-speaker test
        markerRule = markerRule with { TargetSpeaker = "Alex" };
        store.Markers.AddRule(markerRule);

        // Non-matching clean utterance does not trigger
        var cleanHits = store.Markers.Evaluate(new SpeechUtterance("Let's test the drawing canvas", speaker: "Alex"));
        Assert.Empty(cleanHits);

        // Other speaker (Peter) does not trigger Alex's rule
        var otherSpeakerHits = store.Markers.Evaluate(new SpeechUtterance("Um, uh, I was— I mean", speaker: "Peter"));
        Assert.Empty(otherSpeakerHits);

        // Media playback & assistant TTS are suppressed (no false positives)
        Assert.Empty(store.Markers.Evaluate(new SpeechUtterance("Um, uh", speaker: "Alex", isMediaPlayback: true)));
        Assert.Empty(store.Markers.Evaluate(new SpeechUtterance("Um, uh", speaker: "Alex", isAssistantSpeech: true)));

        // Matching utterance from Alex updates marker with filler count + false start
        var firstHits = store.Markers.Evaluate(new SpeechUtterance(
            "Um, I was— I mean, um, let's check the layout",
            speaker: "Alex",
            timestamp: 75.34));
        Assert.Single(firstHits);
        Assert.Equal("Um ×2 · false start", firstHits[0].BadgeText);
        Assert.Equal(new MarkerPlacement.AboveSpeaker("my head"), firstHits[0].Placement);

        // Reposition above Alex, then above the left tile
        var moveAboveAlex = Unwrap(RuleDirective.Parse("Move the mark above Alex"));
        Assert.Equal(new RuleDirectiveResult.RepositionedMarker(new MarkerPlacement.AboveSpeaker("Alex")), store.Apply(moveAboveAlex));
        Assert.Equal(new MarkerPlacement.AboveSpeaker("Alex"), store.Markers.ActiveMarkers[markerRule.Id].Placement);

        var moveAboveTile = Unwrap(RuleDirective.Parse("Put the marker above the left tile"));
        Assert.Equal(new RuleDirectiveResult.RepositionedMarker(new MarkerPlacement.AboveTile("left tile")), store.Apply(moveAboveTile));
        Assert.Equal(new MarkerPlacement.AboveTile("left tile"), store.Markers.ActiveMarkers[markerRule.Id].Placement);

        // Unrelated drawing task runs concurrently while speech marker emits fresh updates
        store.Memory.SetFact("drawing", "concentric circles", taskID: "paint-task");
        var partialID = Guid.NewGuid();
        var secondHits = store.Markers.Evaluate(new SpeechUtterance(
            id: partialID,
            text: "Uh, draw concentric circles",
            speaker: "Alex",
            isFinal: false,
            timestamp: 78.52));
        Assert.Single(secondHits);
        Assert.Equal("UH", secondHits[0].BadgeText);
        Assert.Equal(new MarkerPlacement.AboveTile("left tile"), secondHits[0].Placement);
        Assert.Equal("concentric circles", store.Memory.Fact("drawing", taskID: "paint-task"));

        // Streaming partial revision of the same utterance does not double-count
        var duplicatePartial = store.Markers.Evaluate(new SpeechUtterance(
            id: partialID,
            text: "Uh, draw concentric circles in blue",
            speaker: "Alex",
            isFinal: true,
            timestamp: 78.60));
        Assert.Empty(duplicatePartial);

        // Discourse-marker "like" matches while normal verb "I like apples" does not
        Assert.Empty(store.Markers.Evaluate(new SpeechUtterance("I like concentric circles", speaker: "Alex")));
        var likeHits = store.Markers.Evaluate(new SpeechUtterance("So, like, make it bigger", speaker: "Alex"));
        Assert.Equal("LIKE", likeHits.FirstOrDefault()?.BadgeText);

        // Pause -> no hits; Resume -> hits resume
        store.Markers.Pause(markerRule.Id);
        Assert.Empty(store.Markers.Evaluate(new SpeechUtterance("Um, wait no", speaker: "Alex")));
        store.Markers.Resume(markerRule.Id);
        Assert.Single(store.Markers.Evaluate(new SpeechUtterance("Um, wait no", speaker: "Alex")));

        // Stop / delete speech markers -> zero residual triggers afterward
        var stopCmd = Unwrap(RuleDirective.Parse("Stop marking filler words"));
        Assert.Equal(new RuleDirectiveResult.StoppedMarkers(), store.Apply(stopCmd));
        Assert.Empty(store.Markers.Rules);
        Assert.Empty(store.Markers.Evaluate(new SpeechUtterance("Um, uh, I was— I mean", speaker: "Alex")));
    }

    [Fact]
    public void TestContradictoryInstructionsScopePrecedenceAndSimultaneousTriggers()
    {
        var defaults = MakeIsolatedDefaults();

        var store = new RuleStore(defaults);

        // Polarity contradiction: Always vs Never
        var alwaysBullets = store.Save(new Rule(Instruction, "Always use bullet points"));
        var neverBullets = store.Save(new Rule(Instruction, "Never use bullet points"));
        Assert.Single(store.Conflicts);
        Assert.Equal(RuleConflictKind.Polarity, store.Conflicts[0].Kind);
        Assert.Equal(neverBullets.Id, store.Conflicts[0].Winner.Id);
        Assert.Equal(alwaysBullets.Id, store.Conflicts[0].Loser.Id);

        string prompt = store.ModelRequest("Summarize the notes");
        Assert.Contains("Never use bullet points", prompt);
        Assert.DoesNotContain("Always use bullet points", prompt);

        // Scope precedence: session > app > durable
        store.Save(new Rule(Instruction, "Use Thunderbird for email.", scope: Durable));
        store.Save(new Rule(Instruction, "Use Outlook for email.", scope: new RuleScope.Application("Edge")));
        Assert.Equal("Thunderbird", store.PreferredApp("email", activeApp: "Notepad"));
        Assert.Equal("Outlook", store.PreferredApp("email", activeApp: "Edge"));

        store.Apply(Unwrap(RuleDirective.Parse("For this session, use Fastmail for email.")));
        Assert.Equal("Fastmail", store.PreferredApp("email", activeApp: "Edge"));

        // Clearing session rules restores durable & app-scoped preferences
        store.Apply(Unwrap(RuleDirective.Parse("Clear session rules")));
        Assert.Equal("Thunderbird", store.PreferredApp("email", activeApp: "Notepad"));
        Assert.Equal("Outlook", store.PreferredApp("email", activeApp: "Edge"));

        // Simultaneous triggers + reentrancy guard
        store.Save(new Rule(new RuleTrigger.Phrase("focus"), "Mute notifications", scope: Durable));
        store.Save(new Rule(new RuleTrigger.Phrase("focus"), "Open Notes", scope: Session));

        var firedTasks = new List<string>();
        var matched = store.FireSimultaneousTriggers(new RuleTrigger.Phrase("FOCUS!"), rule =>
        {
            firedTasks.Add(rule.Task);
            // Simulated reentrant trigger must not infinitely loop
            var nested = store.FireSimultaneousTriggers(new RuleTrigger.Phrase("focus"),
                _ => Assert.Fail("Reentrant trigger should be blocked"));
            Assert.Empty(nested);
        });
        Assert.Equal(2, matched.Count);
        Assert.Equal(new[] { "Mute notifications", "Open Notes" }, firedTasks);

        // Simultaneous speech marker rules on one utterance
        var engine = new SpeechMarkerEngine();
        engine.AddRule(new SpeechMarkerRule(label: "Fillers", condition: new SpeechMarkerCondition.FillerWords(),
            placement: new MarkerPlacement.AboveSpeaker("Alex")));
        engine.AddRule(new SpeechMarkerRule(label: "Keywords", condition: new SpeechMarkerCondition.Keywords(new[] { "ship" }),
            placement: new MarkerPlacement.TopOverlay()));
        var simultaneousHits = engine.Evaluate(new SpeechUtterance("Um, let's ship this today"));
        Assert.Equal(2, simultaneousHits.Count);
        Assert.Equal(new HashSet<string> { "UM", "SHIP" }, simultaneousHits.Select(hit => hit.BadgeText).ToHashSet());
    }

    [Fact]
    public void TestDirectivesReplacePauseResumeAndInvalidPatterns()
    {
        var defaults = MakeIsolatedDefaults();

        var store = new RuleStore(defaults);
        store.Apply(Unwrap(RuleDirective.Parse("When I snap, exit full screen")));
        Assert.Equal("Exit full screen", store.Rules.FirstOrDefault()?.Task);

        // Replace
        var replaceCmd = Unwrap(RuleDirective.Parse("Change the snap rule to Dismiss reply"));
        var updated = Assert.IsType<RuleDirectiveResult.Replaced>(store.Apply(replaceCmd)).Rule;
        Assert.Equal("Dismiss reply", updated.Task);

        // Pause & Resume via directive
        store.Apply(Unwrap(RuleDirective.Parse("Pause the snap rule")));
        Assert.False(store.Rules[0].Enabled);
        store.Apply(Unwrap(RuleDirective.Parse("Resume the snap rule")));
        Assert.True(store.Rules[0].Enabled);

        // Delete non-existent rule returns .notFound cleanly
        var missing = store.Apply(Unwrap(RuleDirective.Parse("Forget the nonexistent rule")));
        Assert.Equal(new RuleDirectiveResult.NotFound("nonexistent"), missing);

        // Invalid regex condition fails safely without crashing
        var invalidRegex = new SpeechMarkerCondition.Regex("[unclosed");
        Assert.False(invalidRegex.IsValid);
        Assert.Empty(invalidRegex.Matches("um hello"));

        // Non-rule question is not misparsed
        Assert.Null(RuleDirective.Parse("What happens when I say hello?"));
    }
}

public class RuleStorageTests
{
    [Fact]
    public void RulesKeepTheStoredShapeOfTheMacApp()
    {
        var defaults = new UserDefaults();
        var rules = new[]
        {
            new Rule(new RuleTrigger.Sound(SoundCue.Clap), "Dismiss reply", enabled: false,
                scope: new RuleScope.Application("Notepad"), revision: 4),
            new Rule(new RuleTrigger.Instruction(), "Mark fillers",
                speechCondition: new SpeechMarkerCondition.Keywords(new[] { "ship", "launch" }),
                markerPlacement: new MarkerPlacement.Custom("Corner")),
            new Rule(new RuleTrigger.Application("Notepad"), "Open Calendar",
                speechCondition: new SpeechMarkerCondition.Regex("a+"), markerPlacement: new MarkerPlacement.AboveTile("left tile")),
            new Rule(new RuleTrigger.Phrase("focus"), "Not kept", scope: new RuleScope.Session())
        };
        var saved = Rule.Save(rules, defaults);
        Assert.Equal(3, saved.Count);
        string json = Encoding.UTF8.GetString(defaults.Data(Rule.StorageKey)!);
        Assert.Contains("""{"sound":{"_0":"clapping"}}""", json);
        Assert.Contains("""{"application":{"_0":"Notepad"}}""", json);
        Assert.Contains("""{"keywords":{"_0":["ship","launch"]}}""", json);
        Assert.Contains("""{"custom":{"label":"Corner"}}""", json);
        Assert.Contains("""{"durable":{}}""", json);
        Assert.Equal(rules.Take(3), Rule.Load(defaults));
    }

    [Fact]
    public void CasesEncodeTheSameWhenTheirOwnTypeIsNamed()
    {
        Assert.Equal("""{"phrase":{"_0":"hi"}}""", Json.Encode(new RuleTrigger.Phrase("hi")));
        Assert.Equal("""{"session":{}}""", Json.Encode(new RuleScope.Session()));
        Assert.Equal("\"finger_snapping\"", Json.Encode(SoundCue.Snap));
        Assert.Equal(new RuleTrigger.Sound(SoundCue.Snap), Json.Decode<RuleTrigger>("""{"sound":{"_0":"finger_snapping"}}"""));
        var marker = new SpeechMarkerRule(label: "Fillers", condition: new SpeechMarkerCondition.FillerWords(), targetSpeaker: "me");
        Assert.Equal(marker, Json.Decode<SpeechMarkerRule>(Json.Encode(marker)));
        var item = new TaskMemoryItem("Player 1", "2", numericValue: 2, kind: TaskMemoryKind.Score);
        Assert.Equal(item, Json.Decode<TaskMemoryItem>(Json.Encode(item)));
        Assert.Contains("\"kind\":\"score\"", Json.Encode(item));
    }

    [Fact]
    public void DamagedStoredRulesLoadAsNone()
    {
        var defaults = new UserDefaults();
        defaults.Set(Encoding.UTF8.GetBytes("""[{"trigger":{"gesture":{}},"task":"x"}]"""), Rule.StorageKey);
        Assert.Empty(Rule.Load(defaults));
        string good = Json.Encode(new Rule(new RuleTrigger.Phrase("a"), "x"));
        Assert.Single(JsonSerializer.Deserialize<List<Rule>>("[" + good + "]", Json.Options)!);
        string repeated = good.Insert(good.IndexOf("\"task\"", StringComparison.Ordinal), "\"task\":\"y\",");
        foreach (string damaged in new[] { "[null]", "[" + repeated + "]", "[" + good + ",null]" })
        {
            defaults.Set(Encoding.UTF8.GetBytes(damaged), Rule.StorageKey);
            Assert.Empty(Rule.Load(defaults));
            Assert.Empty(new RuleStore(defaults).Rules);
            defaults.Set(Encoding.UTF8.GetBytes("""[{"trigger":{"gesture":{}},"task":"x"}]"""), Rule.StorageKey);
        }
        defaults.Set("Exit full screen", SoundCue.Snap.LegacyKey);
        Assert.Empty(Rule.Load(defaults));
    }

    [Fact]
    public void RuleCommandsKeepTheirGrammar()
    {
        Assert.Equal(new RuleCommand.List(), RuleCommand.From("Please show my rules."));
        Assert.Equal(new RuleCommand.Forget("snap"), RuleCommand.From("forget the snap rule"));
        Assert.Equal(new RuleCommand.Save(new RuleTrigger.Phrase("focus mode"), "Open Notepad"),
            RuleCommand.From("When I say “focus mode”, Open Notepad"));
        Assert.Equal(new RuleCommand.Save(new RuleTrigger.Application("Notepad"), "Start a list"),
            RuleCommand.From("Whenever I open Notepad then Start a list"));
        Assert.Equal(new RuleCommand.Save(new RuleTrigger.Phrase("gm"), "Good morning, team"),
            RuleCommand.From("Add a rule: gm => Good morning, team"));
        Assert.Equal(new RuleCommand.Save(new RuleTrigger.Sound(SoundCue.Clap), "Enter full screen"),
            RuleCommand.From("Go fullscreen when I clap my hands."));
        Assert.Equal(new RuleCommand.Save(new RuleTrigger.Instruction(), "Always answer in metric units"),
            RuleCommand.From("Always answer in metric units"));
        Assert.Equal(new RuleCommand.Save(new RuleTrigger.Instruction(), "I work in Pacific time"),
            RuleCommand.From("Remember that I work in Pacific time"));
        Assert.Null(RuleCommand.From("Did you hear me snap?"));
        Assert.Null(RuleCommand.From("Open Notepad"));
        Assert.Equal(NativeRuleAction.Exit, NativeRuleAction.From("Leave full-screen!"));
        Assert.Null(NativeRuleAction.From("Toggle full screen"));
    }

    [Fact]
    public void NegativeNumbersInRepliesUseAPlainMinusInEveryLanguage()
    {
        var saved = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("sv-SE");
        try
        {
            var store = new TaskMemoryStore();
            Assert.Equal("Score set to -3 for Ana.", store.Apply(new TaskMemoryCommand.SetScore(new[] { "Ana" }, -3, "game")));
            Assert.Equal("Ana score is now -5.", store.Apply(new TaskMemoryCommand.AdjustScore("Ana", -2, "game")));
            Assert.Equal("Scroll -240 (wheel delta, 120 per notch)", new Step("scroll", X: .5, Y: .5, Pixels: -240).Label);
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = saved; }
    }

    [Fact]
    public void SoundRulesAreHeardInTurkishAndAzerbaijaniToo()
    {
        var saved = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            foreach (string culture in new[] { "tr-TR", "az-Latn-AZ" })
            {
                System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo(culture);
                Assert.NotNull(RuleCommand.From("If I snap, exit full screen"));
                Assert.NotNull(RuleCommand.From("When I snap, exit full screen"));
                Assert.NotNull(RuleCommand.From("If I say lunch, write a note saying LUNCH"));
            }
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = saved; }
        // A stored Regex keeps the culture it was made in, so each must ignore culture.
        foreach (var type in new[] { typeof(RuleConflictDetector), typeof(RuleResolver), typeof(RuleStore), typeof(RuleCommand) })
            foreach (var field in type.GetFields(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)
                .Where(field => field.FieldType == typeof(Regex)))
                Assert.True(((Regex)field.GetValue(null)!).Options.HasFlag(RegexOptions.CultureInvariant), field.Name);
    }
}
