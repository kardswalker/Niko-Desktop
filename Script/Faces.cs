namespace NikoDesktop;

/// <summary>Face names, their files in Graphics/Faces, aliases, and the synonym table for inline mood markup (§3.6).</summary>
public static class Faces
{
    public const string Default = "normal";

    public static readonly string[] Names =
        ["normal", "smile", "speak", "surprised", "shock", "sad", "less_sad", "cry", "upset", "distressed",
         "what", "huh", "yawn", "eyeclosed", "pancakes", "cat", "wtf", "meow"];

    /// <summary>Other spellings of a face name that a script may use.</summary>
    static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["niko"] = "normal", ["default"] = "normal", ["neutral"] = "normal",
        ["83c"] = "cat", ["upset_meow"] = "meow", ["lesssad"] = "less_sad", ["eye_closed"] = "eyeclosed",
    };

    /// <summary>Only used for inline mood markup such as 【开心】 (§6.3). Longer words are tried first.</summary>
    public static readonly IReadOnlyDictionary<string, string> Synonyms = new Dictionary<string, string>
    {
        ["平静"] = "normal", ["普通"] = "normal", ["正常"] = "normal", ["默认"] = "normal",
        ["开心"] = "smile", ["高兴"] = "smile", ["微笑"] = "smile", ["笑"] = "smile", ["愉快"] = "smile", ["快乐"] = "smile", ["轻松"] = "smile",
        ["热切"] = "speak", ["好奇"] = "speak", ["期待"] = "speak", ["说话"] = "speak",
        ["难过"] = "sad", ["伤心"] = "sad", ["悲伤"] = "sad", ["失落"] = "sad", ["想家"] = "sad",
        ["好些了"] = "less_sad", ["释然"] = "less_sad",
        ["哭"] = "cry", ["大哭"] = "cry", ["流泪"] = "cry",
        ["生气"] = "upset", ["不满"] = "upset", ["委屈"] = "upset", ["愤怒"] = "upset", ["反对"] = "upset",
        ["惊讶"] = "surprised", ["吃惊"] = "surprised", ["惊喜"] = "surprised", ["吓一跳"] = "surprised",
        ["震惊"] = "shock",
        ["害怕"] = "distressed", ["不安"] = "distressed", ["担心"] = "distressed", ["紧张"] = "distressed", ["恐惧"] = "distressed",
        ["困"] = "yawn", ["打哈欠"] = "yawn", ["哈欠"] = "yawn", ["犯困"] = "yawn", ["累"] = "yawn",
        ["疑惑"] = "what", ["不解"] = "what", ["困惑"] = "what", ["迷惑"] = "what", ["疑问"] = "what",
        ["愣住"] = "huh", ["发愣"] = "huh", ["呆住"] = "huh", ["愣"] = "huh",
        ["思考"] = "eyeclosed", ["害羞"] = "eyeclosed", ["温柔"] = "eyeclosed", ["回忆"] = "eyeclosed", ["犹豫"] = "eyeclosed", ["闭眼"] = "eyeclosed",
        ["兴奋"] = "pancakes", ["激动"] = "pancakes", ["超开心"] = "pancakes", ["两眼放光"] = "pancakes",
        ["得意"] = "cat", ["调皮"] = "cat", ["坏笑"] = "cat", ["被逗乐"] = "cat",
        ["无语"] = "wtf",
        ["喵"] = "meow",
    };

    static readonly string[] SynonymsByLength = Synonyms.Keys.OrderByDescending(k => k.Length).ToArray();

    /// <summary>The canonical name, or null when the name is not a face.</summary>
    public static string? Normalize(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var n = name.Trim().ToLowerInvariant();
        if (Names.Contains(n)) return n;
        return Aliases.TryGetValue(n, out var a) ? a : null;
    }

    public static string OrDefault(string? name) => Normalize(name) ?? Default;

    /// <summary>The image file (without extension) in Graphics/Faces.</summary>
    public static string File(string name) => OrDefault(name) switch
    {
        "normal" => "niko",
        "cat" => "niko_83c",
        "meow" => "niko_upset_meow",
        var n => "niko_" + n,
    };

    /// <summary>A mood word from inline markup: a face name first, then the synonym table; unknown words give normal.</summary>
    public static string FromMood(string word)
    {
        var w = word.Trim().Trim('*', ' ', '：', ':', '。', '，', ',');
        if (Normalize(w) is { } face) return face;
        if (Synonyms.TryGetValue(w, out var exact)) return exact;
        foreach (var k in SynonymsByLength)
            if (w.Contains(k)) return Synonyms[k];
        return Default;
    }
}
