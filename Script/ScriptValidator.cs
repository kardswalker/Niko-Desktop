namespace NikoDesktop;

/// <summary>Tier, source and static limits (§3.7, §4.3). Built-in and debug scripts are checked as full tier.</summary>
public static class ScriptValidator
{
    public const int MaxSteps = 64, MaxDepth = 4, MaxReturnedSteps = 32;

    public static IReadOnlyList<Diagnostic> Validate(Script script, Tier tier, ScriptSource source) =>
        Validate(script.Steps, tier, source, 1, MaxSteps, "steps").Items;

    /// <summary>
    /// The steps a compute returned (docs/p2-design.md §3.7): checked as if the model wrote them, in the current tier;
    /// no compute (and no ai_say, as for any model script), at most 32 steps, and their depth counts from the depth of the
    /// compute step (<paramref name="depth"/>, top level = 1), still at most 4 in total.
    /// </summary>
    public static IReadOnlyList<Diagnostic> ValidateReturned(IReadOnlyList<Step> steps, Tier tier, int depth, string path)
    {
        var bag = Validate(steps, tier, ScriptSource.Model, depth, MaxReturnedSteps, path);
        foreach (var (step, _) in ScriptWalk.All(steps))
            if (step is ComputeStep)
                bag.Error("compute.nested", step.Path, "compute 返回的步骤里不能再有 \"compute\"。");
        return bag.Items;
    }

    static DiagnosticBag Validate(IReadOnlyList<Step> steps, Tier tier, ScriptSource source, int depth, int maxSteps, string path)
    {
        var bag = new DiagnosticBag();
        if (source != ScriptSource.Model) tier = Tier.Full;
        var all = ScriptWalk.All(steps, depth).ToList();

        if (all.Count > maxSteps)
            bag.Error("limit.steps", path, $"步骤太多：一共 {all.Count} 步（含嵌套），最多 {maxSteps} 步。");
        if (all.FirstOrDefault(x => x.Depth > MaxDepth) is { Step: { } deep })
            bag.Error("limit.depth", deep.Path, $"嵌套太深：最多 {MaxDepth} 层。");

        foreach (var (step, _) in all)
        {
            if (tier == Tier.Basic)
            {
                if (step.When is not null) bag.Error("tier.expression", $"{step.Path}.when", "当前模型能力是基础档，不能使用 \"when\"。");
                if (step is IfStep) bag.Error("tier.expression", step.Path, "当前模型能力是基础档，不能使用 \"if\"。");
                if (StepNames.FullOnly.Contains(step.Name)) bag.Error("tier.step", step.Path, $"当前模型能力是基础档，不能使用 \"{step.Name}\"。");
                foreach (var (p, text) in Texts(step))
                    if (Interpolation.HasExpressions(text))
                        bag.Error("tier.expression", p, "当前模型能力是基础档，不能使用 ${} 插值。");
            }
            if (step is AiSayStep && source == ScriptSource.Model)
                bag.Error("source.ai_say", step.Path, "\"ai_say\" 只能用在内置脚本里，请直接用 \"say\" 写出台词。");
            if (step.Into is not null && !step.HasValue)
                bag.Warn("into.useless", $"{step.Path}.into", $"\"{step.Name}\" 没有返回值，\"into\" 不会写入任何东西。");

            if (tier == Tier.Full)
            {
                if (step.When is { } w) Check(bag, $"{step.Path}.when", w);
                if (step is IfStep i) Check(bag, $"{step.Path}.if", i.Condition);
                foreach (var (p, text) in Texts(step)) CheckTemplate(bag, p, text);
                if (step is ComputeStep c && SandboxEngine.Check(c.Code) is { } d) bag.Add(d with { Path = $"{c.Path}.compute" });
            }
        }

        Unreachable(bag, steps);
        foreach (var (step, _) in all)
            foreach (var (_, block) in step.Blocks())
                Unreachable(bag, block);
        return bag;
    }

    static void Unreachable(DiagnosticBag bag, IReadOnlyList<Step> block)
    {
        for (var i = 0; i < block.Count - 1; i++)
            if (block[i] is StopStep or CloseDialogStep && block[i].When is null)
            {
                bag.Warn("step.unreachable", block[i + 1].Path, $"前面的 \"{block[i].Name}\" 会结束脚本，后面的步骤不会执行。");
                return;
            }
    }

    /// <summary>The text fields that support ${} interpolation (§4.5).</summary>
    public static IEnumerable<(string Path, string Text)> Texts(Step step)
    {
        switch (step)
        {
            case SayStep s: yield return ($"{s.Path}.say.text", s.Text); break;
            case AskStep a: yield return ($"{a.Path}.ask", a.Prompt); break;
            case AiSayStep ai: yield return ($"{ai.Path}.ai_say.fallback", ai.Fallback); break;
            case ChoiceStep c:
                for (var i = 0; i < c.Options.Count; i++) yield return ($"{c.Path}.choice[{i}].label", c.Options[i].Label);
                break;
        }
    }

    static void Check(DiagnosticBag bag, string path, string expression)
    {
        if (Expressions.Check(expression) is { } d) bag.Add(d with { Path = path });
    }

    static void CheckTemplate(DiagnosticBag bag, string path, string text)
    {
        foreach (var part in Interpolation.Split(text))
        {
            if (part.Broken) bag.Error("expr.syntax", path, "“${” 没有对应的 “}”。要写字面的 ${ 请用 $${。");
            else if (part.IsExpression) Check(bag, path, part.Text);
        }
    }
}
