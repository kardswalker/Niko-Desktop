using System.Diagnostics;
using System.Text.Json;
using Jint;

namespace NikoDesktop.Tests;

public class ExpressionTests
{
    static readonly DateTime When = new(2026, 11, 29, 9, 30, 0);   // a Sunday

    static ExprEnv Env() => new(
        new Dictionary<string, object?> { ["n"] = 3.0, ["name"] = "Niko", ["typed"] = new Tainted<string>("  Hello "), ["list"] = new[] { "a", "b" }, ["pick"] = 1 },
        new Dictionary<string, object?> { ["mood"] = JsonDocument.Parse("\"good\"").RootElement },
        When, "小明");

    [Theory]
    [InlineData("true")]
    [InlineData("1 < 2 && 2 <= 2 && 3 > 2 && 3 >= 3")]
    [InlineData("1 + 2 * 3 - 4 / 2 === 5")]
    [InlineData("7 % 4 == 3")]
    [InlineData("'a' !== 'b' && 1 != 2")]
    [InlineData("!false")]
    [InlineData("-vars.n === -3 && +'3' === 3")]
    [InlineData("vars.n === 3")]
    [InlineData("vars['name'] === 'Niko'")]
    [InlineData("vars.missing ?? true")]
    [InlineData("false || vars.n > 2")]
    [InlineData("vars.n > 2 ? true : false")]
    [InlineData("session.mood === 'good'")]
    [InlineData("now.hour === 9 && now.minute === 30 && now.weekday === 0 && now.date === '2026-11-29'")]
    [InlineData("now.year === 2026 && now.month === 11 && now.day === 29")]
    [InlineData("user.name === '小明'")]
    [InlineData("Math.floor(1.5) === 1 && Math.ceil(1.2) === 2 && Math.round(1.5) === 2")]
    [InlineData("Math.abs(-2) === 2 && Math.min(1, 2) === 1 && Math.max(1, 2) === 2")]
    [InlineData("vars.name.includes('ik') && vars.name.startsWith('N') && vars.name.endsWith('o')")]
    [InlineData("vars.name.toLowerCase() === 'niko' && vars.name.toUpperCase() === 'NIKO'")]
    [InlineData("vars.typed.trim() === 'Hello'")]
    [InlineData("vars.name.slice(0, 2) === 'Ni'")]
    [InlineData("vars.list.includes('b') && vars.list.length === 2 && vars.name.length === 4")]
    [InlineData("vars.pick === 1")]
    [InlineData("typeof vars.n === 'number'")]
    [InlineData("vars.missing === undefined")]
    [InlineData("vars.list[0] === 'a'")]
    public void AllowedAndTrue(string expression)
    {
        Assert.Null(Expressions.Check(expression));
        Assert.True(Expressions.Condition(expression, Env()), expression);
    }

    [Theory]
    [InlineData("vars.n = 1", "赋值")]
    [InlineData("vars.n += 1", "赋值")]
    [InlineData("vars.n++", "自增")]
    [InlineData("--vars.n", "自增")]
    [InlineData("(function () { return 1 })()", "函数")]
    [InlineData("(() => 1)()", "函数")]
    [InlineData("new Date()", "new")]
    [InlineData("this", "this")]
    [InlineData("1, 2", "逗号")]
    [InlineData("`x`", "模板")]
    [InlineData("/a/.test('a')", "test")]
    [InlineData("/a/", "字面量")]
    [InlineData("delete vars.n", "delete")]
    [InlineData("void 0", "void")]
    [InlineData("vars.constructor", "constructor")]
    [InlineData("vars['constructor']", "constructor")]
    [InlineData("vars.__proto__", "__proto__")]
    [InlineData("vars.name.prototype", "prototype")]
    [InlineData("vars[vars.name]", "下标")]
    [InlineData("globalThis", "globalThis")]
    [InlineData("eval('1')", "函数调用")]
    [InlineData("Math.random()", "random")]
    [InlineData("vars.name.split('')", "split")]
    [InlineData("vars.name.constructor('x')", "constructor")]
    [InlineData("'a' in vars", "in")]
    [InlineData("vars instanceof Object", "instanceof")]
    [InlineData("1 | 2", "|")]
    [InlineData("2 ** 3", "**")]
    [InlineData("vars?.n", "可选链")]
    [InlineData("[1, 2]", "ArrayExpression")]
    [InlineData("({ a: 1 })", "ObjectExpression")]
    public void Forbidden(string expression, string mention)
    {
        var d = Expressions.Check(expression);
        Assert.NotNull(d);
        Assert.Equal("expr.forbidden", d!.Code);
        Assert.Contains(mention, d.Message);
        Assert.False(Expressions.Condition(expression, Env()));
    }

    [Theory]
    [InlineData("1 +")]
    [InlineData("a b")]
    [InlineData("1; 2")]
    [InlineData("")]
    public void SyntaxErrors(string expression) => Assert.Equal("expr.syntax", Expressions.Check(expression)?.Code);

    [Fact]
    public void EnvironmentCannotBeChanged()
    {
        // The whitelist already rejects assignment; underneath it the environment is frozen as well.
        Assert.Null(Expressions.Run("vars.n = 5; vars.n", Env()));                // strict mode: TypeError
        Assert.Equal(3, Expressions.Run("try { vars.n = 5 } catch (e) {} vars.n", Env())!.AsNumber());
        Assert.Null(Expressions.Run("vars = 1", Env()));
        Assert.Null(Expressions.Run("Math.floor = null", Env()));
        Assert.Equal(1, Expressions.Run("try { now.extra = 1 } catch (e) {} Object.keys(user).length", Env())!.AsNumber());
    }

    [Fact]
    public void OriginalDataIsUntouched()
    {
        var vars = new Dictionary<string, object?> { ["n"] = 3.0 };
        Expressions.Run("try { vars.n = 9 } catch (e) {}", ExprEnv.Empty() with { Vars = vars });
        Assert.Equal(3.0, vars["n"]);
    }

    [Fact]
    public void TimeoutGivesFalse()
    {
        var watch = Stopwatch.StartNew();
        Assert.Null(Expressions.Run("while (true) {}", Env()));
        Assert.Null(Expressions.Run("var s = 0; for (;;) { s = s + 1 }", Env()));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5));
        Assert.Null(Expressions.Run("function f() { return f() } f()", Env()));
    }

    [Fact]
    public void RuntimeErrorGivesFalse()
    {
        var logged = new List<string>();
        Expressions.Log = logged.Add;
        try
        {
            Assert.False(Expressions.Condition("vars.missing.deeper", Env()));
            Assert.NotEmpty(logged);
        }
        finally { Expressions.Log = null; }
    }

    [Fact]
    public void Truthiness()
    {
        Assert.False(Expressions.Condition("''", Env()));
        Assert.False(Expressions.Condition("0", Env()));
        Assert.False(Expressions.Condition("null", Env()));
        Assert.True(Expressions.Condition("'x'", Env()));
        Assert.True(Expressions.Condition("vars.list", Env()));
    }

    [Fact]
    public void Evaluate()
    {
        Assert.Equal(4.0, Expressions.Evaluate("vars.n + 1", Env()));
        Assert.Equal("Niko!", Expressions.Evaluate("vars.name + '!'", Env()));
        Assert.Equal(true, Expressions.Evaluate("1 < 2", Env()));
        Assert.Null(Expressions.Evaluate("null", Env()));
    }

    [Fact]
    public void ValidatorChecksExpressions()
    {
        var r = ScriptParser.ParseAndValidate("""
            {"v":1,"steps":[
              {"say":"a","when":"vars.x = 1"},
              {"if":"1 +","then":[]},
              {"say":"你好 ${new Date()}"},
              {"choice":[{"label":"${vars.a}"},{"label":"${(()=>1)()}"}]},
              {"say":"坏的 ${vars.a"}
            ]}
            """, Tier.Full, ScriptSource.Model);
        Assert.Contains(r.Diagnostics, d => d.Code == "expr.forbidden" && d.Path == "steps[0].when");
        Assert.Contains(r.Diagnostics, d => d.Code == "expr.syntax" && d.Path == "steps[1].if");
        Assert.Contains(r.Diagnostics, d => d.Code == "expr.forbidden" && d.Path == "steps[2].say.text");
        Assert.Contains(r.Diagnostics, d => d.Code == "expr.forbidden" && d.Path == "steps[3].choice[1].label");
        Assert.DoesNotContain(r.Diagnostics, d => d.Path == "steps[3].choice[0].label");
        Assert.Contains(r.Diagnostics, d => d.Code == "expr.syntax" && d.Path == "steps[4].say.text");
    }
}

public class InterpolationTests
{
    static readonly ExprEnv Env = new(
        new Dictionary<string, object?> { ["n"] = 3.0, ["half"] = 1.5, ["name"] = "Niko", ["typed"] = new Tainted<string>("猫") },
        new Dictionary<string, object?>(), new DateTime(2026, 11, 29, 9, 5, 0), "小明");

    [Theory]
    [InlineData("你好，${user.name}！", "你好，小明！")]
    [InlineData("${vars.n} 和 ${vars.half}", "3 和 1.5")]
    [InlineData("${vars.n + 1}", "4")]
    [InlineData("现在 ${now.hour} 点", "现在 9 点")]
    [InlineData("${vars.missing}|${null}", "|")]
    [InlineData("${true}", "true")]
    [InlineData("${now}", "[对象]")]
    [InlineData("你说了 ${vars.typed}", "你说了 猫")]
    [InlineData("${vars.name === 'Niko' ? '是' : '不是'}", "是")]
    [InlineData("${'}'}", "}")]
    [InlineData("没有插值", "没有插值")]
    public void Renders(string template, string expected) => Assert.Equal(expected, Interpolation.Render(template, Env));

    [Theory]
    [InlineData("价格 $${x}", "价格 ${x}")]
    [InlineData("$$${vars.n}", "$${vars.n}")]
    [InlineData("$${", "${")]
    [InlineData("$ {x}", "$ {x}")]
    public void Escape(string template, string expected) => Assert.Equal(expected, Interpolation.Render(template, Env));

    [Theory]
    [InlineData("a${vars.missing.deep}b", "ab")]
    [InlineData("a${vars.x = 1}b", "ab")]
    [InlineData("a${vars", "a")]
    public void FailureGivesEmptyText(string template, string expected) => Assert.Equal(expected, Interpolation.Render(template, Env));

    [Fact]
    public void SplitMarksExpressions()
    {
        var parts = Interpolation.Split("a${b}c$${d}");
        Assert.Equal([new(false, "a"), new(true, "b"), new(false, "c${d}")], parts);
        Assert.True(Interpolation.Split("x${y").Last().Broken);
    }
}
