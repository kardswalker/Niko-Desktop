using System.IO;
using System.Text.RegularExpressions;

namespace NikoDesktop;

/// <summary>
/// A sandbox error whose message is safe to show to the code in the sandbox: Chinese, and never containing a real
/// host path (only paths relative to the sandbox root, docs/p2-design.md §4.2 rule 4).
/// </summary>
public class SandboxException(string message) : Exception(message);

/// <summary>The per-compute file budget ran out (§5.5); the compute ends as <c>fs_limit</c>.</summary>
public sealed class SandboxBudgetException(string message) : SandboxException(message);

/// <summary>Where the sandbox lives, its read-only zones, and the path rules of §5.3.</summary>
public sealed class SandboxPaths
{
    public const int MaxSegments = 8, MaxSegmentLength = 64, MaxPathLength = 200;
    public static readonly string[] ReadOnlyZones = ["memory", "scripts"];
    public static readonly string[] Zones = ["files", "memory", "scripts"];

    static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³",
    };
    const string BadChars = "<>:\"|?*\\";

    /// <summary>Temporary files of an atomic write: <c>&lt;name&gt;.tmp-&lt;8 hex&gt;</c> (§5.4).</summary>
    internal static readonly Regex TempName = new(@"\.tmp-[0-9a-f]{8}$", RegexOptions.CultureInvariant);

    /// <summary>The full, normalized root folder, without a trailing separator.</summary>
    public string Root { get; }

    public SandboxPaths(string root) => Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));

    /// <summary>%APPDATA%\NikoDesktop\sandbox, or &lt;NIKO_DATA_DIR&gt;\sandbox.</summary>
    public static string DefaultRoot => Path.Combine(Settings.DataDir, "sandbox");

    /// <summary>Creates the root and the three zone folders when they are missing (§5.1).</summary>
    public void EnsureLayout()
    {
        Directory.CreateDirectory(Root);
        foreach (var zone in Zones) Directory.CreateDirectory(Path.Combine(Root, zone));
    }

    /// <summary>
    /// Checks a relative path against rules 1–3 and returns it normalized ("files/a.txt").
    /// Throws <see cref="SandboxException"/> with a message for the model.
    /// </summary>
    public static string Normalize(string? relative)
    {
        if (relative is null) throw new SandboxException("路径不能为空。");
        var p = relative.Replace('\\', '/');
        while (p.StartsWith("./", StringComparison.Ordinal)) p = p[2..];
        var shown = Show(relative);
        if (p.Length == 0) throw new SandboxException("路径不能为空。");
        if (p.StartsWith('/')) throw new SandboxException($"路径“{shown}”不能以 / 开头：请写相对沙箱根目录的路径，例如 files/a.txt。");
        if (p.Length >= 2 && char.IsAsciiLetter(p[0]) && p[1] == ':') throw new SandboxException($"路径“{shown}”不能带盘符：请写相对沙箱根目录的路径。");
        if (p.Length > MaxPathLength) throw new SandboxException($"路径太长：最多 {MaxPathLength} 个字符。");
        var segments = p.Split('/');
        if (segments.Length > MaxSegments) throw new SandboxException($"路径“{shown}”层数太多：最多 {MaxSegments} 层。");
        foreach (var s in segments) CheckSegment(s, shown);
        return p;
    }

    static void CheckSegment(string s, string shown)
    {
        if (s.Length == 0) throw new SandboxException($"路径“{shown}”里有空的一段（连续的 / 或结尾的 /）。");
        if (s is "." or "..") throw new SandboxException($"路径“{shown}”里不能有 . 或 .. 这样的段。");
        if (s.Length > MaxSegmentLength) throw new SandboxException($"路径“{shown}”里有一段太长：每段最多 {MaxSegmentLength} 个字符。");
        foreach (var c in s)
        {
            if (char.IsControl(c)) throw new SandboxException($"路径“{shown}”里有控制字符。");
            if (BadChars.Contains(c)) throw new SandboxException($"路径“{shown}”里不能有字符 {c}（不能用 < > : \" | ? * \\）。");
        }
        if (s.EndsWith(' ') || s.EndsWith('.')) throw new SandboxException($"路径“{shown}”里的“{s}”不能以空格或 . 结尾。");
        var stem = s.Split('.')[0].TrimEnd(' ');
        if (Reserved.Contains(stem)) throw new SandboxException($"“{s}”是 Windows 的保留名，不能用作文件名。");
    }

    /// <summary>
    /// Rules 1–6: the real path of <paramref name="relative"/> inside the root. <paramref name="forWrite"/> also refuses the
    /// read-only zones and names that look like our temporary files.
    /// </summary>
    public (string Full, string Relative) Resolve(string? relative, bool forWrite)
    {
        var rel = Normalize(relative);
        var full = Path.GetFullPath(Path.Combine(Root, rel.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new SandboxException($"路径“{Show(relative!)}”不在沙箱里。");
        CheckReparse(rel);
        if (forWrite)
        {
            if (IsReadOnly(rel)) throw new SandboxException($"{ZoneOf(rel)}/ 是只读的。");
            if (TempName.IsMatch(rel)) throw new SandboxException($"文件名不能以 .tmp-xxxxxxxx 结尾（这是写入时用的临时文件名）。");
        }
        return (full, rel);
    }

    /// <summary>The root itself (for <c>fs.list()</c> without a folder), after the reparse check on the root.</summary>
    public string ResolveRoot()
    {
        CheckReparse("");
        return Root;
    }

    public static bool IsReadOnly(string normalized) => ReadOnlyZones.Contains(ZoneOf(normalized), StringComparer.OrdinalIgnoreCase);

    static string ZoneOf(string normalized)
    {
        var i = normalized.IndexOf('/');
        return (i < 0 ? normalized : normalized[..i]).ToLowerInvariant();
    }

    /// <summary>
    /// Rule 5: the root and every existing level of the path must not be a symbolic link or junction.
    /// Known limit (§5.3, §10.1): a change between this check and the use is not caught.
    /// </summary>
    void CheckReparse(string rel)
    {
        if (IsReparse(Root)) throw new SandboxException("沙箱根目录是符号链接或目录联接，拒绝访问。");
        if (rel.Length == 0) return;
        var current = Root;
        var walked = "";
        foreach (var segment in rel.Split('/'))
        {
            current = Path.Combine(current, segment);
            walked = walked.Length == 0 ? segment : walked + "/" + segment;
            if (!File.Exists(current) && !Directory.Exists(current)) return;   // nothing below can exist either
            if (IsReparse(current)) throw new SandboxException($"“{walked}”是符号链接或目录联接，拒绝访问。");
        }
    }

    internal static bool IsReparse(string path)
    {
        try { return File.Exists(path) || Directory.Exists(path) ? File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint) : false; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }   // cannot tell: refuse
    }

    /// <summary>The path as the code wrote it, shortened, for messages (it is the code's own text, not a host path).</summary>
    static string Show(string s) => s.Length > 80 ? s[..80] + "…" : s;
}
