using System.IO;

namespace NikoDesktop;

/// <summary>A small debug log: kept in memory, and appended to a file only when the program asks for it.</summary>
public static class DebugLog
{
    const int Keep = 200;
    static readonly LinkedList<string> recent = new();
    static readonly object gate = new();

    /// <summary>When set, every line is also appended to this file.</summary>
    public static string? FilePath { get; set; }
    /// <summary>Also raised for every line (used by --run-script to echo to the console).</summary>
    public static event Action<string>? Written;

    public static IReadOnlyList<string> Recent { get { lock (gate) return recent.ToList(); } }

    public static void Write(string line)
    {
        var stamped = $"{DateTime.Now:HH:mm:ss.fff} {line}";
        lock (gate)
        {
            recent.AddLast(stamped);
            if (recent.Count > Keep) recent.RemoveFirst();
            if (FilePath is { } path)
                try { File.AppendAllText(path, stamped + Environment.NewLine); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
        }
        System.Diagnostics.Debug.WriteLine(stamped);
        Written?.Invoke(stamped);
    }
}
