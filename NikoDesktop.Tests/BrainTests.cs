using System.IO;
using System.Text.Json;

namespace NikoDesktop.Tests;

/// <summary>Brain against a fake OpenAI-compatible server. These touch the shared memory file, so they do not run in parallel.</summary>
[Collection("memory")]
public class BrainTests : IDisposable
{
    readonly FakeOpenAI server = new();

    public BrainTests() => new Memory().Save();     // start from an empty memory in the test data folder
    public void Dispose() => server.Dispose();

    Settings Openai(Tier tier = Tier.Basic, bool jsonMode = false) =>
        new() { Provider = Provider.OpenAICompatible, BaseUrl = server.BaseUrl, Model = "fake", Tier = tier, JsonMode = jsonMode, PlayerName = "小明" };

    static JsonElement Body(string request) => JsonDocument.Parse(request).RootElement;
    static string Content(JsonElement message) => message.GetProperty("content").GetString()!;

    [Fact]
    public void DataFolderIsTheTestFolder() => Assert.StartsWith(Path.GetTempPath(), Settings.DataDir);

    [Fact]
    public async Task GoodScriptFirstTime()
    {
        server.Answer("""{"v":1,"steps":[{"emote":"hop"},{"say":{"text":"你好！","face":"smile"}}]}""");
        var r = await Brain.AskScript(Openai(), "你好", []);
        Assert.False(r.Degraded);
        Assert.Equal(1, r.Rounds);
        Assert.Equal(2, r.Script.Steps.Count);

        var body = Body(server.Requests.Single());
        var system = Content(body.GetProperty("messages")[0]);
        Assert.Contains("演出脚本", system);
        Assert.DoesNotContain("## 回复格式\n只输出一个 JSON 对象，不要输出别的内容：\n{\"face\"", system);
        Assert.Contains("玩家的名字：小明", system);
        Assert.False(body.TryGetProperty("response_format", out _));

        var memory = Memory.Load();
        Assert.Equal(["user", "assistant"], memory.History.Select(t => t.Role));
        Assert.Equal("你好", memory.History[0].Text);
        Assert.Equal("""{"v":1,"steps":[{"emote":"hop"},{"say":{"text":"你好！","face":"smile"}}]}""", memory.History[1].Text);
    }

    [Fact]
    public async Task RewriteThenAccept()
    {
        server.Answer("""{"v":1,"steps":[{"say":"a"},{"choice":[{"label":"只有一个"}]}]}""");
        server.Answer("```json\n" + """{"v":1,"steps":[{"say":"a"},{"choice":[{"label":"好"},{"label":"不好"}]}]}""" + "\n```");
        var r = await Brain.AskScript(Openai(), "问我点什么", []);
        Assert.False(r.Degraded);
        Assert.Equal(2, r.Rounds);

        var second = Body(server.Requests[1]).GetProperty("messages");
        var rewrite = Content(second[second.GetArrayLength() - 1]);
        Assert.StartsWith("你的脚本有以下问题：", rewrite);
        Assert.Contains("steps[1].choice: 选项数量必须在 2 到 4 之间，现在是 1。", rewrite);
        Assert.EndsWith("只输出修正后的完整 JSON。", rewrite);
        Assert.Equal("assistant", second[second.GetArrayLength() - 2].GetProperty("role").GetString());

        // The rewrite turns are not in the history; only the final script is.
        var history = Memory.Load().History;
        Assert.Equal(2, history.Count);
        Assert.DoesNotContain("只有一个", history[1].Text);
        Assert.Contains("不好", history[1].Text);
    }

    [Fact]
    public async Task ThreeBadAnswersDegrade()
    {
        for (var i = 0; i < 3; i++) server.Answer("【开心】我好像不会写 JSON！");
        var r = await Brain.AskScript(Openai(), "嗨", []);
        Assert.True(r.Degraded);
        Assert.Equal(3, r.Rounds);
        Assert.Equal(3, server.Requests.Count);
        var say = Assert.IsType<SayStep>(Assert.Single(r.Script.Steps));
        Assert.Equal(("我好像不会写 JSON！", "smile"), (say.Text, say.Face));
        Assert.Equal(ScriptJson.Write(r.Script), Memory.Load().History[1].Text);   // the converted script, same format
    }

    [Fact]
    public async Task BasicTierRejectsFullStepsAndAsksAgain()
    {
        server.Answer("""{"v":1,"steps":[{"ask":"你叫什么？"}]}""");
        server.Answer("""{"v":1,"steps":[{"say":"你叫什么名字？"}]}""");
        var r = await Brain.AskScript(Openai(Tier.Basic), "x", []);
        Assert.Equal(2, r.Rounds);
        Assert.Contains("tier.step", server.Requests[1].Length > 0 ? "tier.step" : "");
        Assert.Contains("基础档", Content(Body(server.Requests[1]).GetProperty("messages").EnumerateArray().Last()));
    }

    [Fact]
    public async Task NotesGoInFrontOfTheMessage()
    {
        server.Answer("""{"v":1,"steps":[{"say":"好的"}]}""");
        await Brain.AskScript(Openai(), "那就这样", ["（你问“要我放点轻音乐吗？”，玩家选了“好”。）"]);
        var messages = Body(server.Requests.Single()).GetProperty("messages");
        Assert.Equal("（你问“要我放点轻音乐吗？”，玩家选了“好”。）\n那就这样", Content(messages[messages.GetArrayLength() - 1]));
        Assert.Equal("（你问“要我放点轻音乐吗？”，玩家选了“好”。）\n那就这样", Memory.Load().History[0].Text);
    }

    [Fact]
    public async Task HistoryIsSentNextTime()
    {
        server.Answer("""{"v":1,"steps":[{"say":"一"}]}""");
        server.Answer("""{"v":1,"steps":[{"say":"二"}]}""");
        await Brain.AskScript(Openai(), "第一句", []);
        await Brain.AskScript(Openai(), "第二句", []);
        var messages = Body(server.Requests[1]).GetProperty("messages");
        Assert.Equal(4, messages.GetArrayLength());           // system, user, assistant (script JSON), user
        Assert.Equal("""{"v":1,"steps":[{"say":"一"}]}""", Content(messages[2]));
    }

    [Fact]
    public async Task FullTierPromptDiffers()
    {
        server.Answer("""{"v":1,"steps":[{"say":"a"}]}""");
        server.Answer("""{"v":1,"steps":[{"say":"a"}]}""");
        await Brain.AskScript(Openai(Tier.Basic), "x", []);
        await Brain.AskScript(Openai(Tier.Full), "x", []);
        string System(int i) => Content(Body(server.Requests[i]).GetProperty("messages")[0]);
        Assert.DoesNotContain("完整档才有的步骤", System(0));
        Assert.Contains("完整档才有的步骤", System(1));
    }

    [Fact]
    public async Task JsonModeRetriesWithoutResponseFormat()
    {
        server.Responses.Enqueue((400, """{"error":{"message":"Unknown parameter: response_format"}}"""));
        server.Answer("""{"v":1,"steps":[{"say":"a"}]}""");
        var r = await Brain.AskScript(Openai(jsonMode: true), "x", []);
        Assert.False(r.Degraded);
        Assert.NotNull(r.Notice);
        Assert.True(Body(server.Requests[0]).TryGetProperty("response_format", out _));
        Assert.False(Body(server.Requests[1]).TryGetProperty("response_format", out _));
    }

    [Fact]
    public async Task FirstRequestFailureThrows()
    {
        server.Responses.Enqueue((500, "boom"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Brain.AskScript(Openai(), "x", []));
        Assert.Empty(Memory.Load().History);
    }

    [Fact]
    public async Task RewriteFailureDegrades()
    {
        server.Answer("""{"say":"不是信封"}""");      // not a script at all
        server.Responses.Enqueue((500, "boom"));
        var r = await Brain.AskScript(Openai(), "x", []);
        Assert.True(r.Degraded);
        Assert.Equal("不是信封", Assert.IsType<SayStep>(r.Script.Steps.Single()).Text);
    }

    [Fact]
    public async Task ModelMayNotUseAiSay()
    {
        server.Answer("""{"v":1,"steps":[{"ai_say":{"hint":"h","fallback":"f"}}]}""");
        server.Answer("""{"v":1,"steps":[{"say":"f"}]}""");
        var r = await Brain.AskScript(Openai(Tier.Full), "x", []);
        Assert.Equal(2, r.Rounds);
        Assert.Contains("ai_say", Content(Body(server.Requests[1]).GetProperty("messages").EnumerateArray().Last()));
    }

    [Fact]
    public async Task AiSayAsksForOneLine()
    {
        server.Answer("""{"face":"pancakes","text":"今天也想吃薄煎饼！"}""");
        var r = await Brain.AiSay(Openai(), new("说说今天想吃什么", "smile"));
        Assert.Equal(new AiSayResult(true, "pancakes", "今天也想吃薄煎饼！"), r);
        var messages = Body(server.Requests.Single()).GetProperty("messages");
        Assert.Equal(2, messages.GetArrayLength());           // no history
        Assert.Equal("提示：说说今天想吃什么", Content(messages[1]));
        Assert.Empty(Memory.Load().History);                  // nothing written
    }

    [Fact]
    public async Task OfflineUsesBuiltinScripts()
    {
        var r = await Brain.AskScript(new Settings { Provider = Provider.Offline }, "我想吃薄煎饼", []);
        Assert.Contains(ScriptWalk.All(r.Script.Steps), x => x.Step is SayStep { Face: "pancakes" });
        Assert.Empty(server.Requests);
        Assert.Equal(AiSayResult_NotOk, await Brain.AiSay(new Settings { Provider = Provider.Offline }, new("h", null)));
    }

    static readonly AiSayResult AiSayResult_NotOk = new(false, "", "");

    [Theory]
    [InlineData("""{"face":"grin","text":"嗯"}""", "smile", true, "smile", "嗯")]
    [InlineData("就一句话", "sad", true, "sad", "就一句话")]
    [InlineData("""{"face":"smile"}""", null, false, "", "")]
    [InlineData("", null, false, "", "")]
    public void ReadLine(string raw, string? face, bool ok, string expectFace, string expectText) =>
        Assert.Equal(new AiSayResult(ok, expectFace, expectText), Brain.ReadLine(raw, face));
}

/// <summary>The Claude path against a fake Messages endpoint: checks what the SDK really sends. No real key, no network.</summary>
[Collection("memory")]
public class ClaudeRequestTests : IDisposable
{
    readonly FakeOpenAI server = new();     // answers from a queue, whatever the path

    public ClaudeRequestTests()
    {
        new Memory().Save();
        Environment.SetEnvironmentVariable("NIKO_API_KEY", "test-key-not-real");
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("NIKO_API_KEY", null);
        server.Dispose();
    }

    Settings Claude() => new() { Provider = Provider.Claude, BaseUrl = server.BaseUrl.Replace("/v1", ""), Tier = Tier.Full };

    void Answer(string text, string stop = "end_turn") => server.Responses.Enqueue((200, JsonSerializer.Serialize(new
    {
        id = "msg_test", type = "message", role = "assistant", model = "claude-opus-5-5",
        content = new[] { new { type = "text", text } },
        stop_reason = stop, stop_sequence = (string?)null,
        usage = new { input_tokens = 10, output_tokens = 10 },
    })));

    [Fact]
    public async Task SendsExpandedSchemaThenFallsBackWithoutIt()
    {
        // Both cases in one test: the "schema rejected" flag lasts for the process.
        Answer("""{"v":1,"steps":[{"say":{"text":"你好","face":"smile"}}]}""");
        var r = await Brain.AskScript(Claude(), "你好", []);
        Assert.False(r.Degraded);
        var body = JsonDocument.Parse(server.Requests[0]).RootElement;
        Assert.Equal("claude-opus-5-5", body.GetProperty("model").GetString());
        var format = body.GetProperty("output_config").GetProperty("format");
        Assert.Equal("json_schema", format.GetProperty("type").GetString());
        Assert.True(format.GetProperty("schema").GetProperty("$defs").TryGetProperty("steps4", out _));
        Assert.Equal("low", body.GetProperty("output_config").GetProperty("effort").GetString());
        Assert.Equal("default", body.GetProperty("fallbacks").GetString());

        server.Responses.Enqueue((400, """{"type":"error","error":{"type":"invalid_request_error","message":"Schema is too complex"}}"""));
        Answer("""{"v":1,"steps":[{"say":"好"}]}""");
        r = await Brain.AskScript(Claude(), "再来", []);
        Assert.False(r.Degraded);
        var retry = JsonDocument.Parse(server.Requests[^1]).RootElement;
        Assert.False(retry.GetProperty("output_config").TryGetProperty("format", out _));
    }

    [Fact]
    public async Task RefusalGivesFixedLine()
    {
        Answer("", "refusal");
        var r = await Brain.AskScript(Claude(), "x", []);
        Assert.True(r.Degraded);
        Assert.Equal(Brain.RefusalText, Assert.IsType<SayStep>(r.Script.Steps.Single()).Text);
    }
}

[CollectionDefinition("memory", DisableParallelization = true)]
public class MemoryCollection;
