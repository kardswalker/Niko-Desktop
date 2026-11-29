namespace NikoDesktop.Tests;

/// <summary>Records what the Director asked for, as short lines such as "say smile 你好".</summary>
public sealed class StageLog
{
    public List<string> Lines { get; } = [];
    public void Add(string line) { lock (Lines) Lines.Add(line); }
}

public sealed class FakePet(StageLog log) : IPetStage
{
    public Queue<StepResult> MoveResults { get; } = new();
    public bool HangOnMove { get; set; }
    public bool Clicked { get; set; } = true;
    public bool Running { get; private set; }
    public List<bool> RunningChanges { get; } = [];

    public async Task<StepResult> MoveAsync(MoveTarget target, CancellationToken ct)
    {
        log.Add($"move {target}");
        if (HangOnMove) await Task.Delay(Timeout.Infinite, ct);
        await Task.Yield();
        return MoveResults.TryDequeue(out var r) ? r : StepResult.Success();
    }

    public void Turn(Direction direction) => log.Add($"turn {direction}");
    public async Task EmoteAsync(string emote, CancellationToken ct) { log.Add($"emote {emote}"); await Task.Yield(); }
    public async Task<bool> WaitForClickAsync(TimeSpan timeout, CancellationToken ct) { log.Add($"wait_for {timeout.TotalSeconds}"); await Task.Yield(); return Clicked; }
    public void MarkScriptStart() => log.Add("mark");
    public bool ScriptRunning { set { Running = value; RunningChanges.Add(value); } }
}

public sealed class FakeDialog(StageLog log) : IDialogStage
{
    public bool IsOpen { get; private set; }
    public event Action? ClosedByUser;
    /// <summary>Answers for choice steps; -1 means timeout. A null entry waits until cancelled.</summary>
    public Queue<int?> Choices { get; } = new();
    public Queue<string?> Answers { get; } = new();
    public HashSet<string> MissingSounds { get; } = [];
    public int Ended { get; private set; }
    /// <summary>Runs before a say completes, e.g. to close the box in the middle.</summary>
    public Action<string>? OnSay { get; set; }

    public void SetFace(string face) => log.Add($"setface {face}");

    public async Task SayAsync(string text, string? face, bool waitForReading, CancellationToken ct)
    {
        IsOpen = true;
        log.Add($"say {face ?? "-"} {text}{(waitForReading ? "" : " (last)")}");
        OnSay?.Invoke(text);
        await Task.Yield();
        ct.ThrowIfCancellationRequested();
    }

    public async Task<int> ChoiceAsync(IReadOnlyList<string> labels, TimeSpan timeout, CancellationToken ct)
    {
        IsOpen = true;
        log.Add($"choice {string.Join("/", labels)} {timeout.TotalSeconds}");
        var next = Choices.TryDequeue(out var n) ? n : 0;
        if (next is null) await Task.Delay(Timeout.Infinite, ct);
        await Task.Yield();
        return next ?? -1;
    }

    public async Task<string?> AskAsync(string prompt, TimeSpan timeout, CancellationToken ct)
    {
        IsOpen = true;
        log.Add($"ask {prompt}");
        await Task.Yield();
        return Answers.TryDequeue(out var a) ? a : null;
    }

    public void Close() { IsOpen = false; log.Add("close"); }

    public void UserCloses()
    {
        IsOpen = false;
        log.Add("user closes");
        ClosedByUser?.Invoke();
    }

    public bool PlaySound(string name) { log.Add($"sound {name}"); return !MissingSounds.Contains(name); }
    public void ScriptEnded() => Ended++;
}

public sealed class Rig
{
    public StageLog Log { get; } = new();
    public FakePet Pet { get; }
    public FakeDialog Dialog { get; }
    public Director Director { get; }
    public SessionState Session { get; } = new();
    public List<string> Remembered { get; } = [];
    public List<AiSayRequest> AiRequests { get; } = [];
    public Func<AiSayRequest, CancellationToken, Task<AiSayResult>> AiSay { get; set; } =
        (r, _) => Task.FromResult(new AiSayResult(true, "smile", "模型说：" + r.Hint));

    public Rig()
    {
        Pet = new(Log);
        Dialog = new(Log);
        Director = new(Pet, Dialog, (r, ct) => { AiRequests.Add(r); return AiSay(r, ct); }, Remembered.Add)
        {
            UserName = () => "小明",
            Clock = () => new DateTime(2026, 11, 29, 9, 0, 0),
        };
    }

    public static Script Parse(string steps, ScriptSource source = ScriptSource.Debug)
    {
        var r = ScriptParser.ParseAndValidate($$"""{"v":1,"steps":[{{steps}}]}""", Tier.Full, source);
        Assert.True(r.Ok, string.Join("\n", r.Diagnostics.Select(d => d.Display)));
        return r.Script!;
    }

    public Task<RunResult> Run(string steps, CancellationToken ct = default, RunKind kind = RunKind.Debug) =>
        Director.RunAsync(Parse(steps), ScriptSource.Debug, Session, ct, kind);

    /// <summary>The lines without the "mark" bookkeeping.</summary>
    public List<string> Lines => Log.Lines.Where(l => l != "mark").ToList();
}
