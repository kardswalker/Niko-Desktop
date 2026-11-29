using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NikoDesktop.Tests;

public class InlineMarkupTests
{
    [Fact]
    public void SeveralPieces()
    {
        var p = InlineMarkup.Parse("【开心】你好呀！【难过】可是我想家了...");
        Assert.Equal([("smile", "你好呀！"), ("sad", "可是我想家了...")], p);
    }

    [Theory]
    [InlineData("高兴", "smile")]
    [InlineData("伤心", "sad")]
    [InlineData("哭", "cry")]
    [InlineData("生气", "upset")]
    [InlineData("吃惊", "surprised")]
    [InlineData("震惊", "shock")]
    [InlineData("害怕", "distressed")]
    [InlineData("打哈欠", "yawn")]
    [InlineData("不解", "what")]
    [InlineData("愣住", "huh")]
    [InlineData("害羞", "eyeclosed")]
    [InlineData("激动", "pancakes")]
    [InlineData("调皮", "cat")]
    [InlineData("无语", "wtf")]
    [InlineData("喵", "meow")]
    [InlineData("smile", "smile")]
    [InlineData("Pancakes", "pancakes")]
    [InlineData("有点难过", "sad")]
    public void Synonyms(string word, string face) => Assert.Equal(face, Assert.Single(InlineMarkup.Parse($"【{word}】嗯。")).Face);

    [Fact] public void UnknownWordIsNormal() => Assert.Equal("normal", Assert.Single(InlineMarkup.Parse("【莫名其妙】嗯。")).Face);
    [Fact] public void NoMarkupGivesNothing() => Assert.Empty(InlineMarkup.Parse("只是普通的一句话。"));
    [Fact] public void EmptyPiecesSkipped() => Assert.Single(InlineMarkup.Parse("【开心】   【难过】唔"));
    [Fact] public void AtMostFour() => Assert.Equal(4, InlineMarkup.Parse(string.Concat(Enumerable.Repeat("【开心】a", 6))).Count);
    [Fact] public void LongPieceTruncated() => Assert.Equal(300, ScriptParser.Length(InlineMarkup.Parse("【开心】" + new string('字', 400))[0].Text));
}

public class FallbackTests
{
    static IEnumerable<SayStep> Says(Script s) => s.Steps.OfType<SayStep>();

    [Fact]
    public void OldFormat()
    {
        var s = Fallback.Degrade("""{"face": "pancakes", "text": "薄煎饼！", "remember": "玩家喜欢薄煎饼"}""");
        var say = Assert.IsType<SayStep>(s.Steps[0]);
        Assert.Equal(("薄煎饼！", "pancakes"), (say.Text, say.Face));
        Assert.Equal("玩家喜欢薄煎饼", Assert.IsType<RememberStep>(s.Steps[1]).Text);
    }

    [Fact]
    public void OldFormatInCodeFence()
    {
        var s = Fallback.Degrade("```json\n{\"face\": \"grin\", \"text\": \"嗯\"}\n```");
        Assert.Equal(("嗯", "normal"), (Says(s).Single().Text, Says(s).Single().Face));
    }

    [Fact]
    public void PlainText()
    {
        var say = Says(Fallback.Degrade("  嗯，我在听。  ")).Single();
        Assert.Equal(("嗯，我在听。", "normal"), (say.Text, say.Face));
    }

    [Fact]
    public void MarkupComesFirst() => Assert.Equal("smile", Says(Fallback.Degrade("【开心】你好！")).Single().Face);

    [Fact]
    public void BrokenScriptKeepsItsLines()
    {
        var s = Fallback.Degrade("""{"v":1,"steps":[{"say":"第一句"},{"say":{"text":"第二句","face":"sad"}},{"jump":true}""");
        Assert.Equal(["第一句", "第二句"], Says(s).Select(x => x.Text));
    }

    [Fact]
    public void JsonFragmentsRemoved()
    {
        var say = Says(Fallback.Degrade("""{"mood": 我觉得还不错 }""")).Single();
        Assert.Equal("我觉得还不错", say.Text);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("{}")]
    [InlineData("{\"v\":1,\"steps\":[]")]
    public void NothingUsableGivesFixedLine(string raw)
    {
        var say = Says(Fallback.Degrade(raw)).Single();
        Assert.Equal((Fallback.FixedText, Fallback.FixedFace), (say.Text, say.Face));
    }

    [Fact]
    public void DegradedScriptsAreValid()
    {
        foreach (var raw in new[] { "", "hi", "【开心】a【哭】b", """{"face":"smile","text":"x","remember":"y"}""", new string('长', 900) })
        {
            var r = ScriptParser.ParseAndValidate(ScriptJson.Write(Fallback.Degrade(raw)), Tier.Basic, ScriptSource.Model);
            Assert.True(r.Ok, raw + "\n" + string.Join("\n", r.Diagnostics.Select(d => d.Display)));
        }
    }

    [Theory]
    [InlineData("```json\n{\"v\":1}\n```", "{\"v\":1}")]
    [InlineData("好的，这是脚本：{\"v\":1,\"steps\":[]} 希望你喜欢", "{\"v\":1,\"steps\":[]}")]
    [InlineData("[{\"say\":\"a\"}]", "[{\"say\":\"a\"}]")]
    [InlineData("没有 JSON", "没有 JSON")]
    public void ExtractJson(string raw, string expected) => Assert.Equal(expected, Fallback.ExtractJson(raw));
}

public class PersonaTests
{
    const string Persona = "# 人设\n\n## 性格\n- 好奇\n\n## 回复格式\n只输出一个 JSON 对象：\n{\"face\": \"...\"}\n\n## 规则\n- 适合孩子\n";

    [Fact]
    public void ReplyFormatSectionRemoved() =>
        Assert.Equal("# 人设\n\n## 性格\n- 好奇\n\n## 规则\n- 适合孩子\n", Brain.StripReplyFormat(Persona));

    [Fact]
    public void LastSectionRemovedToEnd() =>
        Assert.Equal("# 人设\n\n## 性格\n- 好奇\n\n", Brain.StripReplyFormat("# 人设\n\n## 性格\n- 好奇\n\n## 回复格式\n只输出 JSON\nface 只能是：normal"));

    [Fact]
    public void WindowsLineEndings() =>
        Assert.DoesNotContain("回复格式", Brain.StripReplyFormat(Persona.Replace("\n", "\r\n")));

    [Fact]
    public void NoSectionNoChange() => Assert.Equal("# a\n## b\nc\n", Brain.StripReplyFormat("# a\n## b\nc\n"));

    const string OldTone = "## 性格\n- 好奇\n\n## 语气示范（只学语气，不要照抄）\n玩家：你在干嘛？\n{\"face\": \"normal\", \"text\": \"我在看小方块。\", \"remember\": \"\"}\n"
        + "玩家：我考试没考好。\n{\"face\": \"eyeclosed\", \"text\": \"噢... 那一定不好受。\", \"remember\": \"玩家考试没考好\"}\n"
        + "玩家：坏的\n{\"face\": \"smile\", \"text\": 没引号}\n玩家：未知表情\n{\"face\": \"grin\", \"text\": \"嘿\"}\n\n## 规则\n- 适合孩子\n{\"face\": \"smile\", \"text\": \"别处的不动\"}\n";

    [Fact]
    public void OldToneExamplesRewritten() => Assert.Equal(
        "## 性格\n- 好奇\n\n## 语气示范（只学语气，不要照抄）\n玩家：你在干嘛？\nNiko（normal）：我在看小方块。\n"
        + "玩家：我考试没考好。\nNiko（eyeclosed）：噢... 那一定不好受。\n玩家：坏的\n玩家：未知表情\nNiko（normal）：嘿\n\n## 规则\n- 适合孩子\n{\"face\": \"smile\", \"text\": \"别处的不动\"}\n",
        Brain.RewriteOldExamples(OldTone));

    [Fact]
    public void OldPersonaFromMainIsFullyConverted()
    {
        var old = OldTone + "\n## 回复格式\n只输出一个 JSON 对象：\n{\"face\": \"表情名\", \"text\": \"Niko 说的话\", \"remember\": \"\"}\n";
        var prepared = Brain.PreparePersona(old.Replace("\n", "\r\n"));
        Assert.DoesNotContain("remember", prepared);
        Assert.DoesNotContain("## 回复格式", prepared);
        Assert.Contains("Niko（eyeclosed）：噢... 那一定不好受。", prepared);
    }

    [Fact]
    public void ShippedPersonaUnchanged()
    {
        var dir = new System.IO.DirectoryInfo(AppContext.BaseDirectory);
        while (!System.IO.File.Exists(System.IO.Path.Combine(dir!.FullName, "NikoDesktop.csproj"))) dir = dir.Parent;
        var shipped = System.IO.File.ReadAllText(System.IO.Path.Combine(dir.FullName, "persona.md")).Replace("\r\n", "\n");
        Assert.Contains("## 语气示范", shipped);
        Assert.Equal(shipped, Brain.PreparePersona(shipped));
    }

    [Fact]
    public void PersonaWithoutToneSectionUnchanged() =>
        Assert.Equal("# a\n## 性格\n{\"face\": \"smile\", \"text\": \"x\"}\n", Brain.RewriteOldExamples("# a\n## 性格\n{\"face\": \"smile\", \"text\": \"x\"}\n"));

    [Fact]
    public void OtherSectionsUntouched() => Assert.Contains("## 回复格式的历史", Brain.StripReplyFormat("## 回复格式的历史\nx\n") + "## 回复格式的历史");
}

public class ScriptJsonTests
{
    [Fact]
    public void RoundTrip()
    {
        const string json = """
            {"v":1,"steps":[
              {"say":"a"},{"say":{"text":"b","face":"smile"},"when":"true"},{"face":"cat"},{"move":"left","into":"m"},{"move":{"x":0.5,"y":1}},
              {"turn":"up"},{"emote":"nod"},{"sound":"ding"},{"wait":1.5},{"wait_for":"click","timeout":5,"into":"c"},
              {"choice":[{"label":"x","do":[{"say":"1"}]},{"label":"y","do":[]}],"timeout":30,"on_timeout":[{"say":"t"}],"into":"pick"},
              {"ask":"?","into":"a"},{"if":"vars.a","then":[{"stop":true}],"else":[{"remember":"r"}]},{"repeat":2,"do":[{"emote":"hop"}]},
              {"set_session":{"key":"k","value":3}},{"ai_say":{"hint":"h","fallback":"f","face":"sad"}},
              {"compute":"return \"x\\n\" + 1;","into":"cx"},{"close_dialog":true}
            ]}
            """;
        var first = ScriptParser.Parse(json);
        Assert.True(first.Ok);
        var written = ScriptJson.Write(first.Script!);
        var second = ScriptParser.Parse(written);
        Assert.True(second.Ok, written);
        Assert.Equal(written, ScriptJson.Write(second.Script!));
        Assert.Equal(ScriptWalk.All(first.Script!.Steps).Count(), ScriptWalk.All(second.Script!.Steps).Count());
        Assert.Equal("return \"x\\n\" + 1;", second.Script!.Steps.OfType<ComputeStep>().Single().Code);
        Assert.Contains("薄", ScriptJson.Write(Script.Of(ScriptJson.Say(0, "薄煎饼", null))));   // no \u escapes
    }
}

public class PromptAndSchemaTests
{
    [Theory]
    [InlineData(Tier.Basic)]
    [InlineData(Tier.Full)]
    public void PromptExamplesAreValid(Tier tier)
    {
        var prompt = ScriptPrompt.Build(tier);
        var examples = prompt.Split('\n').Where(l => l.StartsWith("{\"v\": 1, \"steps\": [{")).ToList();
        Assert.Equal(tier == Tier.Full ? 5 : 3, examples.Count);
        foreach (var e in examples)
        {
            var r = ScriptParser.ParseAndValidate(e, tier, ScriptSource.Model);
            Assert.True(r.Ok, e + "\n" + string.Join("\n", r.Diagnostics.Select(d => d.Display)));
        }
    }

    [Fact]
    public void PromptsDifferByTier()
    {
        var basic = ScriptPrompt.Build(Tier.Basic);
        var full = ScriptPrompt.Build(Tier.Full);
        Assert.DoesNotContain("\"if\"", basic);
        Assert.DoesNotContain("ask", basic);
        Assert.Contains("\"if\"", full);
        Assert.Contains("${", full);
        foreach (var f in Faces.Names) Assert.Contains(f, basic);
    }

    static IEnumerable<JsonNode> Nodes(JsonNode? n)
    {
        if (n is null) yield break;
        yield return n;
        if (n is JsonObject o) foreach (var (_, v) in o) foreach (var x in Nodes(v)) yield return x;
        if (n is JsonArray a) foreach (var v in a) foreach (var x in Nodes(v)) yield return x;
    }

    [Theory]
    [InlineData(Tier.Basic)]
    [InlineData(Tier.Full)]
    public void SchemaFollowsStructuredOutputLimits(Tier tier)
    {
        var schema = SchemaBuilder.Build(tier);
        var all = Nodes(schema).ToList();
        // Every object type closes its properties.
        foreach (var o in all.OfType<JsonObject>().Where(o => o["type"]?.GetValue<string>() == "object"))
            Assert.False(o["additionalProperties"]!.GetValue<bool>());
        // Unsupported keywords are absent.
        foreach (var o in all.OfType<JsonObject>())
            foreach (var k in new[] { "minLength", "maxLength", "minimum", "maximum", "minItems", "maxItems", "oneOf" })
                Assert.False(o.ContainsKey(k), k);
        // No recursion: steps<n> only refers to steps<n+1> and the shared face enum.
        var defs = schema["$defs"]!.AsObject();
        for (var level = 1; level <= 4; level++)
        {
            var refs = Nodes(defs[$"steps{level}"]).OfType<JsonObject>().Select(o => o["$ref"]?.GetValue<string>()).Where(r => r is not null).Distinct().ToList();
            Assert.All(refs, r => Assert.True(r == "#/$defs/face" || r == $"#/$defs/steps{level + 1}", $"steps{level} -> {r}"));
        }
        Assert.DoesNotContain("ai_say", schema.ToJsonString());
        Assert.Equal(tier == Tier.Full, schema.ToJsonString().Contains("\"when\""));
    }

    [Fact]
    public void Full_tier_prompt_and_schema_have_compute_and_basic_has_not()
    {
        var basic = ScriptPrompt.Build(Tier.Basic);
        var full = ScriptPrompt.Build(Tier.Full);
        Assert.DoesNotContain("compute", basic);
        Assert.DoesNotContain("fs.", basic);
        Assert.Contains("### compute：在你的小空间里计算", full);
        foreach (var f in new[] { "fs.read(", "fs.readJson(", "fs.write(", "fs.writeJson(", "fs.append(", "fs.exists(", "fs.list(", "fs.remove(", "fs.move(", "fs.usage(" })
            Assert.Contains(f, full);
        Assert.Contains("memory/ 和 scripts/ 只能读", full);
        Assert.Contains("return { steps: [", full);
        Assert.Contains("一律不执行", full);
        Assert.Contains("大多数回复不需要 compute", full);

        Assert.DoesNotContain("\"compute\"", SchemaBuilder.Build(Tier.Basic).ToJsonString());
        var defs = SchemaBuilder.Build(Tier.Full)["$defs"]!.AsObject();
        for (var level = 1; level <= 4; level++)
        {
            var compute = defs[$"steps{level}"]!["items"]!["anyOf"]!.AsArray()
                .Single(v => v!["properties"]!.AsObject().ContainsKey("compute"))!;
            Assert.Equal("string", compute["properties"]!["compute"]!["type"]!.GetValue<string>());
            Assert.Equal(["compute"], compute["required"]!.AsArray().Select(x => x!.GetValue<string>()));
            Assert.True(compute["properties"]!.AsObject().ContainsKey("when"));
            Assert.True(compute["properties"]!.AsObject().ContainsKey("into"));
        }
    }

    [Fact]
    public async Task Compute_examples_in_the_prompt_work()
    {
        using var box = new TestBox();
        var examples = ScriptPrompt.ComputeExamples.Split((char)10).Where(l => l.StartsWith("{\"v\"")).ToList();
        Assert.Equal(2, examples.Count);
        var lines = new List<string>();
        foreach (var e in examples)
        {
            var parsed = ScriptParser.ParseAndValidate(e, Tier.Full, ScriptSource.Model);
            Assert.True(parsed.Ok);
            var rig = new Rig();
            rig.Director.Sandbox = () => box.Sandbox;
            var r = await rig.Director.RunAsync(parsed.Script!, ScriptSource.Model, rig.Session, CancellationToken.None);
            Assert.Empty(r.Notes);
            lines.AddRange(rig.Lines);
        }
        Assert.Equal("say speak 还有 105 天！ (last)", lines[0]);         // the rig's clock is 2026-11-29
        Assert.StartsWith("say cat ", lines[1]);
        Assert.Contains("\"told\"", box.Sandbox.Fs.Read("files/jokes.json"));
    }

    [Fact]
    public void DeepestLevelHasNoBlocks()
    {
        var deepest = SchemaBuilder.Build(Tier.Full)["$defs"]!["steps4"]!.ToJsonString();
        foreach (var name in new[] { "\"choice\"", "\"if\"", "\"repeat\"" }) Assert.DoesNotContain(name, deepest);
        Assert.Contains("\"choice\"", SchemaBuilder.Build(Tier.Full)["$defs"]!["steps3"]!.ToJsonString());
    }
}
