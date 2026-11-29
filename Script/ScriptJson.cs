using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Unicode;

namespace NikoDesktop;

/// <summary>Syntax tree → JSON, in the same format the parser reads (used for history, --ask and degraded replies).</summary>
public static class ScriptJson
{
    static readonly JsonSerializerOptions Compact = new() { Encoder = JavaScriptEncoder.Create(UnicodeRanges.All) };
    static readonly JsonSerializerOptions Indented = new() { Encoder = JavaScriptEncoder.Create(UnicodeRanges.All), WriteIndented = true };

    public static string Write(Script script, bool indented = false) => ToNode(script).ToJsonString(indented ? Indented : Compact);

    public static JsonObject ToNode(Script script) => new()
    {
        ["v"] = 1,
        ["steps"] = Block(script.Steps),
    };

    static JsonArray Block(IReadOnlyList<Step> steps) => new(steps.Select(s => (JsonNode)Step(s)).ToArray());

    static JsonObject Step(Step step)
    {
        var o = new JsonObject();
        switch (step)
        {
            case SayStep s:
                o["say"] = s.Face is null ? s.Text : new JsonObject { ["text"] = s.Text, ["face"] = s.Face };
                break;
            case FaceStep f: o["face"] = f.Face; break;
            case MoveStep m:
                o["move"] = m.Target switch
                {
                    NamedTarget n => n.Name,
                    RatioTarget r => new JsonObject { ["x"] = r.X, ["y"] = r.Y },
                    _ => null,
                };
                break;
            case TurnStep t: o["turn"] = t.Direction.ToString().ToLowerInvariant(); break;
            case EmoteStep e: o["emote"] = e.Emote; break;
            case SoundStep snd: o["sound"] = snd.Sound; break;
            case WaitStep w: o["wait"] = w.Seconds; break;
            case WaitForStep wf: o["wait_for"] = wf.Event; o["timeout"] = wf.Timeout; break;
            case ChoiceStep c:
                o["choice"] = new JsonArray(c.Options.Select(op => (JsonNode)new JsonObject { ["label"] = op.Label, ["do"] = Block(op.Do) }).ToArray());
                o["timeout"] = c.Timeout;
                if (c.OnTimeout is { } ot) o["on_timeout"] = Block(ot);
                break;
            case AskStep a: o["ask"] = a.Prompt; break;
            case IfStep i:
                o["if"] = i.Condition;
                o["then"] = Block(i.Then);
                if (i.Else is { } e2) o["else"] = Block(e2);
                break;
            case RepeatStep r: o["repeat"] = r.Count; o["do"] = Block(r.Do); break;
            case StopStep: o["stop"] = true; break;
            case RememberStep rem: o["remember"] = rem.Text; break;
            case CloseDialogStep: o["close_dialog"] = true; break;
            case SetSessionStep ss: o["set_session"] = new JsonObject { ["key"] = ss.Key, ["value"] = JsonNode.Parse(ss.Value.GetRawText()) }; break;
            case ComputeStep c: o["compute"] = c.Code; break;
            case AiSayStep ai:
                var a2 = new JsonObject { ["hint"] = ai.Hint, ["fallback"] = ai.Fallback };
                if (ai.Face is not null) a2["face"] = ai.Face;
                o["ai_say"] = a2;
                break;
        }
        if (step.When is not null) o["when"] = step.When;
        if (step.Into is not null) o["into"] = step.Into;
        return o;
    }

    /// <summary>One say step, for code that builds a script by hand.</summary>
    public static SayStep Say(int index, string text, string? face) =>
        new($"steps[{index.ToString(CultureInfo.InvariantCulture)}]", null, null, text, face);
}
