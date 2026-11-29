using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Beta.Messages;

namespace NikoDesktop;

/// <summary>A reply as a script. <paramref name="RawJson"/> is what the model wrote last (or the script itself when degraded).</summary>
public sealed record ScriptReply(Script Script, string RawJson, IReadOnlyList<Diagnostic> Diagnostics, bool Degraded, int Rounds = 0, string? Notice = null);

public static partial class Brain
{
    public const string DefaultClaudeModel = "claude-opus-5-5";
    /// <summary>Model turns per interaction, rewrites included (§3.7).</summary>
    public const int MaxRounds = 3;
    public const string RefusalText = "唔... 这个我不知道该怎么说。我们聊点别的吧？";

    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };

    /// <summary>Set once the API turned the expanded schema down; later requests go without a schema (§6.7, §10.1).</summary>
    static volatile bool schemaRejected;

    sealed record Completion(string Text, bool Refused, string? Notice = null);

    // ---- replies

    /// <summary>
    /// Asks for a script (§6.2): the model answers, the validator checks, a failing answer gets up to two rewrites, and
    /// what still fails is degraded (§6.3). Only the final script goes into the history. Network errors on the first
    /// request are thrown; the caller says so to the player.
    /// </summary>
    public static async Task<ScriptReply> AskScript(Settings s, string message, IReadOnlyList<string> notes, CancellationToken ct = default)
    {
        if (s.Provider == Provider.Offline)
        {
            var offline = BuiltinScripts.OfflineReply(message);
            return new(offline, ScriptJson.Write(offline), [], false);
        }
        var tier = s.EffectiveTier;
        var memory = Memory.Load();
        var system = SystemPrompt(s, memory, ScriptPrompt.Build(tier));
        var user = InteractionNotes.Compose(notes, message);
        var convo = memory.History.ToList();
        convo.Add(new("user", user));
        var schema = SchemaBuilder.Build(tier);

        Script? final = null;
        string raw = "";
        string? notice = null;
        IReadOnlyList<Diagnostic> diagnostics = [];
        var degraded = false;
        var round = 0;
        while (round < MaxRounds)
        {
            round++;
            Completion c;
            try { c = await Complete(s, system, convo, schema, 8000, ct); }
            catch (Exception e) when (round > 1 && e is not OperationCanceledException)
            {
                DebugLog.Write($"重写请求失败，改用降级：{e.Message}");
                break;
            }
            notice ??= c.Notice;
            if (c.Refused)
            {
                final = Script.Of(ScriptJson.Say(0, RefusalText, "what"));
                raw = c.Text;
                degraded = true;
                break;
            }
            raw = c.Text;
            var parsed = ScriptParser.ParseAndValidate(Fallback.ExtractJson(raw), tier, ScriptSource.Model);
            diagnostics = parsed.Diagnostics;
            if (parsed.Ok) { final = parsed.Script; break; }
            DebugLog.Write($"第 {round} 轮脚本不合格：{string.Join("；", parsed.Errors)}");
            if (round < MaxRounds)
            {
                convo.Add(new("assistant", raw));
                convo.Add(new("user", RewriteRequest(parsed.Diagnostics)));
            }
        }
        if (final is null)
        {
            final = Fallback.Degrade(raw);
            degraded = true;
        }
        memory.AddTurn(user, ScriptJson.Write(final));
        memory.Save();
        return new(final, degraded ? ScriptJson.Write(final) : raw, diagnostics, degraded, round, notice);
    }

    /// <summary>The follow-up turn asking for a corrected script; the rewrite turns never enter the history.</summary>
    public static string RewriteRequest(IReadOnlyList<Diagnostic> diagnostics)
    {
        var b = new StringBuilder("你的脚本有以下问题：\n");
        foreach (var d in diagnostics.Where(d => d.Severity == Severity.Error)) b.Append("- ").Append(d).Append('\n');
        b.Append("只输出修正后的完整 JSON。");
        return b.ToString();
    }

    /// <summary>One line for an ai_say step (§6.4): no history, and nothing is written to it.</summary>
    public static async Task<AiSayResult> AiSay(Settings s, AiSayRequest req, CancellationToken ct = default)
    {
        if (s.Provider == Provider.Offline) return new(false, "", "");
        var system = SystemPrompt(s, Memory.Load(), $$"""
            ## 这一次
            根据提示说一句话，只输出一个 JSON 对象 {"face": "表情名", "text": "Niko 说的话"}，不要输出别的内容。
            face 只能是：{{string.Join(", ", Faces.Names)}}
            """);
        var c = await Complete(s, system, [new("user", "提示：" + req.Hint)], SchemaBuilder.AiSay(), 1000, ct);
        if (c.Refused) return new(false, "", "");
        return ReadLine(c.Text, req.Face);
    }

    /// <summary>Reads {face, text}; plain text is taken as it is.</summary>
    public static AiSayResult ReadLine(string raw, string? defaultFace)
    {
        var json = Fallback.ExtractJson(raw);
        if (json.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                string Get(string n) => doc.RootElement.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";
                var text = Get("text");
                if (text.Length > 0) return new(true, Faces.Normalize(Get("face")) ?? Faces.OrDefault(defaultFace), Fallback.Truncate(text, 300));
            }
            catch (JsonException) { }
            return new(false, "", "");
        }
        var plain = raw.Trim();
        return plain.Length > 0 ? new(true, Faces.OrDefault(defaultFace), Fallback.Truncate(plain, 300)) : new(false, "", "");
    }

    // ---- prompt

    /// <summary>The persona file is copied to the data folder on first use, where the player may edit it.</summary>
    public static string PersonaPath
    {
        get
        {
            var path = Path.Combine(Settings.DataDir, "persona.md");
            if (!File.Exists(path))
            {
                Directory.CreateDirectory(Settings.DataDir);
                using var res = typeof(Brain).Assembly.GetManifestResourceStream("persona.md")!;
                using var file = File.Create(path);
                res.CopyTo(file);
            }
            return path;
        }
    }

    [GeneratedRegex(@"^## 回复格式[^\n]*\n(?:(?!## )[^\n]*(?:\n|$))*", RegexOptions.Multiline)]
    private static partial Regex ReplyFormatSection();

    /// <summary>
    /// Removes the "## 回复格式" section (heading up to the next "## " heading or the end) from a persona written before P1,
    /// so its old JSON format does not fight the script format (§6.10). Everything else stays as it is.
    /// </summary>
    public static string StripReplyFormat(string persona) => ReplyFormatSection().Replace(persona.Replace("\r\n", "\n"), "");

    [GeneratedRegex(@"^## 语气示范[^\n]*\n(?:(?!## )[^\n]*(?:\n|$))*", RegexOptions.Multiline)]
    private static partial Regex ToneSection();

    /// <summary>
    /// In a persona written before P1, the "## 语气示范" section shows answers as {"face": ..., "text": ..., "remember": ...}.
    /// For the prompt only, those lines become plain dialogue like the shipped persona ("Niko（smile）：……"); remember is
    /// dropped, and a JSON-looking line that cannot be read is left out. Other sections and other lines stay as they are.
    /// </summary>
    public static string RewriteOldExamples(string persona) => ToneSection().Replace(persona.Replace("\r\n", "\n"), m =>
    {
        var lines = new List<string>();
        foreach (var line in m.Value.Split('\n'))
        {
            var t = line.Trim();
            if (!t.StartsWith('{')) { lines.Add(line); continue; }
            try
            {
                using var doc = JsonDocument.Parse(t);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String
                    && text.GetString()!.Trim().Length > 0)
                {
                    var face = root.TryGetProperty("face", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() : null;
                    lines.Add($"Niko（{Faces.OrDefault(face)}）：{text.GetString()!.Trim()}");
                }
            }
            catch (JsonException) { }   // unreadable example: left out
        }
        return string.Join("\n", lines);
    });

    /// <summary>The persona as it goes into the prompt: old reply format removed, old examples rewritten (§6.10).</summary>
    public static string PreparePersona(string persona) => RewriteOldExamples(StripReplyFormat(persona));

    public static string SystemPrompt(Settings s, Memory m, string format)
    {
        var b = new StringBuilder(PreparePersona(File.ReadAllText(PersonaPath)).TrimEnd());
        b.Append("\n\n").Append(format.TrimEnd()).Append('\n');
        b.Append($"\n## 现在\n时间：{DateTime.Now:yyyy-MM-dd dddd HH:mm}\n");
        if (s.PlayerName.Length > 0) b.Append($"玩家的名字：{s.PlayerName}\n");
        if (m.Facts.Count > 0) b.Append("\n## 你记得的事\n- ").AppendJoin("\n- ", m.Facts).Append('\n');
        return b.ToString();
    }

    // ---- providers

    static Task<Completion> Complete(Settings s, string system, IReadOnlyList<Turn> convo, JsonObject? schema, int maxTokens, CancellationToken ct) =>
        s.Provider == Provider.Claude ? CompleteClaude(s, system, convo, schema, maxTokens, ct) : CompleteOpenAI(s, system, convo, maxTokens, ct);

    static async Task<Completion> CompleteOpenAI(Settings s, string system, IReadOnlyList<Turn> convo, int maxTokens, CancellationToken ct)
    {
        if (s.BaseUrl.Length == 0 || s.Model.Length == 0) throw new InvalidOperationException("请先在设置里填写接口地址和模型名。");
        var messages = new JsonArray { new JsonObject { ["role"] = "system", ["content"] = system } };
        foreach (var t in convo) messages.Add(new JsonObject { ["role"] = t.Role, ["content"] = t.Text });

        async Task<(bool Ok, int Status, string Body)> Send(bool jsonMode)
        {
            var body = new JsonObject { ["model"] = s.Model, ["messages"] = messages.DeepClone(), ["max_tokens"] = maxTokens };
            if (jsonMode) body["response_format"] = new JsonObject { ["type"] = "json_object" };
            using var req = new HttpRequestMessage(HttpMethod.Post, s.BaseUrl.TrimEnd('/') + "/chat/completions")
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            if (s.ApiKey is { Length: > 0 } key) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var res = await Http.SendAsync(req, ct);
            return (res.IsSuccessStatusCode, (int)res.StatusCode, await res.Content.ReadAsStringAsync(ct));
        }

        string? notice = null;
        var r = await Send(s.JsonMode);
        // §6.8: a service that does not know response_format gets the request once more without it.
        if (!r.Ok && s.JsonMode && r.Status == 400 && r.Body.Contains("response_format", StringComparison.OrdinalIgnoreCase))
        {
            DebugLog.Write("接口不支持 response_format，去掉后重试。");
            notice = "这个接口不支持 JSON 模式，可以在设置里把“JSON 模式”关掉。";
            r = await Send(false);
        }
        if (!r.Ok) throw new InvalidOperationException($"接口返回 {r.Status}：{Short(r.Body)}");
        try
        {
            using var doc = JsonDocument.Parse(r.Body);
            var text = doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "";
            return new(text, false, notice);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or IndexOutOfRangeException)
        {
            throw new InvalidOperationException("看不懂接口的返回内容：" + Short(r.Body));
        }
    }

    static async Task<Completion> CompleteClaude(Settings s, string system, IReadOnlyList<Turn> convo, JsonObject? schema, int maxTokens, CancellationToken ct)
    {
        if (s.ApiKey.Length == 0) throw new InvalidOperationException("请先在设置里填写 Claude API 密钥。");
        var client = s.BaseUrl.Length > 0
            ? new AnthropicClient { ApiKey = s.ApiKey, BaseUrl = s.BaseUrl.TrimEnd('/') }
            : new AnthropicClient { ApiKey = s.ApiKey };
        var model = s.Model.Length > 0 ? s.Model : DefaultClaudeModel;
        var messages = convo.Select(t => t.Role == "user"
            ? (BetaMessageParam)new BetaUserMessageParam { Content = t.Text }
            : new BetaAssistantMessageParam { Content = t.Text }).ToList();

        // Opus 5.5 / 5 and Sonnet 5.5 take an effort level and the server-side refusal fallback; other models may not.
        var current = model.StartsWith("claude-opus-5") || model.StartsWith("claude-sonnet-5-5");
        MessageCreateParams Request(JsonObject? format)
        {
            BetaOutputConfig? output = format is null
                ? (current ? new BetaOutputConfig { Effort = Effort.Low } : null)
                : current
                    ? new BetaOutputConfig { Effort = Effort.Low, Format = new BetaJsonOutputFormat { Schema = ToSchema(format) } }
                    : new BetaOutputConfig { Format = new BetaJsonOutputFormat { Schema = ToSchema(format) } };
            var request = new MessageCreateParams { Model = model, MaxTokens = maxTokens, System = system, Messages = messages };
            if (output is not null) request = request with { OutputConfig = output };
            if (current) request = request with { Betas = ["server-side-fallback-2026-07-01"], Fallbacks = new Default() };
            return request;
        }

        BetaMessage res;
        var useSchema = schema is not null && !schemaRejected;
        try { res = await client.Beta.Messages.Create(Request(useSchema ? schema : null), ct); }
        catch (AnthropicBadRequestException e) when (useSchema)
        {
            // §10.1: the expanded schema is the first choice; if this API or model turns it down, go on without one.
            DebugLog.Write("Claude 不接受脚本 Schema，改为不带 Schema：" + e.Message);
            schemaRejected = true;
            res = await client.Beta.Messages.Create(Request(null), ct);
        }
        if (res.StopReason == "refusal") return new("", true);
        var text = new StringBuilder();
        foreach (var block in res.Content)
            if (block.TryPickText(out var t)) text.Append(t.Text);
        if (text.Length == 0) throw new InvalidOperationException("Claude 没有返回文字。");
        return new(text.ToString(), false);
    }

    static Dictionary<string, JsonElement> ToSchema(JsonObject schema) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(schema.ToJsonString())!;

    static string Short(string s) => s.Length > 200 ? s[..200] + "…" : s;
}
