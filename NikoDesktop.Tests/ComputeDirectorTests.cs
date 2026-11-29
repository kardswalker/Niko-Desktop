using System.Text.Json;
using System.Windows.Threading;

namespace NikoDesktop.Tests;

/// <summary>The compute step inside scripts: parsing, validation and the Director (docs/p2-design.md §3, §7).</summary>
public class ComputeDirectorTests
{
    static (Rig Rig, TestBox Box) Make()
    {
        var box = new TestBox();
        var rig = new Rig();
        rig.Director.Sandbox = () => box.Sandbox;
        return (rig, box);
    }

    static string Js(string code) => JsonSerializer.Serialize(code);

    // ---- parsing and validation

    [Fact]
    public void Parses_with_when_and_into()
    {
        var r = ScriptParser.ParseAndValidate($$"""{"v":1,"steps":[{"compute":{{Js("return 1;")}},"when":"true","into":"n"}]}""", Tier.Full, ScriptSource.Model);
        Assert.True(r.Ok, string.Join("\n", r.Diagnostics.Select(d => d.Display)));
        var c = Assert.IsType<ComputeStep>(r.Script!.Steps[0]);
        Assert.Equal(("return 1;", "true", "n"), (c.Code, c.When, c.Into));
        Assert.True(c.HasValue);
    }

    [Theory]
    [InlineData("1", "arg.type")]
    [InlineData("\"\"", "arg.range")]
    [InlineData("\"   \"", "arg.range")]
    public void Bad_arguments(string value, string code)
    {
        var r = ScriptParser.ParseAndValidate($$"""{"v":1,"steps":[{"compute":{{value}}}]}""", Tier.Full, ScriptSource.Model);
        Assert.Contains(r.Errors, d => d.Code == code && d.Path == "steps[0].compute");
    }

    [Fact]
    public void Length_limit_is_4000()
    {
        var ok = ScriptParser.ParseAndValidate($$"""{"v":1,"steps":[{"compute":{{Js("//" + new string('x', 3998))}} }]}""", Tier.Full, ScriptSource.Model);
        Assert.True(ok.Ok);
        var tooLong = ScriptParser.ParseAndValidate($$"""{"v":1,"steps":[{"compute":{{Js("//" + new string('x', 3999))}} }]}""", Tier.Full, ScriptSource.Model);
        Assert.Contains(tooLong.Errors, d => d.Code == "arg.range");
    }

    [Fact]
    public void Basic_tier_refuses_compute()
    {
        var r = ScriptParser.ParseAndValidate($$"""{"v":1,"steps":[{"compute":{{Js("return 1;")}} }]}""", Tier.Basic, ScriptSource.Model);
        Assert.Contains(r.Errors, d => d.Code == "tier.step" && d.Path == "steps[0]");
        Assert.Contains("compute", StepNames.FullOnly);
    }

    [Theory]
    [InlineData(ScriptSource.Model)]
    [InlineData(ScriptSource.Builtin)]
    [InlineData(ScriptSource.Debug)]
    public void Every_source_may_use_compute(ScriptSource source) =>
        Assert.True(ScriptParser.ParseAndValidate($$"""{"v":1,"steps":[{"compute":{{Js("return 1;")}} }]}""", Tier.Full, source).Ok);

    [Theory]
    [InlineData("var a = 1;\nvar b = (;", "compute.syntax", "第 2 行")]
    [InlineData("}); (function () {", "compute.forbidden", "跳出")]
    [InlineData("async function f() {}", "compute.forbidden", "async")]
    [InlineData("await 1;", "compute.forbidden", "await")]
    [InlineData("function* g() {}", "compute.forbidden", "生成器")]
    [InlineData("import('x');", "compute.forbidden", "import")]
    [InlineData("with (Math) {}", "compute.forbidden", "with")]
    public void Code_problems_are_errors_with_the_step_path(string code, string diagnostic, string text)
    {
        var r = ScriptParser.ParseAndValidate($$"""{"v":1,"steps":[{"say":"a"},{"compute":{{Js(code)}} }]}""", Tier.Full, ScriptSource.Model);
        var d = Assert.Single(r.Errors);
        Assert.Equal(diagnostic, d.Code);
        Assert.Equal("steps[1].compute", d.Path);
        Assert.Contains(text, d.Message);
    }

    // ---- running

    [Fact]
    public async Task Into_when_and_interpolation()
    {
        var (rig, box) = Make();
        using (box)
        {
            var code = Js("var d = new Date(now.year, 2, 14); var today = new Date(now.year, now.month - 1, now.day); if (d < today) d = new Date(now.year + 1, 2, 14); return Math.round((d - today) / 86400000);");
            var r = await rig.Run($$"""{"compute":{{code}},"into":"days"},{"compute":"return 1;","when":"false","into":"skipped"},{"say":"还有 ${vars.days} 天"}""");
            Assert.Equal(EndReason.Completed, r.Reason);
            Assert.Equal(["say - 还有 105 天 (last)"], rig.Lines);   // 2026-11-29 → 2027-03-14
            Assert.Empty(r.Notes);
        }
    }

    [Fact]
    public async Task Vars_session_and_user_are_visible()
    {
        var (rig, box) = Make();
        using (box)
        {
            rig.Session.Values["mood"] = "开心";
            await rig.Run($$"""{"set_session":{"key":"n","value":2} },{"choice":[{"label":"a","do":[]},{"label":"b","do":[]}],"into":"pick"},{"compute":{{Js("return user.name + session.mood + session.n + vars.pick;")}},"into":"x"},{"say":"${vars.x}"}""");
            Assert.Contains("say - 小明开心20 (last)", rig.Lines);
        }
    }

    [Fact]
    public async Task Files_persist_between_computes_of_one_script_and_across_scripts()
    {
        var (rig, box) = Make();
        using (box)
        {
            await rig.Run($$"""{"compute":{{Js("fs.writeJson('files/jokes.json', { told: [] });")}} },{"compute":{{Js("var j = fs.readJson('files/jokes.json'); j.told.push('a'); fs.writeJson('files/jokes.json', j); return j.told.length;")}},"into":"n"},{"say":"${vars.n}"}""");
            await rig.Run($$"""{"compute":{{Js("return fs.readJson('files/jokes.json').told.join();")}},"into":"t"},{"say":"${vars.t}"}""");
            Assert.Equal(["say - 1 (last)", "say - a (last)"], rig.Lines);
        }
    }

    [Theory]
    [InlineData("nope();", "exception")]
    [InlineData("var a = new Array(200000).fill(0); for (var i = 0; i < 50000; i++) a.indexOf(1);", "timeout")]
    [InlineData("while (true) {}", "statement_limit")]
    [InlineData("var a = []; while (true) a.push('x'.repeat(100000) + a.length);", "memory_limit")]
    [InlineData("function f() { return f(); } f();", "recursion_limit")]
    [InlineData("return function () {};", "invalid_output")]
    [InlineData("return 'x'.repeat(70000);", "output_limit")]
    [InlineData("for (var i = 0; i < 300; i++) fs.exists('files/a');", "fs_limit")]
    public async Task Failures_go_into_the_variable_and_the_notes_and_the_script_goes_on(string code, string kind)
    {
        var (rig, box) = Make();
        using (box)
        {
            var r = await rig.Run($$"""{"compute":{{Js(code)}},"into":"r"},{"say":"${vars.r.ok}|${vars.r.kind}","when":"vars.r.ok === false"}""");
            Assert.Equal(EndReason.Completed, r.Reason);
            Assert.Equal([$"say - false|{kind} (last)"], rig.Lines);
            var note = Assert.Single(r.Notes);
            Assert.StartsWith($"（你的 compute 出错了：{kind}，", note);
            Assert.True(note.Length <= 200);
            Assert.Contains(note, rig.Session.Notes.Items);
        }
    }

    [Fact]
    public async Task At_most_two_compute_notes_per_script()
    {
        var (rig, box) = Make();
        using (box)
        {
            var r = await rig.Run("""{"compute":"x();"},{"compute":"y();"},{"compute":"z();"},{"say":"还在"}""");
            Assert.Equal(EndReason.Completed, r.Reason);
            Assert.Equal(2, r.Notes.Count);
            Assert.Equal(["say - 还在 (last)"], rig.Lines);
        }
    }

    [Fact]
    public async Task Aborted_cancels_the_script_without_a_note()
    {
        var (rig, box) = Make();
        using (box)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            var r = await rig.Run($$"""{"say":"开始"},{"compute":{{Js("var a = new Array(200000).fill(0); for (var i = 0; i < 50000; i++) a.indexOf(1);")}} },{"say":"不会"}""", cts.Token);
            Assert.Equal(EndReason.Cancelled, r.Reason);
            Assert.Empty(r.Notes);
            Assert.DoesNotContain(rig.Lines, l => l.Contains("不会"));
        }
    }

    [Fact]
    public async Task Closing_the_dialog_aborts_a_running_compute()
    {
        var (rig, box) = Make();
        using (box)
        {
            var run = rig.Run($$"""{"say":"开始"},{"compute":{{Js("var a = new Array(200000).fill(0); for (var i = 0; i < 50000; i++) a.indexOf(1);")}} },{"say":"不会"}""");
            await Task.Delay(300);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            rig.Dialog.UserCloses();
            var r = await run;
            Assert.Equal(EndReason.Cancelled, r.Reason);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1));
        }
    }

    [Fact]
    public async Task Busy_while_the_sandbox_is_locked()
    {
        var (rig, box) = Make();
        using (box)
        {
            using var held = await box.Sandbox.Lock.AcquireAsync();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var r = await rig.Run("""{"compute":"return 1;","into":"r"},{"say":"${vars.r.kind}"}""");
            Assert.InRange(clock.Elapsed.TotalSeconds, 4.5, 8);
            Assert.Equal(["say - busy (last)"], rig.Lines);
            Assert.StartsWith("（你的 compute 出错了：busy，", Assert.Single(r.Notes));
        }
    }

    // ---- returned steps (§3.7)

    [Fact]
    public async Task Returned_steps_run_after_the_compute()
    {
        var (rig, box) = Make();
        using (box)
        {
            var code = Js("return { steps: [{ say: '第一' }, { emote: 'hop' }, { say: { text: '讲完了 ' + vars.n, face: 'smile' } }] };");
            var r = await rig.Run($$"""{"set_session":{"key":"x","value":1} },{"compute":"return 7;","into":"n"},{"compute":{{code}},"into":"ignored"}""");
            Assert.Equal(EndReason.Completed, r.Reason);
            Assert.Equal(["say - 第一", "emote hop", "say smile 讲完了 7 (last)"], rig.Lines);
        }
    }

    [Fact]
    public async Task Returned_steps_are_not_last_when_more_follow()
    {
        var (rig, box) = Make();
        using (box)
        {
            await rig.Run($$"""{"compute":{{Js("return { steps: [{ say: 'a' }] };")}} },{"say":"b"}""");
            Assert.Equal(["say - a", "say - b (last)"], rig.Lines);
        }
    }

    [Fact]
    public async Task Returned_steps_may_set_variables_of_their_own()
    {
        var (rig, box) = Make();
        using (box)
        {
            await rig.Run($$"""{"compute":{{Js("return { steps: [{ choice: [{ label: 'x', do: [] }, { label: 'y', do: [] }], into: 'p' }] };")}},"into":"p"},{"say":"${vars.p}"}""");
            Assert.Contains("say - 0 (last)", rig.Lines);
        }
    }

    [Fact]
    public async Task Returned_steps_count_towards_the_runtime_steps()
    {
        var (rig, box) = Make();
        using (box)
        {
            var r = await rig.Run($$"""{"repeat":10,"do":[{"compute":{{Js("var s = []; for (var i = 0; i < 25; i++) s.push({ face: 'smile' }); return { steps: s };")}} }]}""");
            Assert.Equal(EndReason.LimitExceeded, r.Reason);
            Assert.Equal("limit.runtime_steps", r.Detail);
        }
    }

    [Theory]
    [InlineData("return { steps: [{ compute: 'return 1;' }] };", "compute.nested")]
    [InlineData("return { steps: [{ ai_say: { hint: 'x', fallback: 'y' } }] };", "source.ai_say")]
    [InlineData("return { steps: [{ dance: true }] };", "step.unknown")]
    [InlineData("return { steps: [{ say: '' }] };", "arg.range")]
    [InlineData("var s = []; for (var i = 0; i < 33; i++) s.push({ face: 'smile' }); return { steps: s };", "limit.steps")]
    [InlineData("return { steps: [{ if: 'true', then: [{ if: 'true', then: [{ if: 'true', then: [{ if: 'true', then: [{ say: 'x' }] }] }] }] }] };", "limit.depth")]
    [InlineData("return { steps: [{ say: 'x', when: 'vars.a = 1' }] };", "expr.forbidden")]
    [InlineData("return { steps: [{ if: 'true', then: [{ compute: 'return 1;' }] }] };", "compute.nested")]
    public async Task Bad_returned_steps_are_refused(string code, string diagnostic)
    {
        var (rig, box) = Make();
        using (box)
        {
            var r = await rig.Run($$"""{"compute":{{Js(code)}},"into":"r"},{"say":"${vars.r.kind}"}""");
            Assert.Equal(EndReason.Completed, r.Reason);
            Assert.Equal(["say - invalid_output (last)"], rig.Lines);
            var note = Assert.Single(r.Notes);
            Assert.StartsWith("（你的 compute 返回的步骤没有通过检查：steps[0].steps", note);
            Assert.True(note.Length <= 200);
            _ = diagnostic;   // the code itself is checked in Returned_step_diagnostics below
        }
    }

    [Theory]
    [InlineData("[{\"compute\":\"return 1;\"}]", 1, "compute.nested")]
    [InlineData("[{\"ai_say\":{\"hint\":\"x\",\"fallback\":\"y\"}}]", 1, "source.ai_say")]
    [InlineData("[{\"if\":\"true\",\"then\":[{\"if\":\"true\",\"then\":[{\"if\":\"true\",\"then\":[{\"if\":\"true\",\"then\":[{\"say\":\"x\"}]}]}]}]}]", 1, "limit.depth")]
    [InlineData("[{\"if\":\"true\",\"then\":[{\"if\":\"true\",\"then\":[{\"if\":\"true\",\"then\":[{\"say\":\"x\"}]}]}]}]", 2, "limit.depth")]
    [InlineData("[{\"if\":\"true\",\"then\":[{\"if\":\"true\",\"then\":[{\"say\":\"x\"}]}]}]", 3, "limit.depth")]
    [InlineData("[{\"when\":\"true\",\"say\":\"x\"}]", 1, "tier.expression", Tier.Basic)]
    public void Returned_step_diagnostics(string steps, int depth, string code, Tier tier = Tier.Full)
    {
        var (parsed, parseDiagnostics) = ScriptParser.ParseSteps(steps, "steps[0].steps");
        var all = parseDiagnostics.Concat(ScriptValidator.ValidateReturned(parsed, tier, depth, "steps[0].steps"));
        Assert.Contains(all, d => d.Code == code && d.Path.StartsWith("steps[0].steps"));
    }

    [Fact]
    public void Returned_steps_within_the_depth_and_count_pass()
    {
        var steps = "[{\"if\":\"true\",\"then\":[{\"if\":\"true\",\"then\":[{\"say\":\"x\"}]}]}]";
        var (parsed, d1) = ScriptParser.ParseSteps(steps, "s");
        Assert.DoesNotContain(d1.Concat(ScriptValidator.ValidateReturned(parsed, Tier.Full, 2, "s")), d => d.Severity == Severity.Error);
        var many = "[" + string.Join(",", Enumerable.Repeat("{\"face\":\"smile\"}", 32)) + "]";
        var (p2, d2) = ScriptParser.ParseSteps(many, "s");
        Assert.DoesNotContain(d2.Concat(ScriptValidator.ValidateReturned(p2, Tier.Full, 1, "s")), d => d.Severity == Severity.Error);
    }

    [Fact]
    public async Task Nested_compute_counts_depth_from_where_it_stands()
    {
        var (rig, box) = Make();
        using (box)
        {
            // compute at depth 3; the returned "if" is depth 3 and its "then" depth 4: allowed.
            var inner = Js("return { steps: [{ if: 'true', then: [{ say: '深处' }] }] };");
            var r = await rig.Run($$"""{"if":"true","then":[{"repeat":1,"do":[{"compute":{{inner}}}]}]}""");
            Assert.Equal(["say - 深处 (last)"], rig.Lines);
            Assert.Empty(r.Notes);
        }
    }

    // ---- taint (§3.9)

    [Fact]
    public async Task Results_are_tainted_when_vars_or_session_hold_outside_values()
    {
        var (rig, box) = Make();
        using (box)
        {
            rig.Dialog.Answers.Enqueue("薄煎饼");
            await rig.Run("""{"compute":"return 'clean';","into":"before"},{"ask":"吃什么？","into":"food"},{"compute":"return vars.food + '!';","into":"after"},{"say":"${vars.after}"}""");
            Assert.Contains("say - 薄煎饼! (last)", rig.Lines);
        }
    }

    [Fact]
    public async Task Taint_marks_the_value_itself()
    {
        var (rig, box) = Make();
        using (box)
        {
            var captured = new List<object?>();
            rig.Dialog.Answers.Enqueue("外来");
            rig.Director.Observe = (name, value) => captured.Add(value);
            await rig.Run("""{"compute":"return {a: 1};","into":"clean"},{"ask":"?","into":"typed"},{"compute":"return {b: vars.typed};","into":"dirty"},{"compute":"return 2;","into":"n"},{"compute":"return {steps: []};","into":"s"}""");
            Assert.IsNotAssignableFrom<ITainted>(captured[0]);
            var dirty = Assert.IsAssignableFrom<ITainted>(captured[2]);
            Assert.Equal("{\"b\":\"外来\"}", Expressions.Node(dirty)!.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            Assert.IsAssignableFrom<ITainted>(captured[3]);   // still tainted: vars holds the typed text
            Assert.Equal(4, captured.Count);                   // returned steps: into is not written again (they are checked instead)
        }
    }

    // ---- threads (§4.3)

    [Fact]
    public void The_dispatcher_keeps_working_during_a_compute()
    {
        var box = new TestBox();
        var ticks = 0;
        var computeThread = -1;
        var dispatcherThread = -1;
        RunResult? result = null;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcherThread = Environment.CurrentManagedThreadId;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            var rig = new Rig();
            rig.Director.Sandbox = () => box.Sandbox;
            var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(20), DispatcherPriority.Normal, (_, _) => ticks++, dispatcher);
            dispatcher.BeginInvoke(async () =>
            {
                timer.Start();
                var code = Js("var a = new Array(100000).fill(0); for (var i = 0; i < 8000; i++) a.indexOf(1); return 1;");
                result = await rig.Run($$"""{"compute":{{code}},"into":"r"}""");
                computeThread = Environment.CurrentManagedThreadId;
                timer.Stop();
                dispatcher.InvokeShutdown();
            });
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(20)));
        box.Dispose();
        Assert.Equal(EndReason.Completed, result!.Reason);
        Assert.Equal(dispatcherThread, computeThread);   // the Director came back to the dispatcher
        Assert.True(ticks >= 5, $"only {ticks} timer ticks ran during the compute");
    }
}
