using System.Text.Json;

namespace NikoDesktop.Tests;

public class ParserTests
{
    static ParseResult P(string json) => ScriptParser.Parse(json);

    static Script Ok(string json)
    {
        var r = P(json);
        Assert.True(r.Ok, string.Join("\n", r.Diagnostics.Select(d => d.Display)));
        return r.Script!;
    }

    static Step One(string stepJson) => Assert.Single(Ok($$"""{"v":1,"steps":[{{stepJson}}]}""").Steps);

    static IEnumerable<string> Codes(string json) => P(json).Diagnostics.Select(d => d.Code);

    static void Has(string json, string code, string? path = null)
    {
        var r = P(json);
        Assert.Contains(r.Diagnostics, d => d.Code == code && (path is null || d.Path == path));
    }

    static string S(string stepJson) => $$"""{"v":1,"steps":[{{stepJson}}]}""";

    // ---- envelope

    [Fact] public void EmptySteps() => Assert.Empty(Ok("""{"v":1,"steps":[]}""").Steps);

    [Fact]
    public void BareArrayIsAcceptedWithWarning()
    {
        var r = P("""[{"say":"你好"}]""");
        Assert.True(r.Ok);
        Assert.Single(r.Script!.Steps);
        Assert.Contains(r.Diagnostics, d => d.Code == "envelope.bare_array" && d.Severity == Severity.Warn);
    }

    [Fact] public void InvalidJson() => Assert.Equal(["json.invalid"], Codes("{\"v\":1,"));
    [Fact] public void WrongVersion() => Has("""{"v":2,"steps":[]}""", "envelope.version");
    [Fact] public void MissingVersion() => Has("""{"steps":[]}""", "envelope.version");
    [Fact] public void MissingSteps() => Has("""{"v":1}""", "envelope.steps");
    [Fact] public void StepsNotArray() => Has("""{"v":1,"steps":{}}""", "envelope.steps");
    [Fact] public void UsesIsAccepted() => Assert.Equal(["a"], Ok("""{"v":1,"uses":["a"],"steps":[]}""").Uses);
    [Fact] public void TooLarge() => Has("{\"v\":1,\"steps\":[{\"say\":\"" + new string('a', 33 * 1024) + "\"}]}", "limit.size");
    [Fact] public void TrailingCommaTolerated() => Ok("""{"v":1,"steps":[{"say":"嗨"},],}""");

    // ---- general step rules

    [Fact] public void NotObject() => Has(S("\"say\""), "step.not_object", "steps[0]");
    [Fact] public void NoStepName() => Has(S("""{"when":"true"}"""), "step.ambiguous", "steps[0]");
    [Fact] public void EmptyObject() => Has(S("{}"), "step.ambiguous", "steps[0]");
    [Fact] public void TwoStepNames() => Has(S("""{"say":"a","face":"smile"}"""), "step.ambiguous", "steps[0]");
    [Fact] public void UnknownStep() => Has(S("""{"jump":true}"""), "step.unknown", "steps[0]");

    [Fact]
    public void UnknownFieldWarns()
    {
        var r = P(S("""{"say":"a","volume":3}"""));
        Assert.True(r.Ok);
        Assert.Contains(r.Diagnostics, d => d.Code == "step.unknown_field" && d.Path == "steps[0].volume" && d.Severity == Severity.Warn);
    }

    [Fact] public void AuxKeyOfOtherStepWarns() => Has(S("""{"say":"a","then":[]}"""), "step.unknown_field", "steps[0].then");

    [Fact]
    public void WhenAndInto()
    {
        var s = One("""{"ask":"名字？","when":"true","into":"name"}""");
        Assert.Equal("true", s.When);
        Assert.Equal("name", s.Into);
    }

    [Fact] public void BadInto() => Has(S("""{"ask":"x","into":"a-b"}"""), "arg.name", "steps[0].into");
    [Fact] public void BadWhenType() => Has(S("""{"say":"x","when":3}"""), "arg.type", "steps[0].when");

    // ---- each step

    [Fact]
    public void SayShortAndFull()
    {
        var a = Assert.IsType<SayStep>(One("""{"say":"你好"}"""));
        Assert.Equal(("你好", (string?)null), (a.Text, a.Face));
        var b = Assert.IsType<SayStep>(One("""{"say":{"text":"你好","face":"smile"}}"""));
        Assert.Equal(("你好", "smile"), (b.Text, b.Face));
    }

    [Fact] public void SayTooLong() => Has(S($$"""{"say":"{{new string('字', 301)}}"}"""), "arg.range", "steps[0].say");
    [Fact] public void SayEmpty() => Has(S("""{"say":""}"""), "arg.range");
    [Fact] public void SayMissingText() => Has(S("""{"say":{"face":"smile"}}"""), "arg.missing", "steps[0].say.text");
    [Fact] public void SayWrongType() => Has(S("""{"say":3}"""), "arg.type", "steps[0].say");
    [Fact] public void SayUnknownFace() => Has(S("""{"say":{"text":"a","face":"grin"}}"""), "face.unknown", "steps[0].say.face");
    [Fact] public void SayCountsCharactersNotUtf16() => Ok(S($$"""{"say":"{{string.Concat(Enumerable.Repeat("😀", 300))}}"}"""));

    [Fact] public void FaceStep() => Assert.Equal("wtf", Assert.IsType<FaceStep>(One("""{"face":"wtf"}""")).Face);
    [Fact] public void FaceAlias() => Assert.Equal("cat", Assert.IsType<FaceStep>(One("""{"face":"83c"}""")).Face);

    [Fact]
    public void FaceUnknownIsWarning()
    {
        var r = P(S("""{"face":"grin"}"""));
        Assert.True(r.Ok);
        Assert.Contains(r.Diagnostics, d => d.Code == "face.unknown");
    }

    [Fact]
    public void MoveNamedAndRatio()
    {
        Assert.Equal(new NamedTarget("left_edge"), Assert.IsType<MoveStep>(One("""{"move":"left_edge"}""")).Target);
        Assert.Equal(new RatioTarget(0.5, 1), Assert.IsType<MoveStep>(One("""{"move":{"x":0.5,"y":1}}""")).Target);
    }

    [Fact] public void MoveUnknownTarget() => Has(S("""{"move":"up"}"""), "arg.range", "steps[0].move");
    [Fact] public void MoveRatioRange() => Has(S("""{"move":{"x":1.5,"y":1}}"""), "arg.range", "steps[0].move.x");
    [Fact] public void MoveRatioMissing() => Has(S("""{"move":{"x":0.5}}"""), "arg.missing", "steps[0].move.y");

    [Fact] public void Turn() => Assert.Equal(Direction.Up, Assert.IsType<TurnStep>(One("""{"turn":"up"}""")).Direction);
    [Fact] public void TurnBad() => Has(S("""{"turn":"north"}"""), "arg.range");

    [Fact] public void Emote() => Assert.Equal("hop_twice", Assert.IsType<EmoteStep>(One("""{"emote":"hop_twice"}""")).Emote);
    [Fact] public void EmoteBad() => Has(S("""{"emote":"dance"}"""), "arg.range");

    [Fact] public void Sound() => Assert.Equal("cat_1", Assert.IsType<SoundStep>(One("""{"sound":"cat_1"}""")).Sound);
    [Fact] public void SoundBadName() => Has(S("""{"sound":"../x.wav"}"""), "arg.name", "steps[0].sound");

    [Fact] public void Wait() => Assert.Equal(1.5, Assert.IsType<WaitStep>(One("""{"wait":1.5}""")).Seconds);
    [Fact] public void WaitRange() => Has(S("""{"wait":31}"""), "arg.range");
    [Fact] public void WaitType() => Has(S("""{"wait":"1"}"""), "arg.type");

    [Fact]
    public void WaitFor()
    {
        var w = Assert.IsType<WaitForStep>(One("""{"wait_for":"click"}"""));
        Assert.Equal(("click", 20.0), (w.Event, w.Timeout));
        Assert.Equal(5, Assert.IsType<WaitForStep>(One("""{"wait_for":"click","timeout":5}""")).Timeout);
    }

    [Fact] public void WaitForBadEvent() => Has(S("""{"wait_for":"key"}"""), "arg.range");
    [Fact] public void WaitForBadTimeout() => Has(S("""{"wait_for":"click","timeout":121}"""), "arg.range", "steps[0].timeout");

    [Fact]
    public void Choice()
    {
        var c = Assert.IsType<ChoiceStep>(One("""{"choice":[{"label":"好","do":[{"say":"耶"}]},{"label":"不了"}],"timeout":30,"on_timeout":[{"say":"嗯？"}]}"""));
        Assert.Equal(2, c.Options.Count);
        Assert.Equal("steps[0].choice[0].do[0]", c.Options[0].Do[0].Path);
        Assert.Empty(c.Options[1].Do);
        Assert.Equal(30, c.Timeout);
        Assert.Equal("steps[0].on_timeout[0]", c.OnTimeout![0].Path);
        Assert.Equal(60, Assert.IsType<ChoiceStep>(One("""{"choice":[{"label":"a"},{"label":"b"}]}""")).Timeout);
    }

    [Fact]
    public void ChoiceCount()
    {
        var r = P(S("""{"choice":[{"label":"a"}]}"""));
        var d = Assert.Single(r.Diagnostics, d => d.Code == "arg.range");
        Assert.Equal("steps[0].choice: 选项数量必须在 2 到 4 之间，现在是 1。", d.ToString());
        Has(S("""{"choice":[{"label":"a"},{"label":"b"},{"label":"c"},{"label":"d"},{"label":"e"}]}"""), "arg.range");
    }

    [Fact] public void ChoiceLabelLength() => Has(S($$"""{"choice":[{"label":"{{new string('a', 21)}}"},{"label":"b"}]}"""), "arg.range", "steps[0].choice[0].label");
    [Fact] public void ChoiceTimeoutRange() => Has(S("""{"choice":[{"label":"a"},{"label":"b"}],"timeout":4}"""), "arg.range", "steps[0].timeout");
    [Fact] public void ChoiceNotArray() => Has(S("""{"choice":"a"}"""), "arg.type");

    [Fact]
    public void ChoiceErrorsInsideOptionsAreReported()
    {
        // One error does not stop the rest from being checked.
        var r = P(S("""{"choice":[{"label":"a","do":[{"jump":1}]},{"label":"b","do":[{"wait":99}]}]}"""));
        Assert.Contains(r.Diagnostics, d => d.Code == "step.unknown" && d.Path == "steps[0].choice[0].do[0]");
        Assert.Contains(r.Diagnostics, d => d.Code == "arg.range" && d.Path == "steps[0].choice[1].do[0].wait");
    }

    [Fact] public void Ask() => Assert.Equal("你想听什么？", Assert.IsType<AskStep>(One("""{"ask":"你想听什么？"}""")).Prompt);
    [Fact] public void AskTooLong() => Has(S($$"""{"ask":"{{new string('a', 101)}}"}"""), "arg.range");

    [Fact]
    public void If()
    {
        var i = Assert.IsType<IfStep>(One("""{"if":"now.hour < 12","then":[{"say":"早"}],"else":[{"say":"晚"}]}"""));
        Assert.Equal("now.hour < 12", i.Condition);
        Assert.Equal("steps[0].then[0]", i.Then[0].Path);
        Assert.Equal("steps[0].else[0]", i.Else![0].Path);
        Assert.Null(Assert.IsType<IfStep>(One("""{"if":"true","then":[]}""")).Else);
    }

    [Fact] public void IfMissingThen() => Has(S("""{"if":"true"}"""), "arg.missing", "steps[0].then");

    [Fact]
    public void Repeat()
    {
        var r = Assert.IsType<RepeatStep>(One("""{"repeat":3,"do":[{"emote":"hop"}]}"""));
        Assert.Equal(3, r.Count);
        Assert.Equal("steps[0].do[0]", r.Do[0].Path);
    }

    [Fact] public void RepeatRange() => Has(S("""{"repeat":11,"do":[]}"""), "arg.range");
    [Fact] public void RepeatInteger() => Has(S("""{"repeat":1.5,"do":[]}"""), "arg.type");
    [Fact] public void RepeatMissingDo() => Has(S("""{"repeat":2}"""), "arg.missing");

    [Fact] public void Stop() => Assert.IsType<StopStep>(One("""{"stop":true}"""));
    [Fact] public void StopFalse() => Has(S("""{"stop":false}"""), "arg.type");
    [Fact] public void CloseDialog() => Assert.IsType<CloseDialogStep>(One("""{"close_dialog":true}"""));

    [Fact] public void Remember() => Assert.Equal("玩家喜欢猫", Assert.IsType<RememberStep>(One("""{"remember":"玩家喜欢猫"}""")).Text);
    [Fact] public void RememberTooLong() => Has(S($$"""{"remember":"{{new string('a', 101)}}"}"""), "arg.range");

    [Fact]
    public void SetSession()
    {
        var s = Assert.IsType<SetSessionStep>(One("""{"set_session":{"key":"mood","value":"good"}}"""));
        Assert.Equal("mood", s.Key);
        Assert.Equal("good", s.Value.GetString());
        Assert.Equal(JsonValueKind.Number, Assert.IsType<SetSessionStep>(One("""{"set_session":{"key":"n","value":3}}""")).Value.ValueKind);
        Assert.Equal(JsonValueKind.True, Assert.IsType<SetSessionStep>(One("""{"set_session":{"key":"b","value":true}}""")).Value.ValueKind);
    }

    [Fact] public void SetSessionBadKey() => Has(S("""{"set_session":{"key":"a b","value":1}}"""), "arg.name", "steps[0].set_session.key");
    [Fact] public void SetSessionBadValue() => Has(S("""{"set_session":{"key":"a","value":[1]}}"""), "arg.type", "steps[0].set_session.value");
    [Fact] public void SetSessionLongValue() => Has(S("{\"set_session\":{\"key\":\"a\",\"value\":\"" + new string('a', 201) + "\"}}"), "arg.range");

    [Fact]
    public void AiSay()
    {
        var a = Assert.IsType<AiSayStep>(One("""{"ai_say":{"hint":"打个招呼","fallback":"你好","face":"smile"}}"""));
        Assert.Equal(("打个招呼", "你好", (string?)"smile"), (a.Hint, a.Fallback, a.Face));
    }

    [Fact] public void AiSayNeedsFallback() => Has(S("""{"ai_say":{"hint":"x"}}"""), "arg.missing", "steps[0].ai_say.fallback");

    [Fact]
    public void PathsAreNested()
    {
        var s = Ok("""
        {"v":1,"steps":[
          {"say":"a"},
          {"if":"true","then":[{"repeat":2,"do":[{"choice":[{"label":"x","do":[{"say":"deep"}]},{"label":"y"}]}]}]}
        ]}
        """);
        var deep = ScriptWalk.All(s.Steps).Single(x => x.Step is SayStep { Text: "deep" });
        Assert.Equal("steps[1].then[0].do[0].choice[0].do[0]", deep.Step.Path);
        Assert.Equal(4, deep.Depth);
    }

    [Fact]
    public void AllErrorsAreReportedAtOnce()
    {
        var r = P(S("""{"wait":99},{"turn":"x"},{"emote":"x"}"""));
        Assert.Equal(3, r.Errors.Count());
    }
}
