using System.Text;

namespace NikoDesktop;

/// <summary>${expression} in text fields; "$${" writes a literal "${" (§4.5).</summary>
public static class Interpolation
{
    /// <summary>A piece of a template. <see cref="Broken"/> marks a "${" that is never closed.</summary>
    public sealed record Part(bool IsExpression, string Text, bool Broken = false);

    public static bool HasExpressions(string text) => Split(text).Any(p => p.IsExpression);

    public static IReadOnlyList<Part> Split(string text)
    {
        var parts = new List<Part>();
        var literal = new StringBuilder();
        var i = 0;
        while (i < text.Length)
        {
            if (text[i] == '$' && i + 2 < text.Length && text[i + 1] == '$' && text[i + 2] == '{')
            {
                literal.Append("${");
                i += 3;
                continue;
            }
            if (text[i] == '$' && i + 1 < text.Length && text[i + 1] == '{')
            {
                var end = Close(text, i + 2);
                if (literal.Length > 0) { parts.Add(new(false, literal.ToString())); literal.Clear(); }
                if (end < 0) { parts.Add(new(true, text[(i + 2)..], Broken: true)); return parts; }
                parts.Add(new(true, text[(i + 2)..end]));
                i = end + 1;
                continue;
            }
            literal.Append(text[i++]);
        }
        if (literal.Length > 0) parts.Add(new(false, literal.ToString()));
        return parts;
    }

    /// <summary>Index of the "}" closing an expression that starts at <paramref name="start"/>, skipping strings and nested braces.</summary>
    static int Close(string s, int start)
    {
        var depth = 0;
        char quote = '\0';
        for (var i = start; i < s.Length; i++)
        {
            var c = s[i];
            if (quote != '\0')
            {
                if (c == '\\') i++;
                else if (c == quote) quote = '\0';
                continue;
            }
            switch (c)
            {
                case '"' or '\'' or '`': quote = c; break;
                case '{': depth++; break;
                case '}' when depth == 0: return i;
                case '}': depth--; break;
            }
        }
        return -1;
    }

    /// <summary>Fills in a template. A failing expression gives an empty string (§4.4).</summary>
    public static string Render(string text, ExprEnv env)
    {
        var b = new StringBuilder();
        foreach (var p in Split(text))
            b.Append(!p.IsExpression ? p.Text : p.Broken ? "" : Expressions.Text(p.Text, env));
        return b.ToString();
    }
}
