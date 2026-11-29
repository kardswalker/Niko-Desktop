namespace NikoDesktop;

/// <summary>Error codes used in P1: a subset of design.md §3.8 plus <c>interrupted</c> (§5.7).</summary>
public static class StepCodes
{
    public const string NotAllowed = "not_allowed", InvalidArguments = "invalid_arguments", Timeout = "timeout", Failed = "failed", Interrupted = "interrupted";
}

public sealed record StepResult(bool Ok, string? Code, object? Value, string? Message = null)
{
    /// <summary>The step already wrote its <c>into</c> itself (a compute whose returned steps ran), so it is not written again.</summary>
    public bool IntoDone { get; init; }

    public static StepResult Success(object? value = null) => new(true, null, value);
    public static StepResult Fail(string code, string? message = null) => new(false, code, null, message);

    /// <summary>The value written by <c>into</c> for steps that return {ok, code}.</summary>
    public Dictionary<string, object?> AsOkObject() => new() { ["ok"] = Ok, ["code"] = Code };
}

public enum EndReason { Completed, Stopped, Cancelled, TimedOut, LimitExceeded, Rejected }

/// <summary><paramref name="Notes"/> are the interaction notes collected during this run (§6.5).</summary>
public sealed record RunResult(EndReason Reason, IReadOnlyList<string> Notes, string? Detail = null);

public sealed record AiSayRequest(string Hint, string? Face);
public sealed record AiSayResult(bool Ok, string Face, string Text);
