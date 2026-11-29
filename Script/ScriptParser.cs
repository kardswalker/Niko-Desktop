using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NikoDesktop;

/// <summary>JSON → syntax tree plus diagnostics. Only structure is checked here; tier, source and limits are in <see cref="ScriptValidator"/>.</summary>
public static partial class ScriptParser
{
    public const int MaxBytes = 32 * 1024;

    static readonly JsonDocumentOptions Options = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = 64 };

    [GeneratedRegex("^[A-Za-z0-9_]{1,32}$")] public static partial Regex VarName();
    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")] public static partial Regex SoundName();

    public static ParseResult ParseAndValidate(string json, Tier tier, ScriptSource source)
    {
        var parsed = Parse(json);
        if (parsed.Script is null) return parsed;
        return parsed with { Diagnostics = [.. parsed.Diagnostics, .. ScriptValidator.Validate(parsed.Script, tier, source)] };
    }

    public static ParseResult Parse(string json)
    {
        var bag = new DiagnosticBag();
        var bytes = Encoding.UTF8.GetByteCount(json);
        if (bytes > MaxBytes)
        {
            bag.Error("limit.size", "", $"脚本太长了：{bytes / 1024} KB，最多 {MaxBytes / 1024} KB。");
            return new(null, bag.Items);
        }
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json, Options); }
        catch (JsonException e)
        {
            bag.Error("json.invalid", "", "不是合法的 JSON：" + e.Message);
            return new(null, bag.Items);
        }
        using (doc)
        {
            var reader = new Reader(bag);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                bag.Warn("envelope.bare_array", "", "直接输出了步骤数组，已按 {\"v\": 1, \"steps\": [...]} 处理。");
                return new(new Script(1, reader.Block(root, "steps"), []), bag.Items);
            }
            if (root.ValueKind != JsonValueKind.Object)
            {
                bag.Error("envelope.steps", "", "脚本必须是一个 JSON 对象：{\"v\": 1, \"steps\": [...]}。");
                return new(null, bag.Items);
            }
            var ok = true;
            if (!root.TryGetProperty("v", out var v) || v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var version) || version != 1)
            {
                bag.Error("envelope.version", "v", "\"v\" 必须是 1。");
                ok = false;
            }
            List<string> uses = [];
            if (root.TryGetProperty("uses", out var u) && u.ValueKind == JsonValueKind.Array)
                uses.AddRange(u.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!));
            foreach (var p in root.EnumerateObject())
                if (p.Name is not ("v" or "steps" or "uses"))
                    bag.Warn("step.unknown_field", p.Name, $"未知的键“{p.Name}”，已忽略。");
            if (!root.TryGetProperty("steps", out var steps) || steps.ValueKind != JsonValueKind.Array)
            {
                bag.Error("envelope.steps", "steps", "缺少 \"steps\" 数组。");
                return new(null, bag.Items);
            }
            var list = reader.Block(steps, "steps");
            return new(ok ? new Script(1, list, uses) : null, bag.Items);
        }
    }

    /// <summary>
    /// The steps a compute returned (§3.7): a JSON array parsed as a block whose paths start with <paramref name="path"/>
    /// (e.g. "steps[2].steps"). Validation is separate, see <see cref="ScriptValidator.ValidateReturned"/>.
    /// </summary>
    public static (IReadOnlyList<Step> Steps, IReadOnlyList<Diagnostic> Diagnostics) ParseSteps(string jsonArray, string path)
    {
        var bag = new DiagnosticBag();
        using var doc = JsonDocument.Parse(jsonArray, Options);
        var steps = new Reader(bag).Block(doc.RootElement, path);
        return (steps, bag.Items);
    }

    /// <summary>Text length as people count it: one per character, surrogate pairs counted once.</summary>
    public static int Length(string s) => s.EnumerateRunes().Count();

    sealed class Reader(DiagnosticBag bag)
    {
        public IReadOnlyList<Step> Block(JsonElement array, string path)
        {
            var list = new List<Step>();
            var i = 0;
            foreach (var e in array.EnumerateArray())
            {
                if (Step(e, $"{path}[{i}]") is { } s) list.Add(s);
                i++;
            }
            return list;
        }

        IReadOnlyList<Step>? OptionalBlock(JsonElement obj, string key, string path, bool required)
        {
            if (!obj.TryGetProperty(key, out var e) || e.ValueKind == JsonValueKind.Null)
            {
                if (required) bag.Error("arg.missing", path, $"缺少 \"{key}\" 步骤数组。");
                return null;
            }
            if (e.ValueKind != JsonValueKind.Array) { bag.Error("arg.type", path, $"\"{key}\" 必须是步骤数组。"); return null; }
            return Block(e, path);
        }

        Step? Step(JsonElement e, string path)
        {
            if (e.ValueKind != JsonValueKind.Object) { bag.Error("step.not_object", path, "每个步骤必须是一个 JSON 对象，例如 {\"say\": \"你好\"}。"); return null; }
            var props = e.EnumerateObject().Select(p => p.Name).Distinct().ToList();
            var names = props.Where(StepNames.All.Contains).ToList();
            if (names.Count == 0)
            {
                var others = props.Where(p => p is not ("when" or "into") && !StepNames.AllAux.Contains(p)).ToList();
                if (others.Count > 0)
                    bag.Error("step.unknown", path, $"未知的步骤名“{string.Join("”、“", others)}”。可用的步骤：{string.Join(", ", StepNames.All)}。");
                else
                    bag.Error("step.ambiguous", path, "这个步骤没有步骤名，例如 {\"say\": \"...\"}。");
                return null;
            }
            if (names.Count > 1)
            {
                var hint = names.Contains("say") && names.Contains("face") ? "要给台词指定表情，请写成 {\"say\": {\"text\": \"...\", \"face\": \"...\"}}。" : "请拆成多个步骤。";
                bag.Error("step.ambiguous", path, $"一个步骤只能有一个步骤名，这里有 {string.Join("、", names)}。{hint}");
                return null;
            }
            var name = names[0];
            var aux = StepNames.AuxKeys(name);
            foreach (var p in props)
                if (p != name && p is not ("when" or "into") && !aux.Contains(p))
                    bag.Warn("step.unknown_field", $"{path}.{p}", $"“{name}” 步骤不认识 “{p}” 这个键，已忽略。");

            string? when = null, into = null;
            if (e.TryGetProperty("when", out var w))
            {
                if (w.ValueKind == JsonValueKind.String && w.GetString()!.Trim().Length > 0) when = w.GetString()!;
                else bag.Error("arg.type", $"{path}.when", "\"when\" 必须是一个表达式字符串。");
            }
            if (e.TryGetProperty("into", out var n))
            {
                if (n.ValueKind == JsonValueKind.String && VarName().IsMatch(n.GetString()!)) into = n.GetString()!;
                else bag.Error("arg.name", $"{path}.into", "\"into\" 必须是变量名：1 到 32 个字母、数字或下划线。");
            }
            var a = $"{path}.{name}";
            var v = e.GetProperty(name);
            return name switch
            {
                "say" => Say(v, path, a, when, into),
                "face" => Text(v, a, "表情名", 1, 32) is { } f ? new FaceStep(path, when, into, Face(f, a)) : null,
                "move" => Move(v, a) is { } t ? new MoveStep(path, when, into, t) : null,
                "turn" => Turn(v, a) is { } d ? new TurnStep(path, when, into, d) : null,
                "emote" => OneOf(v, a, "动作", StepNames.Emotes) is { } m ? new EmoteStep(path, when, into, m) : null,
                "sound" => Sound(v, a) is { } s ? new SoundStep(path, when, into, s) : null,
                "wait" => Number(v, a, "等待秒数", 0, 30) is { } sec ? new WaitStep(path, when, into, sec) : null,
                "wait_for" => WaitFor(e, v, path, a, when, into),
                "choice" => Choice(e, v, path, a, when, into),
                "ask" => Text(v, a, "提示文字", 1, 100) is { } q ? new AskStep(path, when, into, q) : null,
                "if" => If(e, v, path, a, when, into),
                "repeat" => Repeat(e, v, path, a, when, into),
                "stop" => True(v, a) ? new StopStep(path, when, into) : null,
                "remember" => Text(v, a, "要记住的事", 1, 100) is { } r ? new RememberStep(path, when, into, r) : null,
                "close_dialog" => True(v, a) ? new CloseDialogStep(path, when, into) : null,
                "set_session" => SetSession(v, path, a, when, into),
                "ai_say" => AiSay(v, path, a, when, into),
                "compute" => Code(v, a) is { } code ? new ComputeStep(path, when, into, code) : null,
                _ => null,
            };
        }

        // ---- steps

        Step? Say(JsonElement v, string path, string a, string? when, string? into)
        {
            if (v.ValueKind == JsonValueKind.String)
                return Text(v, a, "台词", 1, 300) is { } t ? new SayStep(path, when, into, t, null) : null;
            if (v.ValueKind != JsonValueKind.Object) { bag.Error("arg.type", a, "\"say\" 必须是字符串，或 {\"text\": \"...\", \"face\": \"...\"}。"); return null; }
            Fields(v, a, "text", "face");
            var text = Required(v, "text", a) is { } te ? Text(te, $"{a}.text", "台词", 1, 300) : null;
            string? face = null;
            if (v.TryGetProperty("face", out var fe) && fe.ValueKind != JsonValueKind.Null)
                face = Text(fe, $"{a}.face", "表情名", 1, 32) is { } f ? Face(f, $"{a}.face") : null;
            return text is null ? null : new SayStep(path, when, into, text, face);
        }

        MoveTarget? Move(JsonElement v, string a)
        {
            if (v.ValueKind == JsonValueKind.String)
                return OneOf(v, a, "目标", StepNames.MoveTargets) is { } n ? new NamedTarget(n) : null;
            if (v.ValueKind != JsonValueKind.Object) { bag.Error("arg.type", a, "\"move\" 必须是目标名，或 {\"x\": 0到1, \"y\": 0到1}。"); return null; }
            Fields(v, a, "x", "y");
            var x = Required(v, "x", a) is { } xe ? Number(xe, $"{a}.x", "x", 0, 1) : null;
            var y = Required(v, "y", a) is { } ye ? Number(ye, $"{a}.y", "y", 0, 1) : null;
            return x is { } xx && y is { } yy ? new RatioTarget(xx, yy) : null;
        }

        Direction? Turn(JsonElement v, string a) => OneOf(v, a, "方向", ["down", "left", "right", "up"]) switch
        {
            "down" => Direction.Down,
            "left" => Direction.Left,
            "right" => Direction.Right,
            "up" => Direction.Up,
            _ => null,
        };

        string? Sound(JsonElement v, string a)
        {
            if (v.ValueKind != JsonValueKind.String) { bag.Error("arg.type", a, "音效名必须是字符串。"); return null; }
            var s = v.GetString()!;
            if (!SoundName().IsMatch(s)) { bag.Error("arg.name", a, $"音效名“{s}”不合规：只能用字母、数字、下划线和连字符，不带扩展名。"); return null; }
            return s;
        }

        Step? WaitFor(JsonElement e, JsonElement v, string path, string a, string? when, string? into)
        {
            var ev = OneOf(v, a, "事件", ["click"]);
            double timeout = 20;
            if (e.TryGetProperty("timeout", out var t)) timeout = Number(t, $"{path}.timeout", "timeout", 1, 120) ?? 20;
            return ev is null ? null : new WaitForStep(path, when, into, ev, timeout);
        }

        Step? Choice(JsonElement e, JsonElement v, string path, string a, string? when, string? into)
        {
            double timeout = 60;
            if (e.TryGetProperty("timeout", out var t)) timeout = Number(t, $"{path}.timeout", "timeout", 5, 300) ?? 60;
            var onTimeout = OptionalBlock(e, "on_timeout", $"{path}.on_timeout", false);
            if (v.ValueKind != JsonValueKind.Array) { bag.Error("arg.type", a, "\"choice\" 必须是选项数组：[{\"label\": \"...\", \"do\": [...]}]。"); return null; }
            var count = v.GetArrayLength();
            var bad = count is < 2 or > 4;
            if (bad) bag.Error("arg.range", a, $"选项数量必须在 2 到 4 之间，现在是 {count}。");
            var options = new List<ChoiceOption>();
            var i = 0;
            foreach (var o in v.EnumerateArray())
            {
                var op = $"{a}[{i++}]";
                if (o.ValueKind != JsonValueKind.Object) { bag.Error("arg.type", op, "每个选项必须是 {\"label\": \"...\", \"do\": [...]}。"); bad = true; continue; }
                Fields(o, op, "label", "do");
                var label = Required(o, "label", op) is { } le ? Text(le, $"{op}.label", "选项文字", 1, 20) : null;
                var block = OptionalBlock(o, "do", $"{op}.do", false) ?? [];
                if (label is null) { bad = true; continue; }
                options.Add(new(label, block));
            }
            return bad ? null : new ChoiceStep(path, when, into, options, timeout, onTimeout);
        }

        Step? If(JsonElement e, JsonElement v, string path, string a, string? when, string? into)
        {
            var cond = Text(v, a, "条件表达式", 1, 500);
            var then = OptionalBlock(e, "then", $"{path}.then", true);
            var @else = OptionalBlock(e, "else", $"{path}.else", false);
            return cond is null || then is null ? null : new IfStep(path, when, into, cond, then, @else);
        }

        Step? Repeat(JsonElement e, JsonElement v, string path, string a, string? when, string? into)
        {
            var n = Number(v, a, "次数", 1, 10);
            if (n is { } d && d != Math.Floor(d)) { bag.Error("arg.type", a, "次数必须是整数。"); n = null; }
            var block = OptionalBlock(e, "do", $"{path}.do", true);
            return n is null || block is null ? null : new RepeatStep(path, when, into, (int)n, block);
        }

        Step? SetSession(JsonElement v, string path, string a, string? when, string? into)
        {
            if (v.ValueKind != JsonValueKind.Object) { bag.Error("arg.type", a, "\"set_session\" 必须是 {\"key\": \"...\", \"value\": ...}。"); return null; }
            Fields(v, a, "key", "value");
            string? key = null;
            if (Required(v, "key", a) is { } ke)
            {
                if (ke.ValueKind == JsonValueKind.String && VarName().IsMatch(ke.GetString()!)) key = ke.GetString();
                else bag.Error("arg.name", $"{a}.key", "\"key\" 必须是 1 到 32 个字母、数字或下划线。");
            }
            JsonElement? value = null;
            if (Required(v, "value", a) is { } ve)
            {
                switch (ve.ValueKind)
                {
                    case JsonValueKind.String when Length(ve.GetString()!) > 200:
                        bag.Error("arg.range", $"{a}.value", "字符串值最多 200 字。"); break;
                    case JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False:
                        value = ve.Clone(); break;
                    default:
                        bag.Error("arg.type", $"{a}.value", "\"value\" 只能是字符串、数字或布尔值。"); break;
                }
            }
            return key is null || value is null ? null : new SetSessionStep(path, when, into, key, value.Value);
        }

        Step? AiSay(JsonElement v, string path, string a, string? when, string? into)
        {
            if (v.ValueKind != JsonValueKind.Object) { bag.Error("arg.type", a, "\"ai_say\" 必须是 {\"hint\": \"...\", \"fallback\": \"...\"}。"); return null; }
            Fields(v, a, "hint", "fallback", "face");
            var hint = Required(v, "hint", a) is { } h ? Text(h, $"{a}.hint", "提示", 1, 200) : null;
            var fallback = Required(v, "fallback", a) is { } f ? Text(f, $"{a}.fallback", "备用台词", 1, 300) : null;
            string? face = null;
            if (v.TryGetProperty("face", out var fe) && fe.ValueKind != JsonValueKind.Null)
                face = Text(fe, $"{a}.face", "表情名", 1, 32) is { } fn ? Face(fn, $"{a}.face") : null;
            return hint is null || fallback is null ? null : new AiSayStep(path, when, into, hint, fallback, face);
        }

        string? Code(JsonElement v, string a)
        {
            if (v.ValueKind != JsonValueKind.String) { bag.Error("arg.type", a, "\"compute\" 必须是一段 JavaScript 代码字符串（函数体）。"); return null; }
            var code = v.GetString()!;
            if (code.Trim().Length == 0 || code.Length > SandboxEngine.MaxCodeLength)
            {
                bag.Error("arg.range", a, $"compute 的代码长度必须在 1 到 {SandboxEngine.MaxCodeLength} 个字符之间，现在是 {code.Length}。");
                return null;
            }
            return code;
        }

        // ---- arguments

        void Fields(JsonElement obj, string path, params string[] known)
        {
            foreach (var p in obj.EnumerateObject())
                if (!known.Contains(p.Name)) bag.Warn("step.unknown_field", $"{path}.{p.Name}", $"不认识 “{p.Name}” 这个键，已忽略。");
        }

        JsonElement? Required(JsonElement obj, string key, string path)
        {
            if (obj.TryGetProperty(key, out var e) && e.ValueKind != JsonValueKind.Null) return e;
            bag.Error("arg.missing", $"{path}.{key}", $"缺少 \"{key}\"。");
            return null;
        }

        string? Text(JsonElement v, string path, string what, int min, int max)
        {
            if (v.ValueKind != JsonValueKind.String) { bag.Error("arg.type", path, $"{what}必须是字符串。"); return null; }
            var s = v.GetString()!;
            var n = Length(s.Trim());
            if (n < min || Length(s) > max) { bag.Error("arg.range", path, $"{what}的长度必须在 {min} 到 {max} 字之间，现在是 {Length(s)} 字。"); return null; }
            return s;
        }

        double? Number(JsonElement v, string path, string what, double min, double max)
        {
            if (v.ValueKind != JsonValueKind.Number) { bag.Error("arg.type", path, $"{what}必须是数字。"); return null; }
            var d = v.GetDouble();
            if (d < min || d > max) { bag.Error("arg.range", path, $"{what}必须在 {min} 到 {max} 之间，现在是 {d}。"); return null; }
            return d;
        }

        string? OneOf(JsonElement v, string path, string what, string[] allowed)
        {
            if (v.ValueKind != JsonValueKind.String) { bag.Error("arg.type", path, $"{what}必须是字符串。"); return null; }
            var s = v.GetString()!;
            if (allowed.Contains(s)) return s;
            bag.Error("arg.range", path, $"不认识的{what}“{s}”，只能是：{string.Join(", ", allowed)}。");
            return null;
        }

        bool True(JsonElement v, string path)
        {
            if (v.ValueKind == JsonValueKind.True) return true;
            bag.Error("arg.type", path, "值必须是 true。");
            return false;
        }

        string Face(string name, string path)
        {
            if (Faces.Normalize(name) is { } f) return f;
            bag.Warn("face.unknown", path, $"不认识的表情“{name}”，会显示 normal。可用的表情：{string.Join(", ", Faces.Names)}。");
            return name;
        }
    }
}
