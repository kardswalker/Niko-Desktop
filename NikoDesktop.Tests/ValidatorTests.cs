namespace NikoDesktop.Tests;

public class ValidatorTests
{
    static ParseResult V(string steps, Tier tier = Tier.Full, ScriptSource source = ScriptSource.Model) =>
        ScriptParser.ParseAndValidate($$"""{"v":1,"steps":[{{steps}}]}""", tier, source);

    static void Has(ParseResult r, string code, string? path = null) =>
        Assert.Contains(r.Diagnostics, d => d.Code == code && (path is null || d.Path == path));

    static void Clean(ParseResult r) => Assert.True(r.Ok, string.Join("\n", r.Diagnostics.Select(d => d.Display)));

    [Fact]
    public void StepLimit()
    {
        Clean(V(string.Join(",", Enumerable.Repeat("""{"wait":0}""", 64))));
        Has(V(string.Join(",", Enumerable.Repeat("""{"wait":0}""", 65))), "limit.steps");
    }

    [Fact]
    public void StepLimitCountsNested()
    {
        var inner = string.Join(",", Enumerable.Repeat("""{"wait":0}""", 63));
        Has(V($$"""{"repeat":2,"do":[{{inner}}]},{"wait":0}"""), "limit.steps");
    }

    [Fact]
    public void DepthLimit()
    {
        Clean(V("""{"if":"true","then":[{"if":"true","then":[{"if":"true","then":[{"say":"4"}]}]}]}"""));
        Has(V("""{"if":"true","then":[{"if":"true","then":[{"if":"true","then":[{"if":"true","then":[{"say":"5"}]}]}]}]}"""),
            "limit.depth", "steps[0].then[0].then[0].then[0].then[0]");
    }

    [Fact]
    public void BasicTierRejectsExpressions()
    {
        Has(V("""{"say":"a","when":"true"}""", Tier.Basic), "tier.expression", "steps[0].when");
        Has(V("""{"if":"true","then":[]}""", Tier.Basic), "tier.expression", "steps[0]");
        Has(V("""{"say":"你好 ${user.name}"}""", Tier.Basic), "tier.expression", "steps[0].say.text");
        Has(V("""{"choice":[{"label":"${1}"},{"label":"b"}]}""", Tier.Basic), "tier.expression", "steps[0].choice[0].label");
    }

    [Fact]
    public void BasicTierAllowsEscapedDollar() => Clean(V("""{"say":"价格 $${x}"}""", Tier.Basic));

    [Theory]
    [InlineData("""{"ask":"?"}""")]
    [InlineData("""{"wait_for":"click"}""")]
    [InlineData("""{"repeat":2,"do":[]}""")]
    [InlineData("""{"set_session":{"key":"a","value":1}}""")]
    public void BasicTierRejectsFullSteps(string step)
    {
        Has(V(step, Tier.Basic), "tier.step", "steps[0]");
        Clean(V(step, Tier.Full));
    }

    [Fact]
    public void BasicTierAllowsBasicSteps() => Clean(V("""
        {"say":"a"},{"face":"smile"},{"move":"left"},{"turn":"down"},{"emote":"hop"},{"sound":"ding"},{"wait":1},
        {"choice":[{"label":"a","do":[{"say":"x"}]},{"label":"b"}]},{"remember":"x"},{"close_dialog":true}
        """, Tier.Basic));

    [Fact]
    public void ModelMayNotUseAiSay()
    {
        const string step = """{"ai_say":{"hint":"h","fallback":"f"}}""";
        Has(V(step), "source.ai_say", "steps[0]");
        Clean(V(step, Tier.Full, ScriptSource.Builtin));
        Clean(V(step, Tier.Full, ScriptSource.Debug));
    }

    [Fact]
    public void BuiltinIsCheckedAsFullTier() => Clean(V("""{"ask":"?"}""", Tier.Basic, ScriptSource.Builtin));

    [Fact]
    public void UnreachableAfterStop()
    {
        var r = V("""{"stop":true},{"say":"never"}""");
        Assert.True(r.Ok);
        Has(r, "step.unreachable", "steps[1]");
        Has(V("""{"close_dialog":true},{"say":"never"}"""), "step.unreachable", "steps[1]");
        Has(V("""{"if":"true","then":[{"stop":true},{"say":"x"}]}"""), "step.unreachable", "steps[0].then[1]");
    }

    [Fact]
    public void ConditionalStopIsNotUnreachable() =>
        Assert.DoesNotContain(V("""{"stop":true,"when":"vars.x"},{"say":"maybe"}""").Diagnostics, d => d.Code == "step.unreachable");

    [Fact]
    public void IntoOnStepWithoutValue()
    {
        var r = V("""{"say":"a","into":"x"}""");
        Assert.True(r.Ok);
        Has(r, "into.useless", "steps[0].into");
        Assert.DoesNotContain(V("""{"ask":"a","into":"x"}""").Diagnostics, d => d.Code == "into.useless");
    }
}
