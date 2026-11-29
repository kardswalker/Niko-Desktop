namespace NikoDesktop.Tests;

public class DirectorTests
{
    [Fact]
    public async Task RunsInOrder()
    {
        var rig = new Rig();
        var r = await rig.Run("""
            {"face":"smile"},{"say":"你好"},{"turn":"left"},{"emote":"hop"},{"sound":"ding"},{"move":"left"},
            {"wait":0},{"say":{"text":"再见","face":"sad"}}
            """);
        Assert.Equal(EndReason.Completed, r.Reason);
        Assert.Equal([
            "setface smile", "say smile 你好", "turn Left", "emote hop", "sound ding", "move NamedTarget { Name = left }",
            "say sad 再见 (last)"], rig.Lines);
        Assert.Equal([true, false], rig.Pet.RunningChanges);
        Assert.Equal(1, rig.Dialog.Ended);
        Assert.Contains("mark", rig.Log.Lines);
    }

    [Fact]
    public async Task UnknownFaceShowsNormal()
    {
        var rig = new Rig();
        await rig.Run("""{"say":{"text":"a","face":"grin"}}""");
        Assert.Equal(["say normal a (last)"], rig.Lines);
    }

    [Fact]
    public async Task WhenSkips()
    {
        var rig = new Rig();
        await rig.Run("""{"say":"跳过","when":"false"},{"say":"早上好","when":"now.hour < 12"},{"say":"坏的","when":"vars.a.b"}""");
        Assert.Equal(["say - 早上好"], rig.Lines.Take(1));
        Assert.DoesNotContain(rig.Lines, l => l.Contains("跳过") || l.Contains("坏的"));
    }

    [Fact]
    public async Task IntoWritesVars()
    {
        var rig = new Rig();
        rig.Dialog.Answers.Enqueue("薄煎饼");
        await rig.Run("""{"ask":"你喜欢什么？","into":"food"},{"say":"你喜欢${vars.food}！","when":"vars.food.includes('煎饼')"},{"move":"left","into":"m"},{"say":"${vars.m.ok}"}""");
        Assert.Contains("say - 你喜欢薄煎饼！", rig.Lines);
        Assert.Contains("say - true (last)", rig.Lines);
    }

    [Fact]
    public async Task IfElse()
    {
        var rig = new Rig();
        await rig.Run("""{"if":"user.name === '小明'","then":[{"say":"是你"}],"else":[{"say":"不是"}]},{"if":"false","then":[{"say":"x"}],"else":[{"say":"否"}]}""");
        Assert.Equal(["say - 是你", "say - 否 (last)"], rig.Lines);
    }

    [Fact]
    public async Task Repeat()
    {
        var rig = new Rig();
        await rig.Run("""{"repeat":3,"do":[{"emote":"hop"},{"say":"跳"}]}""");
        Assert.Equal(["emote hop", "say - 跳", "emote hop", "say - 跳", "emote hop", "say - 跳 (last)"], rig.Lines);
    }

    [Fact]
    public async Task StopEndsEverything()
    {
        var rig = new Rig();
        var r = await rig.Run("""{"repeat":3,"do":[{"say":"一次"},{"stop":true}]},{"say":"不会"}""");
        Assert.Equal(EndReason.Stopped, r.Reason);
        Assert.Equal(["say - 一次"], rig.Lines);
    }

    [Fact]
    public async Task CloseDialogEnds()
    {
        var rig = new Rig();
        var r = await rig.Run("""{"say":"拜拜"},{"close_dialog":true}""");
        Assert.Equal(EndReason.Stopped, r.Reason);
        Assert.Equal(["say - 拜拜", "close"], rig.Lines);
    }

    [Fact]
    public async Task ChoicePicked()
    {
        var rig = new Rig();
        rig.Dialog.Choices.Enqueue(1);
        var r = await rig.Run("""
            {"say":"要我放点轻音乐吗？"},
            {"choice":[{"label":"好","do":[{"say":"那我来哼一段"}]},{"label":"不用了","do":[{"say":"好吧"}]}],"timeout":30,"into":"c"},
            {"say":"你选了 ${vars.c}"}
            """);
        Assert.Equal(EndReason.Completed, r.Reason);
        Assert.Equal(["say - 要我放点轻音乐吗？", "choice 好/不用了 30", "say - 好吧", "say - 你选了 1 (last)"], rig.Lines);
        Assert.Equal(["（你问“要我放点轻音乐吗？”，玩家选了“不用了”。）"], r.Notes);
        Assert.Equal(r.Notes, rig.Session.Notes.Items);
    }

    [Fact]
    public async Task ChoiceTimeoutRunsOnTimeout()
    {
        var rig = new Rig();
        rig.Dialog.Choices.Enqueue(-1);
        var r = await rig.Run("""
            {"say":"要我放点轻音乐吗？"},
            {"choice":[{"label":"好"},{"label":"不用"}],"on_timeout":[{"say":"那就不放了"}],"into":"c"},
            {"say":"${vars.c}"}
            """);
        Assert.Equal(EndReason.Completed, r.Reason);
        Assert.Equal(["say - 要我放点轻音乐吗？", "choice 好/不用 60", "say - 那就不放了", "say - -1 (last)"], rig.Lines);
        Assert.Equal(["（你问“要我放点轻音乐吗？”，玩家没有选择。）"], r.Notes);
    }

    [Fact]
    public async Task ChoiceTimeoutWithoutOnTimeoutEndsScript()
    {
        var rig = new Rig();
        rig.Dialog.Choices.Enqueue(-1);
        var r = await rig.Run("""{"choice":[{"label":"a"},{"label":"b"}]},{"say":"不会"}""");
        Assert.Equal(EndReason.TimedOut, r.Reason);
        Assert.Equal(["（你给出选项“a”“b”，玩家没有选择。）"], r.Notes);
        Assert.DoesNotContain(rig.Lines, l => l.Contains("不会"));
    }

    [Fact]
    public async Task ChoiceLabelsInterpolated()
    {
        var rig = new Rig();
        await rig.Run("""{"choice":[{"label":"${user.name}好"},{"label":"b"}]}""");
        Assert.Equal("choice 小明好/b 60", rig.Lines[0]);
    }

    [Fact]
    public async Task InterruptedMoveContinues()
    {
        var rig = new Rig();
        rig.Pet.MoveResults.Enqueue(StepResult.Fail(StepCodes.Interrupted));
        var r = await rig.Run("""{"move":"right_edge","into":"m"},{"say":"${vars.m.code}"}""");
        Assert.Equal(EndReason.Completed, r.Reason);
        Assert.Equal("say - interrupted (last)", rig.Lines[^1]);
    }

    [Fact]
    public async Task CancelByToken()
    {
        var rig = new Rig();
        rig.Pet.HangOnMove = true;
        using var cts = new CancellationTokenSource();
        var run = rig.Run("""{"move":"left"},{"say":"不会"}""", cts.Token);
        await Task.Delay(50);
        cts.Cancel();
        var r = await run;
        Assert.Equal(EndReason.Cancelled, r.Reason);
        Assert.DoesNotContain(rig.Lines, l => l.Contains("不会"));
        Assert.False(rig.Pet.Running);
        Assert.False(rig.Director.IsRunning);
    }

    [Fact]
    public async Task UserClosingDialogCancels()
    {
        var rig = new Rig();
        rig.Dialog.Choices.Enqueue(null);    // waits forever
        var run = rig.Run("""{"say":"选一个"},{"choice":[{"label":"a"},{"label":"b"}]},{"say":"不会"}""");
        await Task.Delay(50);
        Assert.True(rig.Director.IsRunning);
        rig.Dialog.UserCloses();
        var r = await run;
        Assert.Equal(EndReason.Cancelled, r.Reason);
        Assert.DoesNotContain(rig.Lines, l => l.Contains("不会"));
        Assert.Equal(0, rig.Dialog.Ended);
    }

    [Fact]
    public async Task CancelCurrent()
    {
        var rig = new Rig();
        rig.Pet.HangOnMove = true;
        var run = rig.Run("""{"move":"left"}""");
        await Task.Delay(50);
        rig.Director.CancelCurrent("测试");
        Assert.Equal(EndReason.Cancelled, (await run).Reason);
    }

    [Fact]
    public async Task RuntimeStepLimit()
    {
        var rig = new Rig();
        // 10 × 10 × 3 = 300 steps at run time, though only 4 statically.
        var r = await rig.Run("""{"repeat":10,"do":[{"repeat":10,"do":[{"turn":"left"},{"turn":"right"}]}]}""");
        Assert.Equal(EndReason.LimitExceeded, r.Reason);
        Assert.Equal("limit.runtime_steps", r.Detail);
        Assert.InRange(rig.Lines.Count, 150, 200);
    }

    [Fact]
    public async Task RuntimeDurationLimit()
    {
        var rig = new Rig();
        rig.Director.TimeOffset = TimeSpan.FromSeconds(121);
        var r = await rig.Run("""{"say":"a"}""");
        Assert.Equal(EndReason.LimitExceeded, r.Reason);
        Assert.Equal("limit.runtime", r.Detail);
    }

    [Fact]
    public async Task AiSayUsesModel()
    {
        var rig = new Rig();
        await rig.Run("""{"ai_say":{"hint":"打招呼","fallback":"你好","face":"normal"}}""");
        Assert.Equal(["say smile 模型说：打招呼 (last)"], rig.Lines);
        Assert.Equal([new AiSayRequest("打招呼", "normal")], rig.AiRequests);
    }

    [Fact]
    public async Task AiSayFailureUsesFallback()
    {
        var rig = new Rig { AiSay = (_, _) => throw new InvalidOperationException("没有网络") };
        var r = await rig.Run("""{"ai_say":{"hint":"打招呼","fallback":"你好，${user.name}","face":"smile"}}""");
        Assert.Equal(EndReason.Completed, r.Reason);
        Assert.Equal(["say smile 你好，小明 (last)"], rig.Lines);
    }

    [Fact]
    public async Task AiSayNotOkUsesFallbackWithNormalFace()
    {
        var rig = new Rig { AiSay = (_, _) => Task.FromResult(new AiSayResult(false, "", "")) };
        await rig.Run("""{"ai_say":{"hint":"h","fallback":"备用"}}""");
        Assert.Equal(["say normal 备用 (last)"], rig.Lines);
    }

    [Fact]
    public async Task AiSayTimeoutUsesFallback()
    {
        var rig = new Rig { AiSay = async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return null!; } };
        rig.Director.AiSayTimeout = TimeSpan.FromMilliseconds(100);   // 20 s in the program
        var run = rig.Run("""{"ai_say":{"hint":"h","fallback":"备用"}}""");
        var done = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(run, done);
        Assert.Equal(["say normal 备用 (last)"], rig.Lines);
    }

    [Fact]
    public async Task AiSaySameHintIsReused()
    {
        var rig = new Rig();
        await rig.Run("""{"ai_say":{"hint":"同一个","fallback":"f"}},{"ai_say":{"hint":"同一个","fallback":"f"}},{"ai_say":{"hint":"另一个","fallback":"f"}}""");
        Assert.Equal(2, rig.AiRequests.Count);
        Assert.Equal(2, rig.Lines.Count(l => l.Contains("模型说：同一个")));
    }

    [Fact]
    public async Task AiSayLimitedToThree()
    {
        var rig = new Rig();
        await rig.Run("""
            {"ai_say":{"hint":"1","fallback":"f1"}},{"ai_say":{"hint":"2","fallback":"f2"}},
            {"ai_say":{"hint":"3","fallback":"f3"}},{"ai_say":{"hint":"4","fallback":"f4"}}
            """);
        Assert.Equal(3, rig.AiRequests.Count);
        Assert.Equal("say normal f4 (last)", rig.Lines[^1]);
    }

    [Fact]
    public async Task InteractionNotesForAsk()
    {
        var rig = new Rig();
        rig.Dialog.Answers.Enqueue("爵士乐");
        rig.Dialog.Answers.Enqueue(null);
        var r = await rig.Run("""{"ask":"你想听什么？"},{"ask":"还有呢？"}""");
        Assert.Equal(["（你问“你想听什么？”，玩家输入（原文）：爵士乐）", "（你问“还有呢？”，玩家没有回答。）"], r.Notes);
        Assert.Equal("（你问“你想听什么？”，玩家输入（原文）：爵士乐）\n（你问“还有呢？”，玩家没有回答。）\n你好",
            InteractionNotes.Compose(rig.Session.Notes.Take(), "你好"));
        Assert.Empty(rig.Session.Notes.Items);
    }

    [Fact]
    public async Task TaintedAnswerWorksInExpressions()
    {
        var rig = new Rig();
        rig.Dialog.Answers.Enqueue("  猫  ");
        await rig.Run("""{"ask":"?","into":"a"},{"say":"[${vars.a.trim()}]","when":"vars.a.trim() === '猫'"}""");
        Assert.Equal("say - [猫] (last)", rig.Lines[^1]);
    }

    [Fact]
    public async Task SetSessionAndRemember()
    {
        var rig = new Rig();
        await rig.Run("""{"set_session":{"key":"mood","value":"good"}},{"set_session":{"key":"n","value":2}},{"remember":" 玩家喜欢猫 "},{"say":"${session.mood}${session.n + 1}"}""");
        Assert.Equal("good", rig.Session.Values["mood"]);
        Assert.Equal(["玩家喜欢猫"], rig.Remembered);
        Assert.Equal("say - good3 (last)", rig.Lines[^1]);
    }

    [Fact]
    public async Task FaceCarriesToLaterSay()
    {
        var rig = new Rig();
        await rig.Run("""{"say":{"text":"a","face":"cry"}},{"say":"b"}""");
        Assert.Equal(["say cry a", "say cry b (last)"], rig.Lines);
    }

    [Fact]
    public async Task FailedStepDoesNotStopScript()
    {
        var rig = new Rig();
        rig.Dialog.MissingSounds.Add("nothing");
        var r = await rig.Run("""{"sound":"nothing","into":"s"},{"say":"继续"}""");
        Assert.Equal(EndReason.Completed, r.Reason);
        Assert.Equal("say - 继续 (last)", rig.Lines[^1]);
    }

    [Fact]
    public async Task WaitForClick()
    {
        var rig = new Rig();
        rig.Pet.Clicked = false;
        await rig.Run("""{"wait_for":"click","timeout":5,"into":"got"},{"say":"${vars.got}"}""");
        Assert.Equal(["wait_for 5", "say - false (last)"], rig.Lines);
    }

    [Fact]
    public async Task LastSayInsideBranchStays()
    {
        var rig = new Rig();
        rig.Dialog.Choices.Enqueue(0);
        await rig.Run("""{"choice":[{"label":"a","do":[{"say":"一"},{"say":"二"}]},{"label":"b"}]}""");
        Assert.Equal(["choice a/b 60", "say - 一", "say - 二 (last)"], rig.Lines);
    }

    [Theory]
    [InlineData(null, RunKind.Idle, Director.Decision.Start)]
    [InlineData(RunKind.Reply, RunKind.Greeting, Director.Decision.Reject)]
    [InlineData(RunKind.Reply, RunKind.Idle, Director.Decision.Reject)]
    [InlineData(RunKind.Greeting, RunKind.Reply, Director.Decision.Preempt)]
    [InlineData(RunKind.Greeting, RunKind.Greeting, Director.Decision.Reject)]
    [InlineData(RunKind.Greeting, RunKind.Idle, Director.Decision.Reject)]
    [InlineData(RunKind.Idle, RunKind.Reply, Director.Decision.Preempt)]
    [InlineData(RunKind.Idle, RunKind.Greeting, Director.Decision.Preempt)]
    [InlineData(RunKind.Idle, RunKind.Idle, Director.Decision.Reject)]
    public void PreemptionTable(RunKind? running, RunKind incoming, Director.Decision expected) =>
        Assert.Equal(expected, Director.Decide(running, incoming));

    [Fact]
    public async Task ReplyPreemptsIdle()
    {
        var rig = new Rig();
        rig.Pet.HangOnMove = true;
        var idle = rig.Run("""{"move":"left"},{"say":"闲聊"}""", kind: RunKind.Idle);
        await Task.Delay(50);
        Assert.Equal(EndReason.Rejected, (await rig.Run("""{"say":"x"}""", kind: RunKind.Idle)).Reason);
        rig.Pet.HangOnMove = false;
        var reply = await rig.Run("""{"say":"回答"}""", kind: RunKind.Reply);
        Assert.Equal(EndReason.Cancelled, (await idle).Reason);
        Assert.Equal(EndReason.Completed, reply.Reason);
        Assert.DoesNotContain(rig.Lines, l => l.Contains("闲聊"));
    }
}
