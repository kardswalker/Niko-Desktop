using System.IO;
using System.Text.Json;

namespace NikoDesktop;

public sealed record Turn(string Role, string Text);

public sealed class Memory
{
    const int MaxFacts = 60, MaxTurns = 24;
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

    public void Add(string user, string niko, string remember)
    {
        History.Add(new("user", user));
        History.Add(new("assistant", niko));
        if (History.Count > MaxTurns) History.RemoveRange(0, History.Count - MaxTurns);
        remember = remember.Trim();
        if (remember.Length > 0 && !Facts.Contains(remember)) Facts.Add(remember);
        if (Facts.Count > MaxFacts) Facts.RemoveRange(0, Facts.Count - MaxFacts);
        Save();
    }

    public void Save()
    {
        Directory.CreateDirectory(Settings.DataDir);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Settings.Json));
    }
}
