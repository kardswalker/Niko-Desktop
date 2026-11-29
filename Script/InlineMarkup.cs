using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NikoDesktop;

/// <summary>Backup parse of mood markup such as "【开心】你好！【难过】可是..." (§6.3, step 1).</summary>
public static partial class InlineMarkup
{
    public const int MaxPieces = 4, MaxChars = 300;

    [GeneratedRegex("【([^】]{1,8})】([^【]+)")] private static partial Regex Piece();

    /// <summary>One (face, text) per marked piece, at most four; empty when there is no markup.</summary>
    public static IReadOnlyList<(string Face, string Text)> Parse(string raw)
    {
        var list = new List<(string, string)>();
        foreach (Match m in Piece().Matches(raw))
        {
            var text = Fallback.Truncate(m.Groups[2].Value.Trim(), MaxChars);
            if (text.Length == 0) continue;
            list.Add((Faces.FromMood(m.Groups[1].Value), text));
            if (list.Count == MaxPieces) break;
        }
        return list;
    }
}

/// <summary>The degradation chain for output that is not a valid script (§6.3).</summary>
public static partial class Fallback
{
    public const string FixedText = "唔... 我好像没想好怎么说。", FixedFace = "what";

    [GeneratedRegex("^\\s*```[a-zA-Z]*\\s*\\n?|\\n?\\s*```\\s*$")] private static partial Regex Fence();
    [GeneratedRegex("\"(?:say|text|fallback)\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"")] private static partial Regex TextField();
    // A key with an optional number/true/false/null value, brackets, braces and quotes.
    [GeneratedRegex("\"[A-Za-z_]+\"\\s*:\\s*(?:-?\\d+(?:\\.\\d+)?|true|false|null)?|[{}\\[\\]]|\"")] private static partial Regex JsonBits();
    [GeneratedRegex("\\s+")] private static partial Regex Spaces();

    /// <summary>
    /// The JSON part of a model answer: without Markdown code fences and surrounding prose. Returns the input
    /// unchanged when it has no braces at all.
    /// </summary>
    public static string ExtractJson(string raw)
    {
        var s = Fence().Replace(raw.Trim(), "").Trim();
        int obj = s.IndexOf('{'), arr = s.IndexOf('[');
        var start = obj < 0 ? arr : arr < 0 ? obj : Math.Min(obj, arr);
        if (start < 0) return s;
        var end = s.LastIndexOf(s[start] == '{' ? '}' : ']');
        return end > start ? s[start..(end + 1)] : s[start..];
    }

    /// <summary>Always gives a script: markup, then lenient reading, then the fixed line.</summary>
    public static Script Degrade(string raw)
    {
        raw ??= "";
        var marked = InlineMarkup.Parse(raw);
        if (marked.Count > 0) return Says(marked);
        if (OldFormat(raw) is { } old) return old;
        var texts = TextField().Matches(raw).Select(m => Unescape(m.Groups[1].Value)).Where(t => t.Trim().Length > 0).Take(InlineMarkup.MaxPieces).ToList();
        if (texts.Count > 0) return Says(texts.Select(t => (Faces.Default, Truncate(t.Trim(), InlineMarkup.MaxChars))).ToList());
        var plain = Spaces().Replace(JsonBits().Replace(Fence().Replace(raw, ""), " "), " ").Trim().Trim(',', ':').Trim();
        if (plain.Any(char.IsLetterOrDigit)) return Says([(Faces.Default, Truncate(plain, InlineMarkup.MaxChars))]);
        return Fixed();
    }

    public static Script Fixed() => Script.Of(ScriptJson.Say(0, FixedText, FixedFace));

    /// <summary>The reply format before P1: {"face": "...", "text": "...", "remember": "..."}.</summary>
    static Script? OldFormat(string raw)
    {
        var json = ExtractJson(raw);
        if (!json.StartsWith('{')) return null;
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("steps", out _)) return null;
            string Get(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";
            var text = Get("text");
            if (text.Length == 0) return null;
            var steps = new List<Step> { ScriptJson.Say(0, Truncate(text, InlineMarkup.MaxChars), Faces.OrDefault(Get("face"))) };
            if (Get("remember") is { Length: > 0 } fact)
                steps.Add(new RememberStep("steps[1]", null, null, Truncate(fact, 100)));
            return new Script(1, steps, []);
        }
        catch (JsonException) { return null; }
    }

    static Script Says(IReadOnlyList<(string Face, string Text)> pieces) =>
        new(1, pieces.Select((p, i) => (Step)ScriptJson.Say(i, p.Text, p.Face)).ToList(), []);

    static string Unescape(string s)
    {
        try { return JsonSerializer.Deserialize<string>("\"" + s + "\"") ?? s; }
        catch (JsonException) { return s; }
    }

    public static string Truncate(string s, int max)
    {
        if (ScriptParser.Length(s) <= max) return s;
        var b = new StringBuilder();
        var n = 0;
        foreach (var r in s.EnumerateRunes())
        {
            if (n++ == max) break;
            b.Append(r.ToString());
        }
        return b.ToString();
    }
}
