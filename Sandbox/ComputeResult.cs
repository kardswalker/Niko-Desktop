using System.Text.Json.Nodes;

namespace NikoDesktop;

/// <summary>How a compute ended (docs/p2-design.md §3.8).</summary>
public enum ComputeKind { Ok, Exception, Timeout, StatementLimit, MemoryLimit, RecursionLimit, InvalidOutput, OutputLimit, FsLimit, Aborted, Busy }

/// <summary>
/// The outcome of one compute. <see cref="Value"/> is plain data (string, double, bool, null, or a JsonNode for arrays
/// and objects); <see cref="Steps"/> is set when the code returned <c>{steps: [...]}</c>. No JS object ever leaves the engine.
/// </summary>
public sealed record ComputeResult(ComputeKind Kind, object? Value, JsonArray? Steps, string? Message, string Log, bool LogTruncated, TimeSpan Elapsed)
{
    public bool Ok => Kind == ComputeKind.Ok;

    /// <summary>The kind as the script sees it: "timeout", "statement_limit", ...</summary>
    public string KindName => Name(Kind);

    public static string Name(ComputeKind kind) => kind switch
    {
        ComputeKind.Ok => "ok",
        ComputeKind.Exception => "exception",
        ComputeKind.Timeout => "timeout",
        ComputeKind.StatementLimit => "statement_limit",
        ComputeKind.MemoryLimit => "memory_limit",
        ComputeKind.RecursionLimit => "recursion_limit",
        ComputeKind.InvalidOutput => "invalid_output",
        ComputeKind.OutputLimit => "output_limit",
        ComputeKind.FsLimit => "fs_limit",
        ComputeKind.Aborted => "aborted",
        ComputeKind.Busy => "busy",
        _ => kind.ToString().ToLowerInvariant(),
    };

    /// <summary>What <c>into</c> receives on failure: {ok: false, kind, message}.</summary>
    public Dictionary<string, object?> FailureObject() => new() { ["ok"] = false, ["kind"] = KindName, ["message"] = Message ?? "" };

    public static ComputeResult Fail(ComputeKind kind, string message, string log = "", bool truncated = false, TimeSpan elapsed = default) =>
        new(kind, null, null, message, log, truncated, elapsed);

    /// <summary>Turns a JSON value from the engine into the plain values scripts use elsewhere (P1 §4.4).</summary>
    public static object? Plain(JsonNode? node) => node switch
    {
        null => null,
        JsonValue v => v.GetValueKind() switch
        {
            // Cast to object: otherwise the arms are target-typed to JsonNode and turned back into JsonValues.
            System.Text.Json.JsonValueKind.String => (object?)v.GetValue<string>(),
            System.Text.Json.JsonValueKind.Number => v.GetValue<double>(),
            System.Text.Json.JsonValueKind.True => true,
            System.Text.Json.JsonValueKind.False => false,
            _ => null,
        },
        _ => (object?)node,
    };
}
