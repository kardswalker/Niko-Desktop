using System.Diagnostics;
using System.Text.Json;

namespace NikoDesktop;

/// <summary>Variables and notes of one dialog session; cleared when the box closes.</summary>
public sealed class SessionState
{
    public Dictionary<string, object?> Values { get; } = [];
    public InteractionNotes Notes { get; } = new();

    public void Reset()
    {
        Values.Clear();
        Notes.Clear();
    }

    public static object? FromJson(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString(),
        JsonValueKind.Number => e.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };
}

/// <summary>Everything one run needs: locals, the session, the source and the guard counters (§5.3, §5.8).</summary>
public sealed class ExecContext(ScriptSource source, SessionState session)
{
    public const int MaxRuntimeSteps = 200, MaxAiSay = 3, MaxComputeNotes = 2;
    public static readonly TimeSpan MaxRuntime = TimeSpan.FromSeconds(120);

    public ScriptSource Source { get; } = source;
    public SessionState Session { get; } = session;
    public Dictionary<string, object?> Vars { get; } = [];
    public List<string> Notes { get; } = [];
    public Dictionary<string, AiSayResult> AiSayCache { get; } = [];
    public int StepsRun { get; set; }
    public int AiSayCalls { get; set; }
    /// <summary>Compute failures noted so far in this run (§7.2 of p2-design.md).</summary>
    public int ComputeNotes { get; set; }
    /// <summary>The face the next <c>say</c> without a face uses.</summary>
    public string? Face { get; set; }
    /// <summary>The last line said, used as the question when a choice follows.</summary>
    public string? LastSaid { get; set; }

    readonly Stopwatch clock = Stopwatch.StartNew();
    TimeSpan waitingForUser;

    /// <summary>Run time without the time spent waiting for the player.</summary>
    public TimeSpan Active => clock.Elapsed - waitingForUser;

    /// <summary>For tests: pretend this much active time has passed.</summary>
    internal TimeSpan Offset { get; set; }

    public async Task<T> WaitingForUser<T>(Func<Task<T>> wait)
    {
        var start = clock.Elapsed;
        try { return await wait(); }
        finally { waitingForUser += clock.Elapsed - start; }
    }

    public bool OverTime => Active + Offset > MaxRuntime;
}
