using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Anthropic;
using Anthropic.Models.Beta.Messages;

namespace NikoDesktop;

public sealed record Reply(string Face, string Text, string Remember = "");

public static class Brain
{
    public const string DefaultClaudeModel = "claude-opus-5-5";
    public static readonly string[] Faces =
        ["normal", "smile", "speak", "surprised", "shock", "sad", "less_sad", "cry", "upset", "distressed", "what", "huh", "yawn", "eyeclosed", "pancakes", "cat"];

    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };

    /// <summary>Asks the configured provider. Memory is only written when an answer arrived.</summary>
    public static async Task<Reply> Ask(Settings s, string message, CancellationToken ct = default)
    {
        if (s.Provider == Provider.Offline) return Offline(message);
        var memory = Memory.Load();
        var reply = s.Provider == Provider.Claude
            ? await AskClaude(s, memory, message, ct)
            : await AskOpenAI(s, memory, message, ct);
        memory.Add(message, reply.Text, reply.Remember);
        return reply;
    }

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

    static string SystemPrompt(Settings s, Memory m)
    {
        var b = new StringBuilder(File.ReadAllText(PersonaPath));
        b.Append($"\n## 现在\n时间：{DateTime.Now:yyyy-MM-dd dddd HH:mm}\n");
        if (s.PlayerName.Length > 0) b.Append($"玩家的名字：{s.PlayerName}\n");
        if (m.Facts.Count > 0) b.Append("\n## 你记得的事\n- ").AppendJoin("\n- ", m.Facts).Append('\n');
        return b.ToString();
    }

    static async Task<Reply> AskOpenAI(Settings s, Memory m, string message, CancellationToken ct)
    {
        if (s.BaseUrl.Length == 0 || s.Model.Length == 0) throw new InvalidOperationException("请先在设置里填写接口地址和模型名。");
        var messages = new List<object> { new { role = "system", content = SystemPrompt(s, m) } };
        messages.AddRange(m.History.Select(t => (object)new { role = t.Role, content = t.Text }));
        messages.Add(new { role = "user", content = message });

        using var req = new HttpRequestMessage(HttpMethod.Post, s.BaseUrl.TrimEnd('/') + "/chat/completions")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { model = s.Model, messages }), Encoding.UTF8, "application/json"),
        };
        if (s.ApiKey is { Length: > 0 } key) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var res = await Http.SendAsync(req, ct);
        var body = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode) throw new InvalidOperationException($"接口返回 {(int)res.StatusCode}：{Short(body)}");
        try
        {
            using var doc = JsonDocument.Parse(body);
            var text = doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "";
            return Parse(text);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or IndexOutOfRangeException)
        {
            throw new InvalidOperationException("看不懂接口的返回内容：" + Short(body));
        }
    }

    static async Task<Reply> AskClaude(Settings s, Memory m, string message, CancellationToken ct)
    {
        if (s.ApiKey.Length == 0) throw new InvalidOperationException("请先在设置里填写 Claude API 密钥。");
        var client = s.BaseUrl.Length > 0
            ? new AnthropicClient { ApiKey = s.ApiKey, BaseUrl = s.BaseUrl.TrimEnd('/') }
            : new AnthropicClient { ApiKey = s.ApiKey };
        var model = s.Model.Length > 0 ? s.Model : DefaultClaudeModel;

        var messages = m.History.Select(t => t.Role == "user"
            ? (BetaMessageParam)new BetaUserMessageParam { Content = t.Text }
            : new BetaAssistantMessageParam { Content = t.Text }).ToList();
        messages.Add(new BetaUserMessageParam { Content = message });

        var schema = new Dictionary<string, JsonElement>
        {
            ["type"] = JsonSerializer.SerializeToElement("object"),
            ["properties"] = JsonSerializer.SerializeToElement(new
            {
                face = new { type = "string", @enum = Faces },
                text = new { type = "string" },
                remember = new { type = "string" },
            }),
            ["required"] = JsonSerializer.SerializeToElement(new[] { "face", "text", "remember" }),
            ["additionalProperties"] = JsonSerializer.SerializeToElement(false),
        };
        var format = new BetaJsonOutputFormat { Schema = schema };
        // Opus 5.5 / 5 and Sonnet 5.5 take an effort level and the server-side refusal fallback; other models may not.
        var current = model.StartsWith("claude-opus-5") || model.StartsWith("claude-sonnet-5-5");
        var request = new MessageCreateParams
        {
            Model = model,
            MaxTokens = 8000,
            System = SystemPrompt(s, m),
            Messages = messages,
            OutputConfig = current ? new BetaOutputConfig { Effort = Effort.Low, Format = format } : new BetaOutputConfig { Format = format },
        };
        if (current) request = request with { Betas = ["server-side-fallback-2026-07-01"], Fallbacks = new Default() };

        var res = await client.Beta.Messages.Create(request, ct);
        if (res.StopReason == "refusal") return new("what", "唔……这个我不知道该怎么说。我们聊点别的吧？");
        var text = new StringBuilder();
        foreach (var block in res.Content)
            if (block.TryPickText(out var t)) text.Append(t.Text);
        if (text.Length == 0) throw new InvalidOperationException("Claude 没有返回文字。");
        return Parse(text.ToString());
    }

    /// <summary>Reads the JSON answer; a model that ignored the format still gets its words shown.</summary>
    public static Reply Parse(string raw)
    {
        int a = raw.IndexOf('{'), b = raw.LastIndexOf('}');
        if (a >= 0 && b > a)
        {
            try
            {
                using var doc = JsonDocument.Parse(raw[a..(b + 1)]);
                string Get(string name) => doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
                var text = Get("text");
                if (text.Length > 0) return new(Faces.Contains(Get("face")) ? Get("face") : "normal", text, Get("remember"));
            }
            catch (JsonException) { }
        }
        var plain = raw.Trim();
        return new("normal", plain.Length > 0 ? plain : "……");
    }

    static string Short(string s) => s.Length > 200 ? s[..200] + "…" : s;

    public static Reply Offline(string message)
    {
        bool Has(params string[] words) => words.Any(w => message.Contains(w, StringComparison.OrdinalIgnoreCase));
        if (Has("煎饼", "松饼", "pancake")) return new("pancakes", "薄煎饼！你也喜欢吗？");
        if (Has("你好", "嗨", "hello")) return new("smile", "噢！你好。我们又见面了。");
        if (Has("晚安", "再见", "拜拜")) return new("smile", "嗯，晚安。做个好梦。");
        if (Has("难过", "伤心", "累")) return new("less_sad", "噢... 那先歇一会儿吧。我在这里陪你。");
        if (Has("喵", "猫")) return new("upset", "我不是猫！");
        return Pick(
            new("what", "嗯... 我现在还听不太懂。接上 AI 以后应该就可以了。"),
            new("huh", "那个... 你能在设置里帮我接上 AI 吗？"),
            new("smile", "嗯，我在听。"));
    }

    public static Reply Idle() => Pick(
        new("yawn", "*哈欠*... 有点困了。"),
        new("smile", "这里的地面好平。村子里可没有这样的路。"),
        new("huh", "等等，那些小方块是做什么用的？"),
        new("pancakes", "不知道这里... 有没有薄煎饼。"),
        new("normal", "你还在忙吗？记得喝点水。"));

    static Reply Pick(params Reply[] list) => list[Random.Shared.Next(list.Length)];
}
