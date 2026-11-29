using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Unicode;

namespace NikoDesktop;

/// <summary>Sandbox-wide quotas (§5.5); smaller values are used in tests.</summary>
public sealed record SandboxQuota(long MaxBytes = 50L * 1024 * 1024, int MaxFiles = 2000, long MaxFileBytes = 1024 * 1024)
{
    public static readonly SandboxQuota Default = new();
}

/// <summary>
/// The file budget of one compute (§5.5). Once exceeded it stays exceeded: every later file call fails too, and the
/// compute ends as <c>fs_limit</c> even when the code caught the error.
/// </summary>
public sealed class FsBudget(int maxOps = FsBudget.DefaultOps, long maxBytes = FsBudget.DefaultBytes)
{
    public const int DefaultOps = 200;
    public const long DefaultBytes = 2L * 1024 * 1024;
    public int MaxOps { get; } = maxOps;
    public long MaxBytes { get; } = maxBytes;
    public int Ops { get; private set; }
    public long Bytes { get; private set; }
    public bool Exceeded { get; private set; }

    internal void Op()
    {
        if (Exceeded) throw new SandboxBudgetException("本次 compute 的文件操作预算已经用完。");
        if (++Ops > MaxOps) Fail($"本次 compute 的文件操作超过 {MaxOps} 次。");
    }

    internal void Write(long bytes)
    {
        if (Bytes + bytes > MaxBytes) Fail($"本次 compute 写入的内容超过 {MaxBytes / 1024 / 1024} MB。");
        Bytes += bytes;
    }

    void Fail(string message)
    {
        Exceeded = true;
        throw new SandboxBudgetException(message);
    }
}

/// <summary>Usage of the whole sandbox, as <c>fs.usage()</c> and the sandbox window show it.</summary>
public sealed record SandboxUsage(long Bytes, int Files, long MaxBytes, int MaxFiles);

/// <summary>
/// The virtual file system behind <c>fs</c> (§5): text only, relative paths, quotas, read-only zones, atomic writes.
/// Every error is a <see cref="SandboxException"/> whose message names sandbox paths only. No WPF, no Jint.
/// </summary>
public sealed class SandboxFs
{
    static readonly UTF8Encoding Utf8 = new(false);
    static readonly JsonSerializerOptions CompactJson = new() { Encoder = JavaScriptEncoder.Create(UnicodeRanges.All) };

    readonly object gate = new();
    long bytes;
    int files;

    public SandboxPaths Paths { get; }
    public SandboxQuota Quota { get; }

    /// <summary>For tests: runs after the temporary file is written and before it replaces the target.</summary>
    internal Action<string>? BeforeCommit { get; set; }

    /// <summary>Creates the layout, removes temporary files left by a crash, and counts the usage once (§5.4, §5.5).</summary>
    public SandboxFs(SandboxPaths paths, SandboxQuota? quota = null)
    {
        Paths = paths;
        Quota = quota ?? SandboxQuota.Default;
        paths.EnsureLayout();
        CleanTemporaryFiles();
        Recount();
    }

    public SandboxUsage Usage { get { lock (gate) return new(bytes, files, Quota.MaxBytes, Quota.MaxFiles); } }

    /// <summary>Counts files and bytes on disk again (after a restore, or when the window opens).</summary>
    public void Recount()
    {
        long b = 0;
        var n = 0;
        if (Directory.Exists(Paths.Root) && !SandboxPaths.IsReparse(Paths.Root))
            foreach (var f in new DirectoryInfo(Paths.Root).EnumerateFiles("*", Walk))
            {
                if (SandboxPaths.TempName.IsMatch(f.Name)) continue;
                b += f.Length;
                n++;
            }
        lock (gate) { bytes = b; files = n; }
    }

    /// <summary>Recursive, without following links or junctions, hidden files included.</summary>
    internal static readonly EnumerationOptions Walk = new()
    {
        RecurseSubdirectories = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        IgnoreInaccessible = true,
    };

    void CleanTemporaryFiles()
    {
        if (SandboxPaths.IsReparse(Paths.Root)) return;
        foreach (var f in new DirectoryInfo(Paths.Root).EnumerateFiles("*.tmp-*", Walk))
            if (SandboxPaths.TempName.IsMatch(f.Name))
                try { f.Delete(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    // ---- reading

    /// <summary>The text of a file, or null when there is no such file.</summary>
    public string? Read(string? path, FsBudget? budget = null)
    {
        budget?.Op();
        var (full, rel) = Paths.Resolve(path, forWrite: false);
        return ReadText(full, rel);
    }

    /// <summary>The file parsed as JSON and written back compactly (the engine parses that string), or null when missing.</summary>
    public string? ReadJson(string? path, FsBudget? budget = null)
    {
        budget?.Op();
        var (full, rel) = Paths.Resolve(path, forWrite: false);
        if (ReadText(full, rel) is not { } text) return null;
        try { return JsonNode.Parse(text) is { } node ? node.ToJsonString(CompactJson) : "null"; }
        catch (JsonException) { throw new SandboxException($"“{rel}”不是合法的 JSON。"); }
    }

    string? ReadText(string full, string rel)
    {
        if (Directory.Exists(full)) throw new SandboxException($"“{rel}”是目录，不是文件。");
        if (!File.Exists(full)) return null;
        try
        {
            if (new FileInfo(full).Length > Quota.MaxFileBytes) throw new SandboxException($"“{rel}”太大了，最多读取 {Quota.MaxFileBytes / 1024} KB。");
            return File.ReadAllText(full, Encoding.UTF8);   // accepts a BOM, saves without one
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new SandboxException($"读取“{rel}”失败。"); }
    }

    public bool Exists(string? path, FsBudget? budget = null)
    {
        budget?.Op();
        var (full, _) = Paths.Resolve(path, forWrite: false);
        return File.Exists(full) || Directory.Exists(full);
    }

    /// <summary>A JSON array of {name, type, size, modified}; null when the folder does not exist. Null or "" means the root.</summary>
    public string? List(string? dir, FsBudget? budget = null)
    {
        budget?.Op();
        string full, rel;
        var trimmed = dir?.Replace('\\', '/').TrimEnd('/');
        if (trimmed is null or "" or ".") { full = Paths.ResolveRoot(); rel = ""; }
        else (full, rel) = Paths.Resolve(trimmed, forWrite: false);
        if (File.Exists(full)) throw new SandboxException($"“{rel}”是文件，不是目录。");
        if (!Directory.Exists(full)) return null;
        var list = new JsonArray();
        try
        {
            foreach (var e in new DirectoryInfo(full).EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true })
                         .OrderBy(e => e.Name, StringComparer.Ordinal))
            {
                if (e is FileInfo && SandboxPaths.TempName.IsMatch(e.Name)) continue;
                list.Add(new JsonObject
                {
                    ["name"] = e.Name,
                    ["type"] = e is DirectoryInfo ? "dir" : "file",
                    ["size"] = e is FileInfo fi ? fi.Length : 0,
                    ["modified"] = new DateTimeOffset(e.LastWriteTime).ToString("yyyy-MM-dd'T'HH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture),
                });
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new SandboxException($"列出“{rel}”失败。"); }
        return list.ToJsonString(CompactJson);
    }

    // ---- writing

    public void Write(string? path, string text, FsBudget? budget = null)
    {
        budget?.Op();
        var (full, rel) = Paths.Resolve(path, forWrite: true);
        Commit(full, rel, Utf8.GetBytes(text), budget);
    }

    public void Append(string? path, string text, FsBudget? budget = null)
    {
        budget?.Op();
        var (full, rel) = Paths.Resolve(path, forWrite: true);
        var old = ReadText(full, rel) ?? "";
        Commit(full, rel, Utf8.GetBytes(old + text), budget);   // read, join, write back atomically (§5.4)
    }

    /// <summary>Quota and budget checks, then a temporary file in the same folder that replaces the target.</summary>
    void Commit(string full, string rel, byte[] content, FsBudget? budget)
    {
        if (Directory.Exists(full)) throw new SandboxException($"“{rel}”是目录，不能写入。");
        if (content.Length > Quota.MaxFileBytes) throw new SandboxException($"“{rel}”太大了：单个文件最多 {Quota.MaxFileBytes / 1024} KB。");
        var existing = File.Exists(full);
        var oldSize = existing ? new FileInfo(full).Length : 0;
        lock (gate)
        {
            if (!existing && files + 1 > Quota.MaxFiles) throw new SandboxException($"沙箱里的文件太多了：最多 {Quota.MaxFiles} 个。");
            if (bytes - oldSize + content.Length > Quota.MaxBytes) throw new SandboxException("沙箱空间不足。");
        }
        budget?.Write(content.Length);

        var dir = Path.GetDirectoryName(full)!;
        var tmp = Path.Combine(dir, Path.GetFileName(full) + ".tmp-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant());
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(tmp, content);
            BeforeCommit?.Invoke(rel);
            if (File.Exists(full)) File.Replace(tmp, full, null, ignoreMetadataErrors: true);
            else File.Move(tmp, full);
        }
        catch (Exception e) when (e is not SandboxException)
        {
            try { File.Delete(tmp); } catch (Exception) { }
            throw new SandboxException($"写入“{rel}”失败。");
        }
        lock (gate)
        {
            bytes += content.Length - oldSize;
            if (!existing) files++;
        }
    }

    /// <summary>Removes a file or an empty folder; false when there was nothing to remove.</summary>
    public bool Remove(string? path, FsBudget? budget = null)
    {
        budget?.Op();
        var (full, rel) = Paths.Resolve(path, forWrite: true);
        if (SandboxPaths.Zones.Contains(rel, StringComparer.OrdinalIgnoreCase)) throw new SandboxException($"不能删除 {rel.ToLowerInvariant()}/ 目录本身。");
        try
        {
            if (File.Exists(full))
            {
                var size = new FileInfo(full).Length;
                File.Delete(full);
                lock (gate) { bytes -= size; files--; }
                return true;
            }
            if (Directory.Exists(full))
            {
                if (Directory.EnumerateFileSystemEntries(full).Any()) throw new SandboxException($"“{rel}”不是空目录，只能删除空目录。");
                Directory.Delete(full);
                return true;
            }
            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new SandboxException($"删除“{rel}”失败。"); }
    }

    /// <summary>Moves or renames a file; the target must not exist.</summary>
    public void Move(string? from, string? to, FsBudget? budget = null)
    {
        budget?.Op();
        var (src, srcRel) = Paths.Resolve(from, forWrite: true);
        var (dst, dstRel) = Paths.Resolve(to, forWrite: true);
        if (Directory.Exists(src)) throw new SandboxException($"“{srcRel}”是目录：fs.move 只能移动文件。");
        if (!File.Exists(src)) throw new SandboxException($"“{srcRel}”不存在。");
        var sameFile = string.Equals(src, dst, StringComparison.OrdinalIgnoreCase);
        if (!sameFile && (File.Exists(dst) || Directory.Exists(dst))) throw new SandboxException($"“{dstRel}”已经存在。");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Move(src, dst);   // also a case-only rename of the same file
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new SandboxException($"把“{srcRel}”移动到“{dstRel}”失败。"); }
    }

    public SandboxUsage UsageFor(FsBudget? budget)
    {
        budget?.Op();
        return Usage;
    }
}
