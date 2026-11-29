namespace NikoDesktop;

/// <summary>
/// What the player did during a script that the model should know about, put in front of the next user message
/// and then cleared (§6.5). Kept in memory only, for one dialog session.
/// </summary>
public sealed class InteractionNotes
{
    readonly List<string> items = [];
    public IReadOnlyList<string> Items => items;
    public void Add(string note) => items.Add(note);
    public void AddRange(IEnumerable<string> notes) => items.AddRange(notes);
    public void Clear() => items.Clear();

    /// <summary>Returns all notes and clears them.</summary>
    public IReadOnlyList<string> Take()
    {
        var all = items.ToList();
        items.Clear();
        return all;
    }

    static string Asked(string? question, IReadOnlyList<string> labels) =>
        question is { Length: > 0 } q ? $"你问“{q}”" : $"你给出选项{string.Concat(labels.Select(l => $"“{l}”"))}";

    public static string Choice(string? question, IReadOnlyList<string> labels, int picked) => picked >= 0 && picked < labels.Count
        ? $"（{Asked(question, labels)}，玩家选了“{labels[picked]}”。）"
        : $"（{Asked(question, labels)}，玩家没有选择。）";

    public static string Ask(string prompt, Tainted<string>? answer) => answer is { } a
        ? $"（你问“{prompt}”，玩家输入（原文）：{a.Value}）"
        : $"（你问“{prompt}”，玩家没有回答。）";

    public const int MaxComputeNote = 200;

    /// <summary>“（你的 compute 出错了：timeout，执行超过 2 秒。）”, at most 200 characters (p2-design.md §7.2).</summary>
    public static string Compute(string kind, string message) => Cap($"（你的 compute 出错了：{kind}，{message.TrimEnd('。')}。）");

    /// <summary>“（你的 compute 返回的步骤没有通过检查：……）”</summary>
    public static string ComputeSteps(string diagnostics) => Cap($"（你的 compute 返回的步骤没有通过检查：{diagnostics.TrimEnd('。')}。）");

    static string Cap(string note)
    {
        if (note.Length <= MaxComputeNote) return note;
        return note[..(MaxComputeNote - 3)] + "…。）";
    }

    /// <summary>The user message as sent to the model: the notes, then what the player said.</summary>
    public static string Compose(IReadOnlyList<string> notes, string message) =>
        notes.Count == 0 ? message : string.Join("\n", notes) + "\n" + message;
}
