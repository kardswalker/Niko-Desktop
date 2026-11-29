using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Acornima;
using Acornima.Ast;
using Jint;
using Jint.Native;
using Jint.Native.Function;
using Jint.Runtime;
using Jint.Runtime.Interop;

namespace NikoDesktop;

/// <summary>
/// Runs the code of a <c>compute</c> step (docs/p2-design.md §3, §4): a function body in a fresh, limited, strict Jint
/// engine, with <c>vars</c>, <c>session</c>, <c>now</c>, <c>user</c>, <c>fs</c> and <c>log</c> as its only way out.
/// Rules of §4.2: host functions take and give JS values only; structured data crosses as JSON text; host errors become
/// JS errors whose messages name sandbox paths only.
/// </summary>
public static partial class SandboxEngine
{
    public const int MaxCodeLength = 4000;
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);
    public const int MaxStatements = 100_000, MaxRecursion = 64;
    public const long MaxMemory = 32L * 1024 * 1024;
    public const int MaxOutputBytes = 64 * 1024, MaxLogBytes = 16 * 1024;

    // Extra limits found by measuring (see the implementation notes in p2-design.md): the memory limit is checked
    // between statements, so a single built-in call could allocate far beyond 32 MB before it is caught.
    public static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);
    public const uint MaxArrayLength = 1_000_000;
    public const int MaxStringLength = 8 * 1024 * 1024;

    /// <summary>The code becomes the body of this function; line 1 of the code is line 2 of the wrapped text.</summary>
    const string WrapStart = "(function () {\n", WrapEnd = "\n})";
    const string CodeSource = "compute", HostSource = "host";

    static readonly UTF8Encoding Utf8 = new(false);

    // ---- checks before running (§3.3)

    /// <summary>Syntax and structure check. Null when the code may run; the diagnostic has no path.</summary>
    public static Diagnostic? Check(string code)
    {
        if (code.Length is 0 or > MaxCodeLength)
            return new(Severity.Error, "arg.range", "", $"compute 的代码长度要在 1–{MaxCodeLength} 个字符之间（现在是 {code.Length}）。");
        Acornima.Ast.Script program;
        try { program = new Parser().ParseScript(WrapStart + code + WrapEnd, CodeSource, strict: true); }
        catch (ParseErrorException e)
        {
            // A second, lenient parse inside an async generator tells "forbidden" (await, yield, with) from a plain syntax error.
            if (Lenient(code) is { } what) return Refused(what);
            var line = Math.Clamp(e.LineNumber - 1, 1, LineCount(code));
            return new(Severity.Error, "compute.syntax", "", $"compute 的代码有语法错误（第 {line} 行）：{Describe(e)}");
        }
        if (Body(program) is not { } body)
            return new(Severity.Error, "compute.forbidden", "", "compute 的代码必须是一个完整的函数体，不能跳出它（例如写 \"})(); ... (function(){\"）。");
        return Forbidden(body) is { } found ? Refused(found) : null;
    }

    static Diagnostic Refused(string what) => new(Severity.Error, "compute.forbidden", "", $"compute 的代码里不能用{what}（只能同步执行）。");

    /// <summary>The body of the wrapper, when the program is exactly one function expression statement (§3.3 rule 2).</summary>
    static FunctionBody? Body(Acornima.Ast.Script program) =>
        program.Body is [ExpressionStatement { Expression: FunctionExpression f }] ? f.Body : null;

    static string? Lenient(string code)
    {
        try
        {
            var program = new Parser().ParseScript("(async function* () {\n" + code + WrapEnd, CodeSource, strict: false);
            return Body(program) is { } body ? Forbidden(body) : null;
        }
        catch (ParseErrorException) { return null; }
    }

    static int LineCount(string code) => code.Count(c => c == '\n') + 1;

    static string Describe(ParseErrorException e)
    {
        var m = e.Message;
        var colon = m.IndexOf(": ", StringComparison.Ordinal);
        if (m.StartsWith("Line ", StringComparison.Ordinal) && colon > 0) m = m[(colon + 2)..];
        return Location().Replace(m, "");   // the position counts the wrapper's line; we report our own line number
    }

    /// <summary>async, await, generators, yield, import, with, debugger anywhere in the tree (iterative walk).</summary>
    static string? Forbidden(Node root)
    {
        var stack = new Stack<Node>();
        stack.Push(root);
        while (stack.TryPop(out var node))
        {
            switch (node)
            {
                case IFunction { Async: true }: return " async 函数";
                case IFunction { Generator: true }: return "生成器函数（function*）";
                case AwaitExpression: return " await";
                case YieldExpression: return " yield";
                case ForOfStatement { Await: true }: return " for await";
                case ImportExpression or ImportDeclaration or MetaProperty { Meta.Name: "import" }: return " import";
                case ExportDeclaration: return " export";
                case WithStatement: return " with";
                case DebuggerStatement: return " debugger";
            }
            foreach (var child in node.ChildNodes) stack.Push(child);
        }
        return null;
    }

    // ---- running

    /// <summary>
    /// Waits for the sandbox lock (at most <paramref name="lockWait"/>, default 5 s, else <c>busy</c>), then runs the code on
    /// the thread pool. Never throws: every failure is a result (§3.8).
    /// </summary>
    public static async Task<ComputeResult> RunAsync(Sandbox sandbox, string code, ExprEnv env, CancellationToken ct, TimeSpan? lockWait = null)
    {
        var clock = Stopwatch.StartNew();
        IDisposable? held;
        try { held = await sandbox.Lock.TryAcquireAsync(lockWait ?? SandboxLock.ComputeWait, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return ComputeResult.Fail(ComputeKind.Aborted, "脚本已取消。", elapsed: clock.Elapsed); }
        if (held is null) return ComputeResult.Fail(ComputeKind.Busy, "沙箱正忙（可能正在备份或回滚），这次没有执行。", elapsed: clock.Elapsed);
        using (held)
            return await Task.Run(() => Execute(sandbox, code, env, ct, Timeout), CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>The synchronous form, for the debug command line.</summary>
    public static ComputeResult Run(Sandbox sandbox, string code, ExprEnv env, CancellationToken ct = default) =>
        RunAsync(sandbox, code, env, ct).GetAwaiter().GetResult();

    /// <summary>Called with a line for the debug log (warm-up time, internal errors).</summary>
    public static Action<string>? Log { get; set; }

    /// <summary>Runs on the calling thread; the caller holds the lock. <paramref name="timeout"/> is longer only for the warm-up.</summary>
    internal static ComputeResult Execute(Sandbox? sandbox, string code, ExprEnv env, CancellationToken ct, TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        var output = new LogBuffer();
        ComputeResult Fail(ComputeKind kind, string message) => ComputeResult.Fail(kind, Scrub(message, sandbox), output.Text, output.Truncated, clock.Elapsed);

        if (timeout == Timeout) WarmUp();
        if (ct.IsCancellationRequested) return Fail(ComputeKind.Aborted, "脚本已取消。");
        if (Check(code) is { } problem) return Fail(ComputeKind.Exception, problem.Message);

        var budget = new FsBudget();
        try { sandbox?.Paths.EnsureLayout(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }

        Engine engine;
        JsValue serialize;
        try
        {
            engine = new Engine(o =>
            {
                o.Strict()
                 .TimeoutInterval(timeout)
                 .MaxStatements(MaxStatements)
                 .LimitMemory(MaxMemory)
                 .LimitRecursion(MaxRecursion)
                 .CancellationToken(ct);
                o.Constraints.RegexTimeout = RegexTimeout;      // a regex is one statement: give it its own limit
                o.Constraints.MaxArraySize = MaxArrayLength;
                o.TimeSystem = new SandboxTime(env.Now);
            });
            var host = new Host(engine, sandbox?.Fs, budget, output);
            var prelude = engine.Evaluate(Prelude.Replace("__MAXLEN__", MaxStringLength.ToString(System.Globalization.CultureInfo.InvariantCulture)), HostSource);
            serialize = engine.Invoke(prelude, JsValue.Undefined, [new JsString(Expressions.EnvJson(env)), .. host.Functions()]);
            host.Bind(serialize.AsObject());
        }
        catch (Exception e)
        {
            Log?.Invoke("compute 引擎准备失败：" + e);
            return Fail(ComputeKind.Exception, "沙箱引擎没能启动。");
        }

        JsValue returned;
        try
        {
            var fn = engine.Evaluate(WrapStart + code + WrapEnd, CodeSource);
            returned = engine.Invoke(fn, JsValue.Undefined, []);
        }
        catch (Exception e) { return Classify(e, budget, Fail); }
        if (budget.Exceeded) return Fail(ComputeKind.FsLimit, "文件操作超出了本次执行的预算。");
        if (returned.IsUndefined()) return new(ComputeKind.Ok, null, null, null, output.Text, output.Truncated, clock.Elapsed);

        string? json;
        try
        {
            var s = engine.Invoke(serialize.AsObject().Get("serialize"), JsValue.Undefined, [returned]);
            json = s.IsString() ? s.AsString() : null;
        }
        catch (JavaScriptException e) { return Fail(ComputeKind.InvalidOutput, "返回值不能转换为 JSON：" + e.Message); }
        catch (Exception e) { return Classify(e, budget, Fail); }
        if (json is null) return Fail(ComputeKind.InvalidOutput, "返回值不能转换为 JSON（例如函数）。");
        if (Utf8.GetByteCount(json) > MaxOutputBytes) return Fail(ComputeKind.OutputLimit, $"返回值超过 {MaxOutputBytes / 1024} KB。");

        var node = JsonNode.Parse(json);
        if (node is JsonObject { Count: 1 } o && o.TryGetPropertyValue("steps", out var steps) && steps is JsonArray array)
            return new(ComputeKind.Ok, null, (JsonArray)array.DeepClone(), null, output.Text, output.Truncated, clock.Elapsed);
        return new(ComputeKind.Ok, ComputeResult.Plain(node), null, null, output.Text, output.Truncated, clock.Elapsed);
    }

    static ComputeResult Classify(Exception e, FsBudget budget, Func<ComputeKind, string, ComputeResult> fail)
    {
        if (budget.Exceeded) return fail(ComputeKind.FsLimit, "文件操作超出了本次执行的预算。");
        switch (e)
        {
            case ExecutionCanceledException or OperationCanceledException: return fail(ComputeKind.Aborted, "脚本已取消。");
            case RegexMatchTimeoutException: return fail(ComputeKind.Timeout, $"正则表达式执行超过 {RegexTimeout.TotalSeconds:0} 秒。");
            case TimeoutException: return fail(ComputeKind.Timeout, $"执行超过 {Timeout.TotalSeconds:0} 秒。");
            case StatementsCountOverflowException: return fail(ComputeKind.StatementLimit, $"执行的语句超过 {MaxStatements / 10000} 万条。");
            case MemoryLimitExceededException: return fail(ComputeKind.MemoryLimit, $"使用的内存超过 {MaxMemory / 1024 / 1024} MB。");
            case RecursionDepthOverflowException: return fail(ComputeKind.RecursionLimit, $"递归超过 {MaxRecursion} 层。");
            case JavaScriptException js: return fail(ComputeKind.Exception, WithLine(js));
            case ParseErrorException p: return fail(ComputeKind.Exception, "语法错误：" + Describe(p));
            default:
                Log?.Invoke("compute 内部错误：" + e);
                return fail(ComputeKind.Exception, "沙箱内部错误。");
        }
    }

    [GeneratedRegex(@"\s*\((compute|host):\d+:\d+\)\s*$")] private static partial Regex Location();

    static readonly Regex CodeFrame = new(@"compute:(\d+):(\d+)", RegexOptions.CultureInvariant);

    /// <summary>"第 3 行：x is not defined", with line 1 being the first line of the code.</summary>
    static string WithLine(JavaScriptException e)
    {
        int? line = null;
        if (e.JavaScriptStackTrace is { } stack && CodeFrame.Match(stack) is { Success: true } m) line = int.Parse(m.Groups[1].Value) - 1;
        else if (e.Location.SourceFile == CodeSource) line = e.Location.Start.Line - 1;
        var message = e.Message;
        return line is > 0 ? $"第 {line} 行：{message}" : message;
    }

    /// <summary>Defence in depth: no message leaves with the real sandbox folder in it.</summary>
    static string Scrub(string message, Sandbox? sandbox)
    {
        if (sandbox is null) return message;
        message = message.Replace(sandbox.Paths.Root + Path.DirectorySeparatorChar, "", StringComparison.OrdinalIgnoreCase);
        return message.Replace(sandbox.Paths.Root, "<沙箱>", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Our own script, run before the code: defines the frozen globals and returns, to the host only, the functions it needs
    /// (serialize with a replacer that refuses functions, pretty stringify for writeJson, and the original JSON.parse).
    /// </summary>
    const string Prelude = """
        (function (envJson, read, readJson, write, writeJson, append, exists, list, remove, move, usage, log) {
          var parse = JSON.parse, stringify = JSON.stringify, define = Object.defineProperty, freezeOne = Object.freeze;
          guardStrings();
          function freeze(o) { if (o && typeof o === 'object') { Object.values(o).forEach(freeze); freezeOne(o); } return o; }
          var g = globalThis, e = parse(envJson);
          for (var k in e) define(g, k, { value: freeze(e[k]), writable: false, configurable: false, enumerable: false });
          var fns = [read, readJson, write, writeJson, append, exists, list, remove, move, usage, log];
          for (var i = 0; i < fns.length; i++) freezeOne(fns[i]);
          var fs = freezeOne({ read: read, readJson: readJson, write: write, writeJson: writeJson, append: append,
                               exists: exists, list: list, remove: remove, move: move, usage: usage });
          define(g, 'fs', { value: fs, writable: false, configurable: false, enumerable: false });
          define(g, 'log', { value: log, writable: false, configurable: false, enumerable: false });
          function refuse(k, v) {
            var t = typeof v;
            if (t === 'function') throw new TypeError('返回值里不能有函数' + (k ? '（键 ' + k + '）' : ''));
            if (t === 'symbol' || t === 'bigint') throw new TypeError('返回值里不能有 ' + t);
            return v;
          }
          function guardStrings() {
            // One call of these can build a huge string in a single statement; refuse before it is built.
            var MAX = __MAXLEN__, sp = String.prototype, ap = Array.prototype;
            var repeat0 = sp.repeat, padStart0 = sp.padStart, padEnd0 = sp.padEnd, join0 = ap.join, toStr = String;
            function tooLong() { throw new RangeError('字符串太长：最多 ' + MAX + ' 个字符。'); }
            function method(o, name, fn) { define(o, name, { value: fn, writable: true, configurable: true, enumerable: false }); }
            method(sp, 'repeat', function repeat(count) {
              var n = Math.floor(Number(count));
              if (n > 0 && toStr(this).length * n > MAX) tooLong();
              return repeat0.call(this, count);
            });
            method(sp, 'padStart', function padStart(length, fill) { if (Number(length) > MAX) tooLong(); return padStart0.call(this, length, fill); });
            method(sp, 'padEnd', function padEnd(length, fill) { if (Number(length) > MAX) tooLong(); return padEnd0.call(this, length, fill); });
            method(ap, 'join', function join(separator) {
              var n = this.length >>> 0, total = (separator === undefined ? 1 : toStr(separator).length) * (n > 0 ? n - 1 : 0);
              for (var i = 0; i < n && total <= MAX; i++) { var x = this[i]; if (typeof x === 'string') total += x.length; }
              if (total > MAX) tooLong();
              return join0.call(this, separator);
            });
          }
          return freezeOne({
            serialize: function (v) { return stringify(v, refuse); },
            pretty: function (v) { return stringify(v, null, 2); },
            parse: function (s) { return parse(s); }
          });
        })
        """;

    // ---- warm-up

    static readonly Lazy<TimeSpan> Warm = new(() =>
    {
        var clock = Stopwatch.StartNew();
        const string sample = """
            var list = [];
            for (var i = 0; i < 200; i++) list.push({ n: i, s: 'x' + i });
            var total = list.filter(function (x) { return x.n % 2 === 0; }).reduce(function (a, x) { return a + x.n; }, 0);
            var d = new Date(now.year, 2, 14);
            try { fs.exists('files/none.txt'); } catch (e) { log('no fs', e.message); }
            log(JSON.stringify(vars), Math.floor(total / 3), d.getDay());
            return { total: total, text: JSON.parse(JSON.stringify(list.slice(0, 3))), days: Math.ceil((d - new Date()) / 86400000) };
            """;
        var r = Execute(null, sample, ExprEnv.Empty(), CancellationToken.None, TimeSpan.FromSeconds(30));
        if (!r.Ok) Log?.Invoke($"compute 预热失败：{r.KindName} {r.Message}");
        Log?.Invoke($"compute 引擎预热耗时 {clock.ElapsedMilliseconds} ms");
        return clock.Elapsed;
    }, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>The first run in a process spends a long time in the JIT; this takes that cost once. Returns the time it took.</summary>
    public static TimeSpan WarmUp() => Warm.Value;

    // ---- host side

    /// <summary>The time system of one run: local time zone, and "now" counted from the same moment as <c>now</c> (§3.4).</summary>
    sealed class SandboxTime(DateTime start) : DefaultTimeSystem(TimeZoneInfo.Local, System.Globalization.CultureInfo.InvariantCulture)
    {
        readonly Stopwatch clock = Stopwatch.StartNew();
        readonly DateTimeOffset origin = new(DateTime.SpecifyKind(start, DateTimeKind.Unspecified), TimeZoneInfo.Local.GetUtcOffset(start));
        public override DateTimeOffset GetUtcNow() => (origin + clock.Elapsed).ToUniversalTime();
    }

    /// <summary>log() output: lines joined with \n, at most 16 KB in UTF-8; the rest is dropped and marked (§3.6).</summary>
    sealed class LogBuffer
    {
        readonly StringBuilder text = new();
        int bytes;
        public bool Truncated { get; private set; }
        public string Text => text.ToString();

        public void Add(string line)
        {
            if (text.Length > 0) line = "\n" + line;
            var size = Utf8.GetByteCount(line);
            if (bytes + size <= MaxLogBytes) { text.Append(line); bytes += size; return; }
            Truncated = true;
            foreach (var rune in line.EnumerateRunes())
            {
                var n = rune.Utf8SequenceLength;
                if (bytes + n > MaxLogBytes) break;
                text.Append(rune.ToString());
                bytes += n;
            }
            bytes = MaxLogBytes;
        }
    }

    /// <summary>
    /// The functions behind <c>fs</c> and <c>log</c>. Each one checks its arguments, turns every host error into a JS error with
    /// a safe message, and returns only JS primitives or values parsed from JSON inside the engine.
    /// </summary>
    sealed class Host(Engine engine, SandboxFs? fs, FsBudget budget, LogBuffer output)
    {
        Function? parse, pretty;

        public void Bind(Jint.Native.Object.ObjectInstance helpers)
        {
            parse = (Function)helpers.Get("parse");
            pretty = (Function)helpers.Get("pretty");
        }

        public IEnumerable<JsValue> Functions() =>
        [
            Fn("read", 1, a => fs!.Read(Path(a, "fs.read"), budget) is { } s ? new JsString(s) : JsValue.Null),
            Fn("readJson", 1, a => fs!.ReadJson(Path(a, "fs.readJson"), budget) is { } s ? Parse(s) : JsValue.Null),
            Fn("write", 2, a => { fs!.Write(Path(a, "fs.write"), Text(a, "fs.write"), budget); return JsValue.Undefined; }),
            Fn("writeJson", 2, a =>
            {
                var path = Path(a, "fs.writeJson");
                var json = pretty!.Call(JsValue.Undefined, [a.Length > 1 ? a[1] : JsValue.Undefined]);
                if (!json.IsString()) throw Error(engine.Intrinsics.TypeError, "fs.writeJson 的值不能转换为 JSON。");
                fs!.Write(path, json.AsString(), budget);
                return JsValue.Undefined;
            }),
            Fn("append", 2, a => { fs!.Append(Path(a, "fs.append"), Text(a, "fs.append"), budget); return JsValue.Undefined; }),
            Fn("exists", 1, a => fs!.Exists(Path(a, "fs.exists"), budget) ? JsBoolean.True : JsBoolean.False),
            Fn("list", 1, a =>
            {
                var dir = a.Length == 0 || a[0].IsUndefined() || a[0].IsNull() ? null
                    : a[0].IsString() ? a[0].AsString()
                    : throw Error(engine.Intrinsics.TypeError, "fs.list 的目录必须是字符串，或者省略表示根目录。");
                return fs!.List(dir, budget) is { } s ? Parse(s) : JsValue.Null;
            }),
            Fn("remove", 1, a => fs!.Remove(Path(a, "fs.remove"), budget) ? JsBoolean.True : JsBoolean.False),
            Fn("move", 2, a => { fs!.Move(Path(a, "fs.move", 0), Path(a, "fs.move", 1), budget); return JsValue.Undefined; }),
            Fn("usage", 0, _ =>
            {
                var u = fs!.UsageFor(budget);
                return Parse(JsonSerializer.Serialize(new { bytes = u.Bytes, files = u.Files, maxBytes = u.MaxBytes, maxFiles = u.MaxFiles }));
            }),
            Fn("log", 0, a =>
            {
                output.Add(string.Join(" ", a.Select(Show)));
                return JsValue.Undefined;
            }, needsFs: false),
        ];

        JsValue Fn(string name, int length, Func<JsValue[], JsValue> body, bool needsFs = true) =>
            new ClrFunction(engine, name, (_, args) =>
            {
                if (needsFs && fs is null) throw Error(engine.Intrinsics.Error, "这里没有沙箱文件系统。");
                try { return body(args); }
                catch (SandboxException e) { throw Error(engine.Intrinsics.Error, e.Message); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
                {
                    Log?.Invoke($"fs.{name} 出错：{e}");
                    throw Error(engine.Intrinsics.Error, $"fs.{name} 失败了。");
                }
            }, length);

        JsValue Parse(string json) => parse!.Call(JsValue.Undefined, [new JsString(json)]);

        string Path(JsValue[] a, string fn, int index = 0)
        {
            var v = a.Length > index ? a[index] : JsValue.Undefined;
            return v.IsString() ? v.AsString() : throw Error(engine.Intrinsics.TypeError, $"{fn} 的路径必须是字符串，例如 \"files/a.txt\"。");
        }

        string Text(JsValue[] a, string fn)
        {
            var v = a.Length > 1 ? a[1] : JsValue.Undefined;
            return v.IsString() ? v.AsString() : throw Error(engine.Intrinsics.TypeError, $"{fn} 的内容必须是字符串；要写对象请用 fs.writeJson。");
        }

        static string Show(JsValue v) => v is JsSymbol ? v.ToString() : TypeConverter.ToString(v);

        static JavaScriptException Error(Jint.Native.Error.ErrorConstructor kind, string message) => new(kind, message);
    }
}
