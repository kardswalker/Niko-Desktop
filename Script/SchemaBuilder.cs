using System.Text.Json.Nodes;

namespace NikoDesktop;

/// <summary>
/// JSON Schema for Claude structured output (§6.7). The validator stays the final judge; the schema only raises the chance
/// that the first answer passes.
/// <para>
/// Decision (§10.1): Claude structured outputs support <c>$ref</c>/<c>$defs</c>, <c>anyOf</c> and <c>enum</c> but not recursive
/// schemas, nor <c>minLength</c>/<c>maxLength</c> or numeric bounds. So the recursive variant is ruled out and the schema is
/// <b>expanded</b>: one definition per nesting level (steps1 … steps4), each level referring only to the next one, and the
/// deepest level without structural steps. Lengths and ranges are left to the validator. If the API still rejects the schema,
/// Brain falls back to sending no schema (prompt + validator only).
/// </para>
/// </summary>
public static class SchemaBuilder
{
    public enum Mode { Expanded, None }

    public static JsonObject Build(Tier tier)
    {
        var defs = new JsonObject
        {
            ["face"] = new JsonObject { ["type"] = "string", ["enum"] = Strings(Faces.Names) },
        };
        for (var level = 1; level <= ScriptValidator.MaxDepth; level++)
            defs[$"steps{level}"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["anyOf"] = Variants(tier, level) } };

        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["v"] = new JsonObject { ["type"] = "integer", ["enum"] = new JsonArray(1) },
                ["steps"] = Ref("steps1"),
            },
            ["required"] = Strings(["v", "steps"]),
            ["additionalProperties"] = false,
            ["$defs"] = defs,
        };
    }

    /// <summary>The {face, text} answer of ai_say (§6.4).</summary>
    public static JsonObject AiSay() => Object(new()
    {
        ["face"] = new JsonObject { ["type"] = "string", ["enum"] = Strings(Faces.Names) },
        ["text"] = new JsonObject { ["type"] = "string" },
    }, "face", "text");

    static JsonArray Variants(Tier tier, int level)
    {
        var full = tier == Tier.Full;
        var deeper = level < ScriptValidator.MaxDepth;
        var next = $"steps{level + 1}";
        var list = new JsonArray();
        void Add(string name, JsonNode arg, Dictionary<string, JsonNode>? siblings = null, params string[] requiredSiblings)
        {
            var props = new Dictionary<string, JsonNode> { [name] = arg };
            if (siblings is not null) foreach (var (k, v) in siblings) props[k] = v;
            if (full)
            {
                props["when"] = new JsonObject { ["type"] = "string" };
                props["into"] = new JsonObject { ["type"] = "string" };
            }
            list.Add(Object(props, [name, .. requiredSiblings]));
        }

        Add("say", Object(new() { ["text"] = Str(), ["face"] = Ref("face") }, "text"));
        Add("face", Ref("face"));
        Add("emote", new JsonObject { ["type"] = "string", ["enum"] = Strings(StepNames.Emotes) });
        Add("move", new JsonObject
        {
            ["anyOf"] = new JsonArray(
                new JsonObject { ["type"] = "string", ["enum"] = Strings(StepNames.MoveTargets) },
                Object(new() { ["x"] = Num(), ["y"] = Num() }, "x", "y")),
        });
        Add("turn", new JsonObject { ["type"] = "string", ["enum"] = Strings(["down", "left", "right", "up"]) });
        Add("sound", Str());
        Add("wait", Num());
        Add("remember", Str());
        Add("close_dialog", True());
        Add("stop", True());
        if (deeper)
        {
            var option = Object(new() { ["label"] = Str(), ["do"] = Ref(next) }, "label", "do");
            Add("choice", new JsonObject { ["type"] = "array", ["items"] = option },
                new() { ["timeout"] = Num(), ["on_timeout"] = Ref(next) });
        }
        if (!full) return list;

        Add("ask", Str());
        Add("wait_for", new JsonObject { ["type"] = "string", ["enum"] = Strings(["click"]) }, new() { ["timeout"] = Num() });
        Add("set_session", Object(new()
        {
            ["key"] = Str(),
            ["value"] = new JsonObject { ["anyOf"] = new JsonArray(Str(), Num(), new JsonObject { ["type"] = "boolean" }) },
        }, "key", "value"));
        Add("compute", Str());   // p2-design.md §7.4: a JavaScript function body
        if (deeper)
        {
            Add("if", Str(), new() { ["then"] = Ref(next), ["else"] = Ref(next) }, "then");
            Add("repeat", new JsonObject { ["type"] = "integer" }, new() { ["do"] = Ref(next) }, "do");
        }
        return list;
    }

    static JsonObject Object(Dictionary<string, JsonNode> props, params string[] required) => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject(props.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)p.Value))),
        ["required"] = Strings(required),
        ["additionalProperties"] = false,
    };

    static JsonObject Ref(string name) => new() { ["$ref"] = $"#/$defs/{name}" };
    static JsonObject Str() => new() { ["type"] = "string" };
    static JsonObject Num() => new() { ["type"] = "number" };
    static JsonObject True() => new() { ["type"] = "boolean", ["enum"] = new JsonArray(true) };
    static JsonArray Strings(IEnumerable<string> items) => new(items.Select(i => (JsonNode)JsonValue.Create(i)!).ToArray());
}
