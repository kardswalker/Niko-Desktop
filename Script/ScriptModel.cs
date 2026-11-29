using System.Text.Json;

namespace NikoDesktop;

/// <summary>A parsed script: what Niko should perform, step by step (docs/p1-design.md §3, §4.1).</summary>
public sealed record Script(int Version, IReadOnlyList<Step> Steps, IReadOnlyList<string> Uses)
{
    public static Script Of(params Step[] steps) => new(1, steps, []);
}

/// <summary>Every step knows where it came from (e.g. "steps[2].choice[0].do[1]") so diagnostics can point at it.</summary>
public abstract record Step(string Path, string? When, string? Into)
{
    /// <summary>The step name as written in JSON.</summary>
    public abstract string Name { get; }
    /// <summary>Steps whose result can be stored with <c>into</c>.</summary>
    public virtual bool HasValue => false;
    /// <summary>Nested blocks, for counting, depth checks and validation.</summary>
    public virtual IEnumerable<(string Path, IReadOnlyList<Step> Steps)> Blocks() => [];
}

public sealed record SayStep(string Path, string? When, string? Into, string Text, string? Face) : Step(Path, When, Into)
{ public override string Name => "say"; }

public sealed record FaceStep(string Path, string? When, string? Into, string Face) : Step(Path, When, Into)
{ public override string Name => "face"; }

public sealed record MoveStep(string Path, string? When, string? Into, MoveTarget Target) : Step(Path, When, Into)
{ public override string Name => "move"; public override bool HasValue => true; }

public sealed record TurnStep(string Path, string? When, string? Into, Direction Direction) : Step(Path, When, Into)
{ public override string Name => "turn"; }

public sealed record EmoteStep(string Path, string? When, string? Into, string Emote) : Step(Path, When, Into)
{ public override string Name => "emote"; }

public sealed record SoundStep(string Path, string? When, string? Into, string Sound) : Step(Path, When, Into)
{ public override string Name => "sound"; }

public sealed record WaitStep(string Path, string? When, string? Into, double Seconds) : Step(Path, When, Into)
{ public override string Name => "wait"; }

public sealed record WaitForStep(string Path, string? When, string? Into, string Event, double Timeout) : Step(Path, When, Into)
{ public override string Name => "wait_for"; public override bool HasValue => true; }

public sealed record ChoiceOption(string Label, IReadOnlyList<Step> Do);

public sealed record ChoiceStep(string Path, string? When, string? Into, IReadOnlyList<ChoiceOption> Options, double Timeout, IReadOnlyList<Step>? OnTimeout)
    : Step(Path, When, Into)
{
    public override string Name => "choice";
    public override bool HasValue => true;
    public override IEnumerable<(string, IReadOnlyList<Step>)> Blocks()
    {
        for (var i = 0; i < Options.Count; i++) yield return ($"{Path}.choice[{i}].do", Options[i].Do);
        if (OnTimeout is not null) yield return ($"{Path}.on_timeout", OnTimeout);
    }
}

public sealed record AskStep(string Path, string? When, string? Into, string Prompt) : Step(Path, When, Into)
{ public override string Name => "ask"; public override bool HasValue => true; }

public sealed record IfStep(string Path, string? When, string? Into, string Condition, IReadOnlyList<Step> Then, IReadOnlyList<Step>? Else)
    : Step(Path, When, Into)
{
    public override string Name => "if";
    public override IEnumerable<(string, IReadOnlyList<Step>)> Blocks()
    {
        yield return ($"{Path}.then", Then);
        if (Else is not null) yield return ($"{Path}.else", Else);
    }
}

public sealed record RepeatStep(string Path, string? When, string? Into, int Count, IReadOnlyList<Step> Do) : Step(Path, When, Into)
{
    public override string Name => "repeat";
    public override IEnumerable<(string, IReadOnlyList<Step>)> Blocks() { yield return ($"{Path}.do", Do); }
}

public sealed record StopStep(string Path, string? When, string? Into) : Step(Path, When, Into)
{ public override string Name => "stop"; }

public sealed record RememberStep(string Path, string? When, string? Into, string Text) : Step(Path, When, Into)
{ public override string Name => "remember"; }

public sealed record CloseDialogStep(string Path, string? When, string? Into) : Step(Path, When, Into)
{ public override string Name => "close_dialog"; }

public sealed record SetSessionStep(string Path, string? When, string? Into, string Key, JsonElement Value) : Step(Path, When, Into)
{ public override string Name => "set_session"; }

/// <summary>A function body of JavaScript run in the sandbox (docs/p2-design.md §3).</summary>
public sealed record ComputeStep(string Path, string? When, string? Into, string Code) : Step(Path, When, Into)
{ public override string Name => "compute"; public override bool HasValue => true; }

public sealed record AiSayStep(string Path, string? When, string? Into, string Hint, string Fallback, string? Face) : Step(Path, When, Into)
{ public override string Name => "ai_say"; }

public abstract record MoveTarget;
/// <summary>left / right / left_edge / right_edge / center / back</summary>
public sealed record NamedTarget(string Name) : MoveTarget;
/// <summary>Fractions of the work area; Y = 1 means standing on its bottom edge.</summary>
public sealed record RatioTarget(double X, double Y) : MoveTarget;

public enum ScriptSource { Model, Builtin, Debug }
public enum Tier { Basic, Full }

public static class StepNames
{
    public static readonly string[] All =
        ["say", "face", "move", "turn", "emote", "sound", "wait", "wait_for", "choice", "ask", "if", "repeat", "stop", "close_dialog", "set_session", "remember", "ai_say", "compute"];
    /// <summary>Steps that only the full tier may use (`if` is reported as an expression, see §4.2).</summary>
    public static readonly string[] FullOnly = ["ask", "wait_for", "repeat", "set_session", "compute"];
    public static readonly string[] MoveTargets = ["left", "right", "left_edge", "right_edge", "center", "back"];
    public static readonly string[] Emotes = ["hop", "hop_twice", "shake", "look_around", "spin", "step", "nod"];
    /// <summary>The sound effects the prompt recommends; any .wav in Audio/SE may be named.</summary>
    public static readonly string[] SafeSounds = ["ding", "item_get", "page", "bell", "cat_1", "cat_2", "cat_purr", "secret", "menu_decision"];

    /// <summary>Helper keys that belong to a structural step and are not step names.</summary>
    public static IReadOnlyList<string> AuxKeys(string step) => step switch
    {
        "if" => ["then", "else"],
        "choice" => ["timeout", "on_timeout"],
        "repeat" => ["do"],
        "wait_for" => ["timeout"],
        _ => [],
    };

    public static readonly string[] AllAux = ["then", "else", "do", "timeout", "on_timeout"];
}

public static class ScriptWalk
{
    /// <summary>All steps, nested ones included, with their depth (top level = 1).</summary>
    public static IEnumerable<(Step Step, int Depth)> All(IReadOnlyList<Step> steps, int depth = 1)
    {
        foreach (var s in steps)
        {
            yield return (s, depth);
            foreach (var (_, block) in s.Blocks())
                foreach (var inner in All(block, depth + 1))
                    yield return inner;
        }
    }
}
