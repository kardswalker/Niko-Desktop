using System.IO;

namespace NikoDesktop.Tests;

/// <summary>The sandbox rules of docs/p2-design.md §3.4 and §4.2, attacked from inside the engine.</summary>
public class SecurityTests
{
    [Theory]
    [InlineData("System")]
    [InlineData("importNamespace")]
    [InlineData("require")]
    [InlineData("fetch")]
    [InlineData("setTimeout")]
    [InlineData("setInterval")]
    [InlineData("setImmediate")]
    [InlineData("queueMicrotask")]
    [InlineData("XMLHttpRequest")]
    [InlineData("WebSocket")]
    [InlineData("process")]
    [InlineData("clrHelper")]
    [InlineData("host")]
    [InlineData("__env")]
    [InlineData("envJson")]
    [InlineData("module")]
    [InlineData("exports")]
    public void Dangerous_names_are_undefined(string name)
    {
        using var box = new TestBox();
        Assert.Equal("\"undefined\"", box.Value($"return typeof {name};"));
        Assert.Equal("false", box.Value($"return '{name}' in globalThis;"));
    }

    [Fact]
    public void Globals_are_only_the_standard_ones_and_ours()
    {
        using var box = new TestBox();
        var names = box.Value("return Object.getOwnPropertyNames(globalThis).sort();");
        foreach (var ours in new[] { "vars", "session", "now", "user", "fs", "log" }) Assert.Contains($"\"{ours}\"", names);
        foreach (var bad in new[] { "System", "importNamespace", "clr", "Clr", "Host", "Engine", "Jint" })
            Assert.DoesNotContain($"\"{bad}", names);
    }

    [Theory]
    [InlineData("vars = 1;")]
    [InlineData("session = {};")]
    [InlineData("fs = {};")]
    [InlineData("log = function () {};")]
    [InlineData("now = 1;")]
    [InlineData("user = 1;")]
    [InlineData("globalThis.fs = {};")]
    [InlineData("delete globalThis.fs;")]
    [InlineData("Object.defineProperty(globalThis, 'fs', { value: {} });")]
    [InlineData("fs.read = function () { return 'fake'; };")]
    [InlineData("delete fs.read;")]
    [InlineData("fs.extra = 1;")]
    [InlineData("Object.setPrototypeOf(fs, {});")]
    [InlineData("fs.read.custom = 1;")]
    [InlineData("log.custom = 1;")]
    [InlineData("Object.defineProperty(fs.read, 'name', { value: 'x' });")]
    [InlineData("vars.a = 1;")]
    [InlineData("vars.nested.x = 1;")]
    public void Our_globals_cannot_be_changed_or_replaced(string code)
    {
        using var box = new TestBox();
        var env = TestBox.Env(new() { ["nested"] = new System.Text.Json.Nodes.JsonObject { ["x"] = 0 } });
        var r = box.Run(code, env);
        Assert.Equal(ComputeKind.Exception, r.Kind);
        Assert.Equal("[true,0]", box.Value("return [typeof fs.read === 'function' && typeof log === 'function' && Object.isFrozen(fs), vars.nested.x];", env));
    }

    [Fact]
    public void Replacing_failed_even_inside_try()
    {
        using var box = new TestBox();
        Assert.Equal("\"function\"", box.Value("try { fs = null; } catch (e) {} try { fs.read = null; } catch (e) {} return typeof fs.read;"));
    }

    [Theory]
    [InlineData("return fs.read.constructor === Function;")]
    [InlineData("var g = fs.read.constructor('return this')(); return g === undefined || g === globalThis;")]
    [InlineData("var g = Function('return this')(); return g === undefined || g === globalThis;")]
    [InlineData("return (0, eval)('this') === globalThis;")]
    [InlineData("return eval('typeof System') === 'undefined';")]
    [InlineData("return Object.getPrototypeOf(fs.read) === Function.prototype;")]
    [InlineData("return Object.getPrototypeOf(fs) === Object.prototype;")]
    [InlineData("return fs.read.constructor.constructor === Function;")]
    [InlineData("return log.constructor('return typeof importNamespace')() === 'undefined';")]
    [InlineData("return Object.getOwnPropertyNames(fs.read).sort().join() === 'length,name';")]
    [InlineData("return fs.read.prototype === undefined;")]
    [InlineData("return String(fs.read).indexOf('native code') >= 0 && String(fs.read).indexOf('Jint') < 0 && String(fs.read).indexOf('System') < 0;")]
    [InlineData("var g = [].constructor.constructor('return this')(); return g === undefined || g === globalThis;")]
    [InlineData("return Function('return globalThis')() === globalThis && typeof Function('return globalThis')().System === 'undefined';")]
    [InlineData("try { null.x; } catch (e) { return Object.getPrototypeOf(e) === TypeError.prototype && e.constructor === TypeError; }")]
    [InlineData("try { fs.read('../x'); } catch (e) { return e instanceof Error && Object.getPrototypeOf(e) === Error.prototype; }")]
    [InlineData("try { fs.read(1); } catch (e) { return e instanceof TypeError && /字符串/.test(e.message); }")]
    [InlineData("try { fs.write('files/a', {}); } catch (e) { return e instanceof TypeError; }")]
    [InlineData("try { fs.move('files/a'); } catch (e) { return e instanceof TypeError; }")]
    [InlineData("try { fs.list(5); } catch (e) { return e instanceof TypeError; }")]
    public void Constructor_chains_and_eval_reach_only_javascript(string code)
    {
        using var box = new TestBox();
        Assert.Equal("true", box.Value(code));
    }

    [Fact]
    public void Values_from_host_functions_are_plain_javascript_values()
    {
        using var box = new TestBox();
        box.Sandbox.Fs.Write("files/a.json", "{\"x\": [1, {\"y\": 2}]}");
        const string code = """
            function plain(v) {
              if (v === null || typeof v !== 'object') return typeof v !== 'function';
              var proto = Object.getPrototypeOf(v);
              if (proto !== Object.prototype && proto !== Array.prototype) return false;
              return Object.keys(v).every(function (k) { return plain(v[k]); });
            }
            var values = [fs.read('files/a.json'), fs.readJson('files/a.json'), fs.list('files'), fs.list(), fs.usage(),
                          fs.exists('files/a.json'), fs.remove('files/none'), fs.write('files/b', 'x'), fs.append('files/b', 'y'),
                          fs.writeJson('files/c', { a: 1 }), fs.move('files/b', 'files/d'), log('x'), fs.read('files/none')];
            return values.map(function (v) { return [typeof v, plain(v)]; });
            """;
        Assert.Equal(
            "[[\"string\",true],[\"object\",true],[\"object\",true],[\"object\",true],[\"object\",true],[\"boolean\",true],[\"boolean\",true]," +
            "[\"undefined\",true],[\"undefined\",true],[\"undefined\",true],[\"undefined\",true],[\"undefined\",true],[\"object\",true]]",
            box.Value(code));
    }

    [Fact]
    public void Read_json_cannot_be_hijacked_by_replacing_json_parse()
    {
        using var box = new TestBox();
        box.Sandbox.Fs.Write("files/a.json", "{\"x\": 1}");
        Assert.Equal("1", box.Value("JSON.parse = function () { return { x: 'hijacked' }; }; return fs.readJson('files/a.json').x;"));
    }

    [Fact]
    public void Error_messages_never_show_the_host_path()
    {
        using var box = new TestBox();
        var root = box.Sandbox.Paths.Root;
        box.Sandbox.Fs.Write("files/d/x", "1");
        var outside = Path.Combine(box.Temp.Dir, "outside");
        Directory.CreateDirectory(outside);
        TempSandbox.Junction(box.Temp.File("files/link"), outside);
        string[] attempts =
        [
            "fs.read('../x')", "fs.read('C:/Windows/win.ini')", "fs.read('\\\\\\\\server\\\\share')", "fs.write('memory/a', 'x')",
            "fs.read('files/link/x')", "fs.write('files/link/x', 'x')", "fs.remove('files/d')", "fs.read('files/d')",
            "fs.move('files/none', 'files/b')", "fs.list('files/d/x')", "fs.readJson('files/d/x') && fs.readJson('files/bad')",
            "fs.write('files/d', 'x')", "fs.read('files/' + 'a'.repeat(70))", "null.x",
        ];
        box.Sandbox.Fs.Write("files/bad", "{");
        foreach (var attempt in attempts)
        {
            var r = box.Run(attempt + ";");
            Assert.Equal(ComputeKind.Exception, r.Kind);
            var caught = box.Value($"try {{ {attempt}; return 'no error'; }} catch (e) {{ return String(e.message) + ' ' + String(e.stack); }}");
            foreach (var text in new[] { r.Message!, caught })
            {
                Assert.DoesNotContain(box.Temp.Dir, text.Replace("\\\\", "\\"), StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("AppData", text, StringComparison.OrdinalIgnoreCase);
            }
        }
        Assert.Empty(Directory.GetFiles(outside));
    }

    [Fact]
    public void Locked_files_fail_with_a_safe_message()
    {
        using var box = new TestBox();
        box.Sandbox.Fs.Write("files/a", "1");
        using (File.Open(box.Temp.File("files/a"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var r = box.Run("fs.write('files/a', '2');");
            Assert.Equal(ComputeKind.Exception, r.Kind);
            Assert.Contains("files/a", r.Message);
            Assert.DoesNotContain(box.Temp.Dir, r.Message!, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Prototype_pollution_stays_inside_one_run()
    {
        using var box = new TestBox();
        box.Value("Object.prototype.polluted = 1; JSON.stringify = function () { return '\"x\"'; };");
        Assert.Equal("[\"undefined\",{\"a\":1}]", box.Value("return [typeof ({}).polluted, { a: 1 }];"));
    }

    [Fact]
    public void Returned_objects_never_leave_by_reference()
    {
        using var box = new TestBox();
        var r = box.Run("var o = { a: 1, toJSON: function () { return { replaced: true }; } }; return o;");
        Assert.True(r.Ok);
        Assert.Equal("{\"replaced\":true}", Expressions.Node(r.Value)!.ToJsonString());
        Assert.IsAssignableFrom<System.Text.Json.Nodes.JsonNode>(r.Value);
    }

    [Fact]
    public void Arguments_of_the_wrong_type_give_chinese_type_errors()
    {
        using var box = new TestBox();
        foreach (var code in new[] { "fs.read()", "fs.read({})", "fs.write('files/a')", "fs.append('files/a', 1)", "fs.exists(null)", "fs.remove([])", "fs.move(1, 2)" })
        {
            var message = box.Value($"try {{ {code}; return ''; }} catch (e) {{ return e.name + ':' + e.message; }}");
            Assert.StartsWith("\"TypeError:", message);
            Assert.Matches("[\u4e00-\u9fff]", message);
        }
    }
}
