using System.IO;
using System.Text.Json;

namespace NikoDesktop;

public sealed record Turn(string Role, string Text);

public sealed class Memory
{
    public const int MaxFacts = 60, MaxTurns = 24;
    public List<string> Facts { get; set; } = [];
    public List<Turn> History { get; set; } = [];

    public static string FilePath => Path.Combine(Settings.DataDir, "memory.json");

    // Read on every use, so edits made by hand take effect at once.
    public static Memory Load()
    {
        if (!File.Exists(FilePath)) return new();
        try { return JsonSerializer.Deserialize<Memory>(File.ReadAllText(FilePath), Settings.Json) ?? new(); }
        catch (JsonException)
        {
            File.Copy(FilePath, FilePath + ".broken", true);   // keep a damaged file instead of silently losing it
            return new();
        }
    }

    /// <summary>One exchange. For script replies <paramref name="niko"/> is the final script as compact JSON (§6.5).</summary>
    public void AddTurn(string user, string niko)
    {
        History.Add(new("user", user));
        History.Add(new("assistant", niko));
        if (History.Count > MaxTurns) History.RemoveRange(0, History.Count - MaxTurns);
    }

    /// <summary>Adds a fact unless it is already known; the oldest go when there are too many.</summary>
    public void AddFact(string fact)
    {
        fact = fact.Trim();
        if (fact.Length > 0 && !Facts.Contains(fact)) Facts.Add(fact);
        if (Facts.Count > MaxFacts) Facts.RemoveRange(0, Facts.Count - MaxFacts);
    }

    public void Add(string user, string niko, string remember)
    {
        AddTurn(user, niko);
        AddFact(remember);
        Save();
    }

    /// <summary>What the <c>remember</c> step does: load, add, save.</summary>
    public static void Remember(string fact)
    {
        var m = Load();
        m.AddFact(fact);
        m.Save();
    }

    public void Save()
    {
        Directory.CreateDirectory(Settings.DataDir);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Settings.Json));
    }
}
