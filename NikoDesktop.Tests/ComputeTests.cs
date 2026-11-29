using System.IO;
using System.Text.Json.Nodes;

namespace NikoDesktop.Tests;

/// <summary>A sandbox on a temporary folder, for running compute code.</summary>
public sealed class TestBox : IDisposable
{
    public TempSandbox Temp { get; } = new();
    public Sandbox Sandbox { get; }
    public static readonly DateTime Now = new(2026, 3, 1, 10, 30, 0);

    public TestBox(SandboxQuota? quota = null) => Sandbox = new Sandbox(Temp.Root, quota);

    public static ExprEnv Env(Dictionary<string, object?>? vars = null, Dictionary<string, object?>? session = null, string user = "Kim") =>
        new(vars ?? [], session ?? [], Now, user);

    public ComputeResult Run(string code, ExprEnv? env = null, CancellationToken ct = default) =>
        SandboxEngine.RunAsync(Sandbox, code, env ?? Env(), ct).GetAwaiter().GetResult();

    /// <summary>Runs and expects ok; returns the value as JSON text.</summary>
    public string Value(string code, ExprEnv? env = null)
    {
        var r = Run(code, env);
        Assert.True(r.Ok, $"{r.KindName}: {r.Message}");
        return Expressions.Node(r.Value)?.ToJsonString(Plain) ?? "null";
    }

    static readonly System.Text.Json.JsonSerializerOptions Plain = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public void Dispose() => Temp.Dispose();
}

public class ComputeEngineTests
{
    [Theory]
    [InlineData("return 1 + 2;", "3")]
    [InlineData("return 'a' + 'b';", "\"ab\"")]
    [InlineData("return true;", "true")]
    [InlineData("return null;", "null")]
    [InlineData("return [1, 'x', [2]];", "[1,\"x\",[2]]")]
    [InlineData("return { a: 1, b: { c: [true] } };", "{\"a\":1,\"b\":{\"c\":[true]}}")]
    [InlineData("var x = 1;", "null")]
    [InlineData("return undefined;", "null")]
    [InlineData("return;", "null")]
    [InlineData("return { a: undefined, b: 1 };", "{\"b\":1}")]
    [InlineData("return NaN;", "null")]
    [InlineData("return new Date(Date.UTC(2026, 2, 14));", "\"2026-03-14T00:00:00.000Z\"")]
    [InlineData("function f(n) { return n < 2 ? n : f(n - 1) + f(n - 2); } return f(15);", "610")]
    [InlineData("var s = 0; for (var i = 0; i < 1000; i++) s += i; return s;", "499500")]
    [InlineData("return [3, 1, 2].sort().map(function (x) { return x * 2; });", "[2,4,6]")]
    [InlineData("return typeof Math.random();", "\"number\"")]
    [InlineData("return this === undefined;", "true")]
    public void Values(string code, string expected)
    {
        using var box = new TestBox();
        Assert.Equal(expected, box.Value(code));
    }

    [Fact]
    public void Primitive_values_become_plain_clr_values()
    {
        using var box = new TestBox();
        Assert.Equal(3.0, box.Run("return 3").Value);
        Assert.Equal("x", box.Run("return 'x'").Value);
        Assert.Equal(true, box.Run("return true").Value);
        Assert.Null(box.Run("return null").Value);
        Assert.IsAssignableFrom<JsonNode>(box.Run("return [1]").Value);
    }

    [Fact]
    public void The_environment_is_there_and_frozen()
    {
        using var box = new TestBox();
        var env = TestBox.Env(new() { ["n"] = 2.0, ["deep"] = new JsonObject { ["a"] = new JsonArray(1, 2) } }, new() { ["mood"] = "happy" });
        Assert.Equal("[2,2,\"happy\",\"Kim\",2026,3,1,10,30,0,\"2026-03-01\"]",
            box.Value("return [vars.n, vars.deep.a[1], session.mood, user.name, now.year, now.month, now.day, now.hour, now.minute, now.weekday, now.date];", env));
        Assert.Equal("[2026,2,1,10]", box.Value("var d = new Date(); return [d.getFullYear(), d.getMonth(), d.getDate(), d.getHours()];", env));
        Assert.True(Math.Abs(double.Parse(box.Value("return Date.now();")) - new DateTimeOffset(TestBox.Now).ToUnixTimeMilliseconds()) < 5000);
        foreach (var code in new[] { "vars.n = 3;", "vars.deep.a.push(3);", "session.mood = 'sad';", "now.year = 1;", "user.name = 'x';", "delete vars.n;" })
            Assert.Equal(ComputeKind.Exception, box.Run(code, env).Kind);
    }

    [Fact]
    public void Steps_are_recognized_only_as_the_single_key()
    {
        using var box = new TestBox();
        var r = box.Run("return { steps: [{ say: 'hi' }] };");
        Assert.True(r.Ok);
        Assert.Null(r.Value);
        Assert.Equal("[{\"say\":\"hi\"}]", r.Steps!.ToJsonString());
        Assert.Null(box.Run("return { steps: [], n: 1 };").Steps);
        Assert.Null(box.Run("return { steps: 'x' };").Steps);
        Assert.Equal("{\"steps\":\"x\"}", box.Value("return { steps: 'x' };"));
    }

    [Fact]
    public void Files_written_in_one_compute_are_read_in_the_next()
    {
        using var box = new TestBox();
        box.Value("fs.writeJson('files/jokes.json', { told: ['a'] }); fs.append('files/log.txt', 'one\\n');");
        Assert.Equal("[\"a\"]", box.Value("return fs.readJson('files/jokes.json').told;"));
        Assert.Equal("\"one\\ntwo\\n\"", box.Value("fs.append('files/log.txt', 'two\\n'); return fs.read('files/log.txt');"));
        Assert.Equal("{\n  \"told\": [\n    \"a\"\n  ]\n}", File.ReadAllText(box.Temp.File("files/jokes.json")));
        Assert.Equal("[true,false,null,null]", box.Value("return [fs.exists('files'), fs.exists('files/none'), fs.read('files/none'), fs.readJson('files/none')];"));
        Assert.Equal("[\"jokes.json\",\"log.txt\"]", box.Value("return fs.list('files').map(function (e) { return e.name; });"));
        Assert.Equal("[true,false]", box.Value("fs.move('files/log.txt', 'files/old/log.txt'); return [fs.remove('files/old/log.txt'), fs.exists('files/old/log.txt')];"));
        Assert.Equal("2000", box.Value("return fs.usage().maxFiles;"));
    }

    [Fact]
    public void Every_run_starts_with_a_fresh_engine()
    {
        using var box = new TestBox();
        box.Value("globalThis.leftover = 1; Array.prototype.extra = 2; Math.custom = 3;");
        Assert.Equal("[\"undefined\",\"undefined\",\"undefined\"]", box.Value("return [typeof leftover, typeof [].extra, typeof Math.custom];"));
    }

    [Fact]
    public void Log_output_is_collected_and_truncated_at_16_KB()
    {
        using var box = new TestBox();
        var r = box.Run("log('a', 1, true, null, undefined, [1, 2], {}); log('第二行');");
        Assert.Equal("a 1 true null undefined 1,2 [object Object]\n第二行", r.Log);
        Assert.False(r.LogTruncated);
        var big = box.Run("for (var i = 0; i < 100; i++) log('字'.repeat(100));");   // 100 × 300 bytes
        Assert.True(big.Ok);
        Assert.True(big.LogTruncated);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(big.Log) <= SandboxEngine.MaxLogBytes);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(big.Log) > SandboxEngine.MaxLogBytes - 10);
    }

    [Fact]
    public void Limits_match_the_design()
    {
        Assert.Equal(TimeSpan.FromSeconds(2), SandboxEngine.Timeout);
        Assert.Equal(100_000, SandboxEngine.MaxStatements);
        Assert.Equal(32L * 1024 * 1024, SandboxEngine.MaxMemory);
        Assert.Equal(64, SandboxEngine.MaxRecursion);
        Assert.Equal(64 * 1024, SandboxEngine.MaxOutputBytes);
        Assert.Equal(4000, SandboxEngine.MaxCodeLength);
        Assert.Equal(TimeSpan.FromSeconds(5), SandboxLock.ComputeWait);
    }

    // ---- failures (§3.8): each one is a result, never an exception

    [Fact]
    public void Exception_with_the_line_of_the_code()
    {
        using var box = new TestBox();
        var r = box.Run("var a = 1;\nvar b = 2;\nnope.x = 3;");
        Assert.Equal(ComputeKind.Exception, r.Kind);
        Assert.StartsWith("第 3 行：", r.Message);
        Assert.Contains("nope", r.Message);
        var thrown = box.Run("\nthrow new Error('自己抛的');");
        Assert.Equal("第 2 行：自己抛的", thrown.Message);
        var host = box.Run("var x = 1;\nfs.read('../secret');");
        Assert.Equal(ComputeKind.Exception, host.Kind);
        Assert.StartsWith("第 2 行：", host.Message);
        Assert.Equal(new Dictionary<string, object?> { ["ok"] = false, ["kind"] = "exception", ["message"] = thrown.Message }, thrown.FailureObject());
    }

    [Fact]
    public void Timeout()
    {
        using var box = new TestBox();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var r = box.Run("var a = new Array(200000).fill(0); for (var i = 0; i < 50000; i++) a.indexOf(1);");
        Assert.Equal(ComputeKind.Timeout, r.Kind);
        Assert.InRange(clock.Elapsed.TotalSeconds, 1.5, 5);
        Assert.Equal("执行超过 2 秒。", r.Message);
    }

    [Fact]
    public void A_slow_regex_times_out_on_its_own_limit()
    {
        using var box = new TestBox();
        var r = box.Run("return /(a+)+$/.test('a'.repeat(30) + 'b');");
        Assert.Equal(ComputeKind.Timeout, r.Kind);
        Assert.True(r.Elapsed < TimeSpan.FromSeconds(4));
    }

    [Theory]
    [InlineData("while (true) {}", ComputeKind.StatementLimit)]
    [InlineData("for (var i = 0; i < 200000; i++) {}", ComputeKind.StatementLimit)]
    [InlineData("var a = []; while (true) a.push('x'.repeat(100000) + a.length);", ComputeKind.MemoryLimit)]
    [InlineData("var a = new Array(10000000).fill(1);", ComputeKind.MemoryLimit)]
    [InlineData("function f(n) { return f(n + 1); } f(0);", ComputeKind.RecursionLimit)]
    [InlineData("function f(n) { return n === 0 ? 0 : 1 + f(n - 1); } return f(70);", ComputeKind.RecursionLimit)]
    [InlineData("return function () {};", ComputeKind.InvalidOutput)]
    [InlineData("return { f: function () {} };", ComputeKind.InvalidOutput)]
    [InlineData("var o = {}; o.self = o; return o;", ComputeKind.InvalidOutput)]
    [InlineData("return Symbol('s');", ComputeKind.InvalidOutput)]
    [InlineData("return 'x'.repeat(65537);", ComputeKind.OutputLimit)]
    [InlineData("return 'x'.repeat(8388609);", ComputeKind.Exception)]
    [InlineData("var s = 'x'.repeat(4194304); return new Array(300).fill(s).join('').length;", ComputeKind.Exception)]
    public void Limits(string code, ComputeKind kind)
    {
        using var box = new TestBox();
        var r = box.Run(code);
        Assert.Equal(kind, r.Kind);
        Assert.False(string.IsNullOrEmpty(r.Message));
    }

    [Fact]
    public void Recursion_within_the_limit_is_fine()
    {
        using var box = new TestBox();
        Assert.Equal("50", box.Value("function f(n) { return n === 0 ? 0 : 1 + f(n - 1); } return f(50);"));
        Assert.Equal(65536, ((string)box.Run("return 'x'.repeat(65534);").Value!).Length + 2);
    }

    [Fact]
    public void Fs_limit_on_operations_even_when_caught()
    {
        using var box = new TestBox();
        Assert.True(box.Run("for (var i = 0; i < 200; i++) fs.exists('files/a');").Ok);
        Assert.Equal(ComputeKind.FsLimit, box.Run("for (var i = 0; i < 201; i++) fs.exists('files/a');").Kind);
        var caught = box.Run("var n = 0; for (var i = 0; i < 300; i++) { try { fs.exists('files/a'); n++; } catch (e) {} } return n;");
        Assert.Equal(ComputeKind.FsLimit, caught.Kind);
    }

    [Fact]
    public void Fs_limit_on_bytes_written()
    {
        using var box = new TestBox();
        var r = box.Run("var s = 'x'.repeat(1000000); fs.write('files/a', s); fs.write('files/b', s); fs.write('files/c', s);");
        Assert.Equal(ComputeKind.FsLimit, r.Kind);
        Assert.True(File.Exists(box.Temp.File("files/b")));      // earlier writes are not rolled back (§4.3)
        Assert.False(File.Exists(box.Temp.File("files/c")));
    }

    [Fact]
    public void Quota_errors_are_ordinary_exceptions_the_code_can_catch()
    {
        using var box = new TestBox(new SandboxQuota(MaxBytes: 100, MaxFiles: 10, MaxFileBytes: 50));
        Assert.Equal("\"沙箱空间不足。\"", box.Value("fs.write('files/a', 'x'.repeat(50)); fs.write('files/b', 'x'.repeat(50)); try { fs.write('files/c', 'x'); } catch (e) { return e.message; }"));
        Assert.Equal(ComputeKind.Exception, box.Run("fs.write('files/big', 'x'.repeat(51));").Kind);
    }

    [Fact]
    public void Aborted_before_and_during_a_run()
    {
        using var box = new TestBox();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Equal(ComputeKind.Aborted, box.Run("return 1;", ct: cancelled.Token).Kind);

        using var later = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var r = box.Run("var a = new Array(200000).fill(0); for (var i = 0; i < 50000; i++) a.indexOf(1);", ct: later.Token);
        Assert.Equal(ComputeKind.Aborted, r.Kind);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1.5));
    }

    [Fact]
    public async Task Busy_when_the_lock_is_held()
    {
        using var box = new TestBox();
        using (await box.Sandbox.Lock.AcquireAsync())
        {
            var r = await SandboxEngine.RunAsync(box.Sandbox, "return 1;", TestBox.Env(), CancellationToken.None, lockWait: TimeSpan.FromMilliseconds(100));
            Assert.Equal(ComputeKind.Busy, r.Kind);
        }
        Assert.True((await SandboxEngine.RunAsync(box.Sandbox, "return 1;", TestBox.Env(), CancellationToken.None)).Ok);
    }

    [Fact]
    public async Task Computes_on_one_sandbox_take_turns()
    {
        using var box = new TestBox();
        var runs = Enumerable.Range(0, 4).Select(i => SandboxEngine.RunAsync(box.Sandbox, $"fs.append('files/n.txt', '{i}'); return {i};", TestBox.Env(), CancellationToken.None)).ToList();
        var results = await Task.WhenAll(runs);
        Assert.All(results, r => Assert.True(r.Ok));
        Assert.Equal(4, box.Sandbox.Fs.Read("files/n.txt")!.Length);
    }

    [Fact]
    public void Warm_up_runs_once()
    {
        var first = SandboxEngine.WarmUp();
        Assert.Equal(first, SandboxEngine.WarmUp());
        Assert.True(first > TimeSpan.Zero);
    }
}

public class ComputeCheckTests
{
    [Theory]
    [InlineData("return 1;")]
    [InlineData("var f = function () { return 2; }; return f();")]
    [InlineData("const xs = [1, 2]; let s = 0; for (const x of xs) s += x; return `${s}`;")]
    [InlineData("class A { m() { return 1; } } return new A().m();")]
    [InlineData("var o = { async: 1, await: 2 }; return o.async;")]
    [InlineData("// just a comment")]
    [InlineData("return 1 // comment at the end")]
    public void Good_code_passes(string code) => Assert.Null(SandboxEngine.Check(code));

    [Theory]
    [InlineData("return (", 1)]
    [InlineData("var a = 1;\nvar b = ;", 2)]
    [InlineData("var a = 1;\n\n\nif (a {", 4)]
    [InlineData("var a = 010;", 1)]
    [InlineData("function f() {", 1)]
    public void Syntax_errors_carry_the_line(string code, int line)
    {
        var d = SandboxEngine.Check(code)!;
        Assert.Equal("compute.syntax", d.Code);
        Assert.Contains($"第 {line} 行", d.Message);
    }

    [Theory]
    [InlineData("}); (function () {")]
    [InlineData("})(); while (true) {} (function () {")]
    [InlineData("return 1; }, function () {")]
    public void Escaping_the_wrapper_is_refused(string code)
    {
        var d = SandboxEngine.Check(code);
        Assert.NotNull(d);
        Assert.True(d!.Code is "compute.forbidden" or "compute.syntax", d.Code);
    }

    [Fact]
    public void Escaping_into_a_second_statement_is_forbidden() =>
        Assert.Equal("compute.forbidden", SandboxEngine.Check("}); (function () {")!.Code);

    [Theory]
    [InlineData("async function f() {} return 1;")]
    [InlineData("var f = async () => 1;")]
    [InlineData("await Promise.resolve(1);")]
    [InlineData("var x = await 1;")]
    [InlineData("function* g() { yield 1; }")]
    [InlineData("yield 1;")]
    [InlineData("var o = { *g() {} };")]
    [InlineData("var o = { async m() {} };")]
    [InlineData("import('x');")]
    [InlineData("with (Math) { return PI; }")]
    [InlineData("debugger;")]
    [InlineData("for await (const x of []) {}")]
    public void Forbidden_constructs(string code) => Assert.Equal("compute.forbidden", SandboxEngine.Check(code)?.Code);

    [Fact]
    public void Length_limits()
    {
        Assert.Equal("arg.range", SandboxEngine.Check("")!.Code);
        Assert.Null(SandboxEngine.Check("//" + new string('x', 3998)));
        Assert.Equal("arg.range", SandboxEngine.Check("//" + new string('x', 3999))!.Code);
    }

    [Fact]
    public void The_engine_refuses_unchecked_code_too()
    {
        using var box = new TestBox();
        Assert.Equal(ComputeKind.Exception, box.Run("}); globalThis.escaped = 1; (function () {").Kind);
        Assert.Equal(ComputeKind.Exception, box.Run("async function f() {}").Kind);
    }
}
