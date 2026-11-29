namespace NikoDesktop;

/// <summary>Who asked for a script; decides pre-emption (§5.4).</summary>
public enum RunKind { Reply, Greeting, Idle, Debug }

/// <summary>Runs one script at a time on the stages, step by step (§5).</summary>
public sealed class Director
{
    public static readonly TimeSpan MoveTimeout = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan AskTimeout = TimeSpan.FromSeconds(120);
    public TimeSpan AiSayTimeout { get; set; } = TimeSpan.FromSeconds(20);

    readonly IPetStage pet;
    readonly IDialogStage dialog;
    readonly Func<AiSayRequest, CancellationToken, Task<AiSayResult>> aiSay;
    readonly Action<string> remember;
    Run? current;

    sealed record Run(Task<RunResult> Task, CancellationTokenSource Cts, RunKind Kind, ScriptSource Source);

    sealed class Stop(EndReason reason) : Exception { public EndReason Reason { get; } = reason; }
    sealed class LimitExceeded(string code) : Exception(code);

    public Director(IPetStage pet, IDialogStage dialog, Func<AiSayRequest, CancellationToken, Task<AiSayResult>> aiSay, Action<string> remember)
    {
        this.pet = pet;
        this.dialog = dialog;
        this.aiSay = aiSay;
        this.remember = remember;
    }

    /// <summary>The player's name for <c>user.name</c>.</summary>
    public Func<string> UserName { get; set; } = () => "";
    public Func<DateTime> Clock { get; set; } = () => DateTime.Now;
    /// <summary>The sandbox <c>compute</c> runs in (tests use their own).</summary>
    public Func<Sandbox> Sandbox { get; set; } = () => NikoDesktop.Sandbox.Default;
    /// <summary>The current tier, for checking the steps a compute returns (docs/p2-design.md §3.7).</summary>
    public Func<Tier> Tier { get; set; } = () => NikoDesktop.Tier.Full;

    public bool IsRunning => current is not null;
    public ScriptSource? CurrentSource => current?.Source;
    public RunKind? CurrentKind => current?.Kind;

    /// <summary>For tests: sees every value written by <c>into</c> after a step.</summary>
    internal Action<string, object?>? Observe { get; set; }

    /// <summary>For tests: added to the measured run time of the next runs.</summary>
    internal TimeSpan TimeOffset { get; set; }

    public enum Decision { Start, Preempt, Reject }

    /// <summary>The table in §5.4: what happens when <paramref name="incoming"/> arrives while <paramref name="running"/> runs.</summary>
    public static Decision Decide(RunKind? running, RunKind incoming) => (running, incoming) switch
    {
        (null, _) => Decision.Start,
        (_, RunKind.Reply or RunKind.Debug) => Decision.Preempt,
        (RunKind.Idle, RunKind.Greeting) => Decision.Preempt,
        _ => Decision.Reject,
    };

    public void CancelCurrent(string reason)
    {
        if (current is not { } c) return;
        DebugLog.Write($"取消脚本：{reason}");
        c.Cts.Cancel();
    }

    public async Task<RunResult> RunAsync(Script script, ScriptSource source, SessionState session, CancellationToken ct, RunKind kind = RunKind.Reply)
    {
        if (current is { } old)
        {
            if (Decide(old.Kind, kind) == Decision.Reject) return new(EndReason.Rejected, []);
            CancelCurrent($"被新的脚本（{kind}）取代");
            try { await old.Task; } catch (Exception) { }
        }
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var task = Perform(script, source, session, cts.Token);
        var run = new Run(task, cts, kind, source);
        current = run;
        try { return await task; }
        finally
        {
            if (current == run) current = null;
            cts.Dispose();
        }
    }

    async Task<RunResult> Perform(Script script, ScriptSource source, SessionState session, CancellationToken ct)
    {
        await Task.Yield();   // let RunAsync record the run before the first step
        var ctx = new ExecContext(source, session) { Offset = TimeOffset };
        void Closed() => CancelCurrent("玩家关闭了对话框");
        dialog.ClosedByUser += Closed;
        pet.MarkScriptStart();
        pet.ScriptRunning = true;
        var reason = EndReason.Completed;
        string? detail = null;
        try { await Block(script.Steps, ctx, tail: true, ct); }
        catch (Stop s) { reason = s.Reason; }
        catch (LimitExceeded l) { reason = EndReason.LimitExceeded; detail = l.Message; DebugLog.Write($"脚本超出限额：{l.Message}"); }
        catch (OperationCanceledException) { reason = EndReason.Cancelled; }   // also a box closed underneath a step
        finally
        {
            dialog.ClosedByUser -= Closed;
            pet.ScriptRunning = false;
            session.Notes.AddRange(ctx.Notes);
            if (reason != EndReason.Cancelled || dialog.IsOpen) dialog.ScriptEnded();
        }
        return new(reason, ctx.Notes, detail);
    }

    ExprEnv Env(ExecContext ctx) => new(ctx.Vars, ctx.Session.Values, Clock(), UserName());

    /// <summary><paramref name="tail"/>: nothing runs after this block, so its last <c>say</c> stays on screen.</summary>
    async Task Block(IReadOnlyList<Step> steps, ExecContext ctx, bool tail, CancellationToken ct, int depth = 1)
    {
        for (var i = 0; i < steps.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var step = steps[i];
            if (++ctx.StepsRun > ExecContext.MaxRuntimeSteps) throw new LimitExceeded("limit.runtime_steps");
            if (ctx.OverTime) throw new LimitExceeded("limit.runtime");
            if (step.When is { } when && !Expressions.Condition(when, Env(ctx)))
            {
                if (ctx.Source == ScriptSource.Debug) DebugLog.Write($"跳过 {step.Path} {step.Name}（when 为假）");
                continue;
            }
            if (ctx.Source == ScriptSource.Debug) DebugLog.Write($"执行 {step.Path} {step.Name}");

            StepResult result;
            try { result = await Execute(step, ctx, tail && i == steps.Count - 1, depth, ct); }
            catch (Exception e) when (e is not (Stop or LimitExceeded) && !(e is OperationCanceledException && ct.IsCancellationRequested))
            {
                DebugLog.Write($"{step.Path} ({step.Name}) 出错：{e.Message}");
                result = StepResult.Fail(StepCodes.Failed, e.Message);
            }
            if (!result.Ok) DebugLog.Write($"{step.Path} ({step.Name}) 结果：{result.Code} {result.Message}");
            if (step.Into is { } into && step.HasValue && !result.IntoDone)
            {
                ctx.Vars[into] = result.Value;
                Observe?.Invoke(into, result.Value);
            }
        }
    }

    async Task<StepResult> Execute(Step step, ExecContext ctx, bool last, int depth, CancellationToken ct)
    {
        switch (step)
        {
            case SayStep s:
                await Say(Interpolation.Render(s.Text, Env(ctx)), s.Face, ctx, last, ct);
                return StepResult.Success();

            case FaceStep f:
                ctx.Face = Faces.OrDefault(f.Face);
                dialog.SetFace(ctx.Face);
                return StepResult.Success();

            case MoveStep m:
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(MoveTimeout);
                StepResult r;
                try { r = await pet.MoveAsync(m.Target, limit.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { r = StepResult.Fail(StepCodes.Timeout); }
                return r with { Value = r.AsOkObject() };
            }

            case TurnStep t:
                pet.Turn(t.Direction);
                return StepResult.Success();

            case EmoteStep e:
                await pet.EmoteAsync(e.Emote, ct);
                return StepResult.Success();

            case SoundStep snd:
                return dialog.PlaySound(snd.Sound) ? StepResult.Success() : StepResult.Fail(StepCodes.Failed, $"音效 {snd.Sound} 不能播放");

            case WaitStep w:
                await Task.Delay(TimeSpan.FromSeconds(w.Seconds), ct);
                return StepResult.Success();

            case WaitForStep wf:
            {
                var got = await ctx.WaitingForUser(() => pet.WaitForClickAsync(TimeSpan.FromSeconds(wf.Timeout), ct));
                return got ? StepResult.Success(true) : new StepResult(false, StepCodes.Timeout, false);
            }

            case ChoiceStep c:
            {
                var env = Env(ctx);
                var labels = c.Options.Select(o => Interpolation.Render(o.Label, env)).ToList();
                var picked = await ctx.WaitingForUser(() => dialog.ChoiceAsync(labels, TimeSpan.FromSeconds(c.Timeout), ct));
                ctx.Notes.Add(InteractionNotes.Choice(ctx.LastSaid, labels, picked));
                if (step.Into is { } into) ctx.Vars[into] = picked;    // visible to the chosen branch
                if (picked >= 0 && picked < c.Options.Count) await Block(c.Options[picked].Do, ctx, last, ct, depth + 1);
                else if (c.OnTimeout is { } onTimeout) await Block(onTimeout, ctx, last, ct, depth + 1);
                else throw new Stop(EndReason.TimedOut);
                return picked >= 0 ? StepResult.Success(picked) : new StepResult(false, StepCodes.Timeout, -1);
            }

            case AskStep a:
            {
                var prompt = Interpolation.Render(a.Prompt, Env(ctx));
                var typed = await ctx.WaitingForUser(() => dialog.AskAsync(prompt, AskTimeout, ct));
                var value = typed is null ? null : new Tainted<string>(typed);
                ctx.Notes.Add(InteractionNotes.Ask(prompt, value));
                ctx.LastSaid = prompt;
                return value is null ? new StepResult(false, StepCodes.Timeout, null) : StepResult.Success(value);
            }

            case IfStep i:
                if (Expressions.Condition(i.Condition, Env(ctx))) await Block(i.Then, ctx, last, ct, depth + 1);
                else if (i.Else is { } other) await Block(other, ctx, last, ct, depth + 1);
                return StepResult.Success();

            case RepeatStep r:
                for (var n = 0; n < r.Count; n++) await Block(r.Do, ctx, last && n == r.Count - 1, ct, depth + 1);
                return StepResult.Success();

            case StopStep:
                throw new Stop(EndReason.Stopped);

            case RememberStep rem:
                remember(rem.Text.Trim());
                return StepResult.Success();

            case CloseDialogStep:
                dialog.Close();
                throw new Stop(EndReason.Stopped);

            case SetSessionStep ss:
                ctx.Session.Values[ss.Key] = SessionState.FromJson(ss.Value);
                return StepResult.Success();

            case AiSayStep ai:
                return await AiSay(ai, ctx, last, ct);

            case ComputeStep c:
                return await Compute(c, ctx, last, depth, ct);

            default:
                return StepResult.Fail(StepCodes.InvalidArguments, $"不认识的步骤 {step.Name}");
        }
    }

    /// <summary>
    /// docs/p2-design.md §7.1: run the code on the thread pool with a snapshot of the environment; insert returned steps
    /// after checking them; failures go to the interaction notes and into <c>into</c>, without stopping the script.
    /// </summary>
    async Task<StepResult> Compute(ComputeStep c, ExecContext ctx, bool last, int depth, CancellationToken ct)
    {
        var env = new ExprEnv(new Dictionary<string, object?>(ctx.Vars), new Dictionary<string, object?>(ctx.Session.Values), Clock(), UserName());
        var tainted = env.Vars.Values.Any(v => v is ITainted) || env.Session.Values.Any(v => v is ITainted);
        var r = await SandboxEngine.RunAsync(Sandbox(), c.Code, env, ct);
        DebugLog.Write($"compute {c.Path}：{r.KindName}（{r.Elapsed.TotalMilliseconds:0} ms）{(r.Message is { } m ? " " + m : "")}");
        if (r.Log.Length > 0) DebugLog.Write($"compute {c.Path} log：{r.Log}{(r.LogTruncated ? "（已截断）" : "")}");
        if (r.Kind == ComputeKind.Aborted)
        {
            ct.ThrowIfCancellationRequested();
            throw new OperationCanceledException(ct);
        }

        if (r.Ok && r.Steps is { } array)
        {
            var (steps, diagnostics) = ScriptParser.ParseSteps(array.ToJsonString(), $"{c.Path}.steps");
            var errors = diagnostics.Concat(ScriptValidator.ValidateReturned(steps, Tier(), depth, $"{c.Path}.steps"))
                .Where(d => d.Severity == Severity.Error).ToList();
            if (errors.Count > 0)
            {
                var message = string.Join("；", errors.Take(3).Select(d => d.ToString()));
                DebugLog.Write($"compute {c.Path} 返回的步骤没有通过检查：{message}");
                r = ComputeResult.Fail(ComputeKind.InvalidOutput, "返回的步骤没有通过检查：" + message, r.Log, r.LogTruncated, r.Elapsed);
                Note(ctx, InteractionNotes.ComputeSteps(message));
                return new StepResult(false, StepCodes.Failed, r.FailureObject(), r.Message);
            }
            if (c.Into is { } into) ctx.Vars[into] = null;
            await Block(steps, ctx, last, ct, depth);   // the returned steps may write variables of their own
            return StepResult.Success(null) with { IntoDone = true };
        }
        if (!r.Ok)
        {
            Note(ctx, InteractionNotes.Compute(r.KindName, r.Message ?? ""));
            return new StepResult(false, r.Kind == ComputeKind.Timeout ? StepCodes.Timeout : StepCodes.Failed, r.FailureObject(), r.Message);
        }
        return StepResult.Success(tainted && r.Value is not null ? new Tainted<object?>(r.Value) : r.Value);
    }

    /// <summary>At most two compute failures are noted per script (§7.2).</summary>
    static void Note(ExecContext ctx, string note)
    {
        if (ctx.ComputeNotes >= ExecContext.MaxComputeNotes) return;
        ctx.ComputeNotes++;
        ctx.Notes.Add(note);
    }

    async Task Say(string text, string? face, ExecContext ctx, bool last, CancellationToken ct)
    {
        if (face is not null) ctx.Face = Faces.OrDefault(face);
        ctx.LastSaid = text;
        await dialog.SayAsync(text, ctx.Face, waitForReading: !last, ct);
    }

    async Task<StepResult> AiSay(AiSayStep ai, ExecContext ctx, bool last, CancellationToken ct)
    {
        var fallbackFace = ai.Face is null ? Faces.Default : Faces.OrDefault(ai.Face);
        string Fallback() => Interpolation.Render(ai.Fallback, Env(ctx));

        if (ctx.AiSayCache.TryGetValue(ai.Hint, out var cached))   // same hint: no second request, also after a failure
        {
            if (cached.Ok) await Say(cached.Text, cached.Face, ctx, last, ct);
            else await Say(Fallback(), fallbackFace, ctx, last, ct);
            return cached.Ok ? StepResult.Success() : StepResult.Fail(StepCodes.Failed, "沿用第一次的结果：fallback");
        }
        if (ctx.AiSayCalls >= ExecContext.MaxAiSay)
        {
            await Say(Fallback(), fallbackFace, ctx, last, ct);
            return StepResult.Fail(StepCodes.NotAllowed, "本段脚本的 ai_say 已用完");
        }
        ctx.AiSayCalls++;
        AiSayResult? result = null;
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            limit.CancelAfter(AiSayTimeout);
            try { result = await aiSay(new(ai.Hint, ai.Face), limit.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { DebugLog.Write("ai_say 超时"); }
            catch (Exception e) when (e is not OperationCanceledException) { DebugLog.Write("ai_say 失败：" + e.Message); }
        }
        if (result is { Ok: true, Text.Length: > 0 } ok)
        {
            var face = Faces.Normalize(ok.Face) ?? fallbackFace;
            ctx.AiSayCache[ai.Hint] = ok with { Face = face };
            await Say(ok.Text, face, ctx, last, ct);
            return StepResult.Success();
        }
        ctx.AiSayCache[ai.Hint] = new(false, fallbackFace, "");
        await Say(Fallback(), fallbackFace, ctx, last, ct);
        return StepResult.Fail(StepCodes.Failed, "ai_say 没有拿到台词，用了 fallback");
    }
}
