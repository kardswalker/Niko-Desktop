using System.Collections;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Acornima;
using Acornima.Ast;
using Jint;
using Jint.Native;
using Jint.Runtime;

namespace NikoDesktop;

/// <summary>A value marked as coming from outside (the player, or a compute that saw such values).</summary>
public interface ITainted
{
    object? Inner { get; }
}

/// <summary>Text the player typed. It works like a plain string but is marked when handed back to the model (§4.6).</summary>
public sealed record Tainted<T>(T Value) : ITainted
{
    public object? Inner => Value;

    public override string ToString() => Value?.ToString() ?? "";
}

/// <summary>The read-only data an expression can see (§4.4).</summary>
public sealed record ExprEnv(
    IReadOnlyDictionary<string, object?> Vars,
    IReadOnlyDictionary<string, object?> Session,
    DateTime Now,
    string UserName)
{
    public static ExprEnv Empty(DateTime? now = null) => new(new Dictionary<string, object?>(), new Dictionary<string, object?>(), now ?? DateTime.Now, "");
}

/// <summary>
/// Expressions for <c>if</c>, <c>when</c> and ${} are JavaScript expressions run by Jint (expression mode only).
/// The syntax tree is checked against a whitelist first; evaluation runs in a fresh, limited engine.
/// </summary>
public static class Expressions
{
    public static readonly string[] Roots = ["vars", "session", "now", "user", "Math", "undefined"];
    static readonly string[] MathCalls = ["floor", "ceil", "round", "abs", "min", "max"];
    static readonly string[] MethodCalls = ["includes", "startsWith", "endsWith", "toLowerCase", "toUpperCase", "trim", "slice"];
    static readonly string[] ForbiddenMembers = ["constructor", "__proto__", "prototype"];

    static readonly Operator[] BinaryOps =
    [
        Operator.LessThan, Operator.LessThanOrEqual, Operator.GreaterThan, Operator.GreaterThanOrEqual,
        Operator.Addition, Operator.Subtraction, Operator.Multiplication, Operator.Division, Operator.Remainder,
        Operator.StrictEquality, Operator.StrictInequality, Operator.Equality, Operator.Inequality,
    ];
    static readonly Operator[] LogicalOps = [Operator.LogicalAnd, Operator.LogicalOr, Operator.NullishCoalescing];
    static readonly Operator[] UnaryOps = [Operator.LogicalNot, Operator.UnaryNegation, Operator.UnaryPlus, Operator.TypeOf];

    // Limits per evaluation (§4.4). Jint 4.18: TimeoutInterval / MaxStatements / LimitMemory / LimitRecursion.
    public static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(50);
    public const int MaxStatements = 1000, MaxRecursion = 16;
    public const long MaxMemory = 4 * 1024 * 1024;

    /// <summary>Called with a short note when an evaluation fails; the script goes on (§4.4).</summary>
    public static Action<string>? Log { get; set; }

    /// <summary>Syntax and whitelist check. Returns null when the expression may be used; the diagnostic has no path.</summary>
    public static Diagnostic? Check(string expression)
    {
        Expression ast;
        try { ast = new Parser().ParseExpression(expression); }
        catch (Exception e)
        {
            return new(Severity.Error, "expr.syntax", "", $"表达式“{Short(expression)}”无法解析：{e.Message}");
        }
        var problem = Forbidden(ast);
        return problem is null ? null : new(Severity.Error, "expr.forbidden", "", $"表达式“{Short(expression)}”里不能用{problem}。");
    }

    /// <summary>The first thing in the tree that is not allowed, described for the model; null when all is allowed.</summary>
    static string? Forbidden(Node node)
    {
        switch (node)
        {
            case StringLiteral or NumericLiteral or BooleanLiteral or NullLiteral:
                return null;
            case Literal:
                return "这种字面量（正则、BigInt）";
            case Identifier id:
                return Roots.Contains(id.Name) ? null : $"“{id.Name}”（只能用 {string.Join("、", Roots)}）";
            case ParenthesizedExpression p:
                return Forbidden(p.Expression);
            case MemberExpression m:
                return Member(m);
            case NonUpdateUnaryExpression u:
                return UnaryOps.Contains(u.Operator) ? Forbidden(u.Argument) : $"运算符“{Op(u.Operator)}”";
            case LogicalExpression l:
                return LogicalOps.Contains(l.Operator) ? Forbidden(l.Left) ?? Forbidden(l.Right) : $"运算符“{Op(l.Operator)}”";
            case NonLogicalBinaryExpression b:
                return BinaryOps.Contains(b.Operator) ? Forbidden(b.Left) ?? Forbidden(b.Right) : $"运算符“{Op(b.Operator)}”";
            case ConditionalExpression c:
                return Forbidden(c.Test) ?? Forbidden(c.Consequent) ?? Forbidden(c.Alternate);
            case CallExpression call:
                return Call(call);
            case AssignmentExpression: return "赋值";
            case UpdateExpression: return "自增或自减";
            case FunctionExpression or ArrowFunctionExpression: return "函数";
            case NewExpression: return "new";
            case ThisExpression: return "this";
            case SequenceExpression: return "逗号表达式";
            case TemplateLiteral or TaggedTemplateExpression: return "模板字符串";
            case ChainExpression: return "可选链 ?.";
            default: return $"这种写法（{node.Type}）";
        }
    }

    static string? Member(MemberExpression m)
    {
        if (m.Optional) return "可选链 ?.";
        string key;
        if (!m.Computed && m.Property is Identifier p) key = p.Name;
        else if (m.Computed && m.Property is StringLiteral s) key = s.Value;
        else if (m.Computed && m.Property is NumericLiteral n) key = n.Value.ToString(CultureInfo.InvariantCulture);
        else return "非字面量的下标 a[x]";
        if (ForbiddenMembers.Contains(key) || key.StartsWith("__")) return $"“{key}”";
        return Forbidden(m.Object);
    }

    static string? Call(CallExpression call)
    {
        if (call.Optional || call.Callee is not MemberExpression { Computed: false, Optional: false, Property: Identifier method } callee)
            return "这种函数调用（只能调用 Math.floor 等白名单函数和字符串方法）";
        var allowed = callee.Object is Identifier { Name: "Math" } ? MathCalls.Contains(method.Name) : MethodCalls.Contains(method.Name);
        if (!allowed) return $"函数“{method.Name}”";
        if (callee.Object is not Identifier { Name: "Math" } && Forbidden(callee.Object) is { } inner) return inner;
        foreach (var arg in call.Arguments)
            if (Forbidden(arg) is { } bad) return bad;
        return null;
    }

    static string Op(Operator o) => o switch
    {
        Operator.Assignment => "=",
        Operator.In => "in",
        Operator.InstanceOf => "instanceof",
        Operator.Delete => "delete",
        Operator.Void => "void",
        Operator.BitwiseNot => "~",
        Operator.BitwiseAnd => "&",
        Operator.BitwiseOr => "|",
        Operator.BitwiseXor => "^",
        Operator.LeftShift => "<<",
        Operator.RightShift => ">>",
        Operator.UnsignedRightShift => ">>>",
        Operator.Exponentiation => "**",
        _ => o.ToString(),
    };

    static string Short(string s) => s.Length > 60 ? s[..60] + "…" : s;

    // ---- evaluation

    /// <summary>JS truthiness of the expression; anything that fails counts as false.</summary>
    public static bool Condition(string expression, ExprEnv env)
    {
        if (Check(expression) is { } d) { Log?.Invoke($"条件不能求值：{d.Message}"); return false; }
        var v = Run(expression, env);
        return v is not null && TypeConverter.ToBoolean(v);
    }

    /// <summary>The value of a checked expression as a plain C# value (string, double, bool, null, or JSON for objects).</summary>
    public static object? Evaluate(string expression, ExprEnv env)
    {
        if (Check(expression) is { } d) { Log?.Invoke($"表达式不能求值：{d.Message}"); return null; }
        return Run(expression, env) is { } v ? ToClr(v) : null;
    }

    /// <summary>Text for ${}: null and undefined give "", numbers are formatted as in JS, objects give "[对象]".</summary>
    public static string Text(string expression, ExprEnv env)
    {
        if (Check(expression) is { } d) { Log?.Invoke($"插值不能求值：{d.Message}"); return ""; }
        var v = Run(expression, env);
        if (v is null || v.IsNull() || v.IsUndefined()) return "";
        if (v.IsObject()) return "[对象]";
        return TypeConverter.ToString(v);
    }

    public static string ToText(object? value) => value switch
    {
        null => "",
        string s => s,
        bool b => b ? "true" : "false",
        double d => TypeConverter.ToString(new JsNumber(d)),
        int i => i.ToString(CultureInfo.InvariantCulture),
        JsonNode => "[对象]",
        _ => value.ToString() ?? "",
    };

    /// <summary>
    /// Runs code in a new strict engine with resource limits and a deeply frozen environment. No whitelist check here:
    /// callers check first. Returns null on any failure (runtime error, timeout, limit).
    /// </summary>
    internal static JsValue? Run(string code, ExprEnv env)
    {
        try
        {
            WarmUp();
            return Prepare(env, limited: true).Evaluate(code);
        }
        catch (Exception e)   // runtime errors, timeouts and limits all end the same way
        {
            Log?.Invoke($"表达式求值失败：{Short(code)}：{e.Message}");
            return null;
        }
    }

    const string Prelude = """
        (function () {
          function freeze(o) { if (o && typeof o === 'object') { Object.values(o).forEach(freeze); Object.freeze(o); } return o; }
          var e = JSON.parse(__env);
          for (var k in e) Object.defineProperty(globalThis, k, { value: freeze(e[k]), writable: false, configurable: false });
          Object.freeze(Math);
        })();
        """;

    static Engine Prepare(ExprEnv env, TimeSpan timeout)
    {
        var engine = new Engine(o => o.Strict().TimeoutInterval(timeout).MaxStatements(MaxStatements).LimitMemory(MaxMemory).LimitRecursion(MaxRecursion));
        engine.SetValue("__env", EnvJson(env));
        engine.Execute(Prelude);
        return engine;
    }

    static Engine Prepare(ExprEnv env, bool limited) => Prepare(env, limited ? Timeout : TimeSpan.FromSeconds(10));

    /// <summary>
    /// The very first evaluation in a process spends far longer than 50 ms in the JIT and would always time out.
    /// One run of our own code with a generous timeout takes that cost before any script expression is evaluated;
    /// other threads wait for it to finish.
    /// </summary>
    static readonly Lazy<bool> Warm = new(() =>
    {
        try { Prepare(ExprEnv.Empty(), limited: false).Evaluate("1 < 2 && 'ab'.includes('a') ? Math.floor(vars.x ?? 1.5) + '' : !now.hour"); }
        catch (Exception e) { Log?.Invoke("表达式引擎预热失败：" + e.Message); }
        return true;
    }, LazyThreadSafetyMode.ExecutionAndPublication);

    public static void WarmUp() => _ = Warm.Value;

    static object? ToClr(JsValue v)
    {
        if (v.IsNull() || v.IsUndefined()) return null;
        if (v.IsBoolean()) return v.AsBoolean();
        if (v.IsNumber()) return v.AsNumber();
        if (v.IsString()) return v.AsString();
        try { return JsonNode.Parse(new Jint.Native.Json.JsonSerializer(new Engine()).Serialize(v).ToString()); }
        catch (Exception) { return null; }
    }

    // ---- environment → JSON

    internal static string EnvJson(ExprEnv env)
    {
        var now = env.Now;
        var root = new JsonObject
        {
            ["vars"] = Node(env.Vars),
            ["session"] = Node(env.Session),
            ["now"] = new JsonObject
            {
                ["year"] = now.Year, ["month"] = now.Month, ["day"] = now.Day,
                ["hour"] = now.Hour, ["minute"] = now.Minute, ["weekday"] = (int)now.DayOfWeek,
                ["date"] = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            },
            ["user"] = new JsonObject { ["name"] = env.UserName },
        };
        return root.ToJsonString();
    }

    /// <summary>Plain data only; anything else becomes its text.</summary>
    public static JsonNode? Node(object? value) => value switch
    {
        null => null,
        ITainted t => Node(t.Inner),
        JsonNode n => n.DeepClone(),
        JsonElement e => JsonNode.Parse(e.GetRawText()),
        string s => JsonValue.Create(s),
        bool b => JsonValue.Create(b),
        int i => JsonValue.Create(i),
        long l => JsonValue.Create(l),
        double d => double.IsFinite(d) ? JsonValue.Create(d) : null,
        IDictionary dict => new JsonObject(dict.Keys.Cast<object>().Select(k => KeyValuePair.Create(k.ToString()!, Node(dict[k])))),
        IEnumerable<KeyValuePair<string, object?>> pairs => new JsonObject(pairs.Select(p => KeyValuePair.Create(p.Key, Node(p.Value)))),
        IEnumerable list => new JsonArray(list.Cast<object?>().Select(Node).ToArray()),
        _ => JsonValue.Create(value.ToString()),
    };
}
