using System.IO;
using System.Text.Json;

namespace NikoDesktop;

/// <summary>
/// Scripts that ship with the program (Builtin/builtin-scripts.json, an embedded resource): offline replies, idle talk
/// and greetings (§6.6). Every entry is validated when loaded; entries with errors are dropped and logged.
/// </summary>
public static class BuiltinScripts
{
    public sealed record Entry(string Group, int Index, IReadOnlyList<string> Match, Script Script);
    public sealed record Library(IReadOnlyList<Entry> Entries, IReadOnlyList<string> Problems)
    {
        public IEnumerable<Entry> Group(string name) => Entries.Where(e => e.Group == name);
    }

    public static readonly string[] Groups = ["offline_reply", "idle", "greeting"];

    static readonly Lazy<Library> Loaded = new(() =>
    {
        using var res = typeof(BuiltinScripts).Assembly.GetManifestResourceStream("builtin-scripts.json")
            ?? throw new InvalidOperationException("找不到内置脚本库。");
        using var reader = new StreamReader(res);
        var lib = Load(reader.ReadToEnd());
        foreach (var p in lib.Problems) DebugLog.Write("内置脚本：" + p);
        return lib;
    });

    public static Library Current => Loaded.Value;

    /// <summary>Reads and validates a library. Built-in scripts are checked as full tier, with ai_say allowed (§4.3) except in idle.</summary>
    public static Library Load(string json)
    {
        var entries = new List<Entry>();
        var problems = new List<string>();
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        if (!doc.RootElement.TryGetProperty("groups", out var groups) || groups.ValueKind != JsonValueKind.Object)
            return new([], ["缺少 groups。"]);
        foreach (var group in groups.EnumerateObject())
        {
            if (!Groups.Contains(group.Name)) { problems.Add($"未知的分组 {group.Name}，已忽略。"); continue; }
            var i = 0;
            foreach (var item in group.Value.EnumerateArray())
            {
                var where = $"{group.Name}[{i}]";
                var index = i++;
                if (!item.TryGetProperty("script", out var s)) { problems.Add($"{where}: 缺少 script，已丢弃。"); continue; }
                var r = ScriptParser.ParseAndValidate(s.GetRawText(), Tier.Full, ScriptSource.Builtin);
                if (!r.Ok) { problems.Add($"{where}: 有错误，已丢弃：{string.Join("；", r.Errors)}"); continue; }
                foreach (var w in r.Diagnostics) problems.Add($"{where}: {w}");
                if (group.Name == "idle" && ScriptWalk.All(r.Script!.Steps).Any(x => x.Step is AiSayStep))
                { problems.Add($"{where}: 自言自语不能联网，不能用 ai_say，已丢弃。"); continue; }
                var match = item.TryGetProperty("match", out var m) && m.ValueKind == JsonValueKind.Array
                    ? m.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
                    : [];
                entries.Add(new(group.Name, index, match, r.Script!));
            }
        }
        return new(entries, problems);
    }

    /// <summary>A random entry whose keywords appear in the message; with none, a random catch-all entry (match empty).</summary>
    public static Script OfflineReply(string message, Library? lib = null)
    {
        var all = (lib ?? Current).Group("offline_reply").ToList();
        var hits = all.Where(e => e.Match.Any(w => message.Contains(w, StringComparison.OrdinalIgnoreCase))).ToList();
        if (hits.Count == 0) hits = all.Where(e => e.Match.Count == 0).ToList();
        return Pick(hits);
    }

    public static Script Idle(Library? lib = null) => Pick((lib ?? Current).Group("idle").ToList());
    public static Script Greeting(Library? lib = null) => Pick((lib ?? Current).Group("greeting").ToList());

    static Script Pick(List<Entry> list) => list.Count == 0
        ? Script.Of(ScriptJson.Say(0, "嗯？", Faces.Default))
        : list[Random.Shared.Next(list.Count)].Script;
}
