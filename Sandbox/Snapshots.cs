using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NikoDesktop;

public enum SnapshotReason { Daily, Manual, BeforeRestore, BeforeConsolidation }

/// <summary>One backup zip in the snapshot folder.</summary>
public sealed record SnapshotInfo(string Path, string FileName, DateTime Time, SnapshotReason Reason, long Size);

/// <summary>What pruning removed; <see cref="BySize"/> is shown in the sandbox window (§6.3).</summary>
public sealed record PruneResult(int Removed, bool BySize);

/// <summary>
/// Backups of the sandbox (docs/p2-design.md §6): zips outside the sandbox, kept by count and size, restore with a
/// zip-slip check and a folder swap, clearing, and the sandbox revision. Every operation holds the sandbox lock.
/// </summary>
public sealed partial class Snapshots
{
    public const int DefaultKeep = 14;
    public const long DefaultMaxTotalBytes = 500L * 1024 * 1024;

    readonly Sandbox sandbox;
    readonly int keep;
    readonly long maxTotalBytes;

    public string Folder { get; }
    public string StateFile { get; }
    public Func<DateTime> Clock { get; set; } = () => DateTime.Now;
    public static Action<string>? Log { get; set; }

    /// <summary>For tests: runs after the old sandbox was moved aside and before the new one takes its place.</summary>
    internal Action? AfterOldMoved { get; set; }
    /// <summary>For tests: runs while the lock is held during a restore, after the zip was checked.</summary>
    internal Func<Task>? WhileRestoring { get; set; }

    public Snapshots(Sandbox sandbox, string folder, string stateFile, int keep = DefaultKeep, long maxTotalBytes = DefaultMaxTotalBytes)
    {
        this.sandbox = sandbox;
        Folder = System.IO.Path.GetFullPath(folder);
        StateFile = System.IO.Path.GetFullPath(stateFile);
        this.keep = keep;
        this.maxTotalBytes = maxTotalBytes;
    }

    /// <summary>%APPDATA%\NikoDesktop\snapshots and sandbox-state.json, next to (not inside) the sandbox.</summary>
    public static Snapshots ForDefault() =>
        new(Sandbox.Default, System.IO.Path.Combine(Settings.DataDir, "snapshots"), System.IO.Path.Combine(Settings.DataDir, "sandbox-state.json"));

    static readonly Lazy<Snapshots> shared = new(ForDefault, LazyThreadSafetyMode.ExecutionAndPublication);
    public static Snapshots Default => shared.Value;

    // ---- names

    public static string ReasonName(SnapshotReason r) => r switch
    {
        SnapshotReason.Daily => "daily",
        SnapshotReason.Manual => "manual",
        SnapshotReason.BeforeRestore => "before-restore",
        SnapshotReason.BeforeConsolidation => "before-consolidation",
        _ => throw new ArgumentOutOfRangeException(nameof(r)),
    };

    [GeneratedRegex(@"^sandbox-(\d{8})-(\d{6})-(daily|manual|before-restore|before-consolidation)(?:-(\d+))?\.zip$", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();

    /// <summary>All snapshots, newest first. Files that do not follow the naming scheme are ignored.</summary>
    public IReadOnlyList<SnapshotInfo> List()
    {
        if (!Directory.Exists(Folder)) return [];
        var list = new List<SnapshotInfo>();
        foreach (var f in new DirectoryInfo(Folder).EnumerateFiles("sandbox-*.zip"))
        {
            var m = NamePattern().Match(f.Name);
            if (!m.Success || !DateTime.TryParseExact(m.Groups[1].Value + m.Groups[2].Value, "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)) continue;
            var reason = m.Groups[3].Value switch
            {
                "daily" => SnapshotReason.Daily,
                "manual" => SnapshotReason.Manual,
                "before-restore" => SnapshotReason.BeforeRestore,
                _ => SnapshotReason.BeforeConsolidation,
            };
            var n = m.Groups[4].Success ? int.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture) : 0;
            list.Add(new(f.FullName, f.Name, time.AddTicks(n), reason, f.Length));   // the counter keeps the order within a second
        }
        return list.OrderByDescending(s => s.Time).ThenByDescending(s => s.FileName, StringComparer.Ordinal).ToList();
    }

    public long TotalBytes => List().Sum(s => s.Size);

    /// <summary>Whether a daily snapshot of <paramref name="day"/> exists (§6.2: judged by the files, not by a stored date).</summary>
    public bool HasDaily(DateTime day) => List().Any(s => s.Reason == SnapshotReason.Daily && s.Time.Date == day.Date);

    /// <summary>The last pruning removed snapshots because the folder was over its size limit.</summary>
    public bool LastPruneBySize { get; private set; }

    // ---- creating

    /// <summary>Takes the lock, then <see cref="CreateLocked"/>. Null when a daily snapshot was skipped.</summary>
    public async Task<SnapshotInfo?> CreateAsync(SnapshotReason reason, CancellationToken ct = default)
    {
        using (await sandbox.Lock.AcquireAsync(ct).ConfigureAwait(false))
            return await Task.Run(() => CreateLocked(reason), CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Creates today's daily snapshot when there is none yet and the sandbox has files (§6.2).</summary>
    public async Task<SnapshotInfo?> DailyIfNeededAsync(CancellationToken ct = default)
    {
        if (HasDaily(Clock())) return null;
        using (await sandbox.Lock.AcquireAsync(ct).ConfigureAwait(false))
            return await Task.Run(() => HasDaily(Clock()) ? null : CreateLocked(SnapshotReason.Daily), CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>The caller holds the lock. All files of the sandbox, by relative path, without temporary files; then pruning.</summary>
    internal SnapshotInfo? CreateLocked(SnapshotReason reason)
    {
        var files = SandboxFiles().ToList();
        if (reason == SnapshotReason.Daily && files.Count == 0) return null;
        Directory.CreateDirectory(Folder);
        var now = Clock();
        var stem = $"sandbox-{now:yyyyMMdd-HHmmss}-{ReasonName(reason)}";
        var name = stem + ".zip";
        for (var n = 2; File.Exists(System.IO.Path.Combine(Folder, name)); n++) name = $"{stem}-{n}.zip";
        var path = System.IO.Path.Combine(Folder, name);
        var tmp = path + ".tmp-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
        try
        {
            using (var zip = ZipFile.Open(tmp, ZipArchiveMode.Create))
                foreach (var (full, rel) in files)
                {
                    try { zip.CreateEntryFromFile(full, rel, CompressionLevel.Optimal); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log?.Invoke($"快照跳过了 {rel}：{e.Message}"); }
                }
            File.Move(tmp, path);
        }
        catch
        {
            try { File.Delete(tmp); } catch (Exception) { }
            throw;
        }
        Log?.Invoke($"已创建快照 {name}");
        Prune();
        return List().FirstOrDefault(s => s.FileName == name);
    }

    IEnumerable<(string Full, string Relative)> SandboxFiles()
    {
        var root = sandbox.Paths.Root;
        if (!Directory.Exists(root) || SandboxPaths.IsReparse(root)) yield break;
        foreach (var f in new DirectoryInfo(root).EnumerateFiles("*", SandboxFs.Walk))
        {
            if (SandboxPaths.TempName.IsMatch(f.Name)) continue;
            yield return (f.FullName, System.IO.Path.GetRelativePath(root, f.FullName).Replace('\\', '/'));
        }
    }

    /// <summary>
    /// §6.3: at most <c>keep</c> snapshots, oldest removed first; the newest before-restore snapshot is always kept and not
    /// counted; then the oldest go until the folder is under its size limit.
    /// </summary>
    public PruneResult Prune()
    {
        var all = List();
        var protectedOne = all.FirstOrDefault(s => s.Reason == SnapshotReason.BeforeRestore);
        var counted = all.Where(s => s != protectedOne).ToList();   // newest first
        var removed = 0;
        foreach (var old in counted.Skip(keep)) removed += Delete(old) ? 1 : 0;
        var kept = counted.Take(keep).ToList();
        var total = kept.Sum(s => s.Size) + (protectedOne?.Size ?? 0);
        var bySize = false;
        for (var i = kept.Count - 1; i >= 0 && total > maxTotalBytes; i--)
        {
            if (Delete(kept[i])) { removed++; bySize = true; }
            total -= kept[i].Size;
        }
        LastPruneBySize = bySize;
        if (removed > 0) Log?.Invoke($"清理了 {removed} 份旧快照{(bySize ? "（快照文件夹超过大小上限）" : "")}");
        return new(removed, bySize);
    }

    static bool Delete(SnapshotInfo s)
    {
        try { File.Delete(s.Path); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log?.Invoke($"删除快照 {s.FileName} 失败：{e.Message}"); return false; }
    }

    // ---- restoring and clearing

    /// <summary>
    /// §6.4 steps 3–7 (the caller has cancelled running scripts and closed the box): lock, before-restore snapshot, check the
    /// zip, unpack it beside the sandbox, swap the folders, revision + 1, count again. On any failure the sandbox is unchanged.
    /// </summary>
    public async Task RestoreAsync(SnapshotInfo snapshot, CancellationToken ct = default)
    {
        using (await sandbox.Lock.AcquireAsync(ct).ConfigureAwait(false))
        {
            await Task.Run(() => CreateLocked(SnapshotReason.BeforeRestore), CancellationToken.None).ConfigureAwait(false);
            var staging = await Task.Run(() => Unpack(snapshot.Path), CancellationToken.None).ConfigureAwait(false);
            try
            {
                if (WhileRestoring is { } wait) await wait().ConfigureAwait(false);
                await Task.Run(() => Swap(staging), CancellationToken.None).ConfigureAwait(false);
            }
            finally { TryDelete(staging); }
        }
    }

    /// <summary>§6.5: like a restore, but the new sandbox is empty apart from the three zone folders.</summary>
    public async Task ClearAsync(CancellationToken ct = default)
    {
        using (await sandbox.Lock.AcquireAsync(ct).ConfigureAwait(false))
            await Task.Run(() =>
            {
                CreateLocked(SnapshotReason.BeforeRestore);
                var staging = Sibling("clear");
                try
                {
                    Directory.CreateDirectory(staging);
                    Swap(staging);
                }
                finally { TryDelete(staging); }
            }, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// Checks every entry before anything is written (zip-slip, path rules, quotas), then unpacks into a fresh folder beside
    /// the sandbox, counting the bytes actually written. Throws <see cref="SandboxException"/> when the zip is refused.
    /// </summary>
    internal string Unpack(string zipPath)
    {
        var quota = sandbox.Fs.Quota;
        using var zip = ZipFile.OpenRead(zipPath);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<(ZipArchiveEntry Entry, string Relative)>();
        long declared = 0;
        foreach (var entry in zip.Entries)
        {
            var name = entry.FullName.Replace('\\', '/');
            var isDir = name.EndsWith('/');
            if (isDir) name = name.TrimEnd('/');
            if (name.Length == 0) continue;
            string rel;
            try { rel = SandboxPaths.Normalize(name); }
            catch (SandboxException e) { throw new SandboxException($"快照里有不允许的路径：{e.Message}"); }
            if (isDir) continue;
            if (SandboxPaths.TempName.IsMatch(rel)) continue;
            if (!seen.Add(rel)) throw new SandboxException($"快照里有重复的文件“{rel}”。");
            if (entry.Length > quota.MaxFileBytes) throw new SandboxException($"快照里的“{rel}”超过单个文件的上限。");
            declared += entry.Length;
            files.Add((entry, rel));
        }
        if (files.Count > quota.MaxFiles) throw new SandboxException("快照里的文件数超过沙箱的上限。");
        if (declared > quota.MaxBytes) throw new SandboxException("快照的内容超过沙箱的空间上限。");

        var staging = Sibling("restore");
        Directory.CreateDirectory(staging);
        var stagingPrefix = staging + System.IO.Path.DirectorySeparatorChar;
        long written = 0;
        try
        {
            foreach (var (entry, rel) in files)
            {
                var target = System.IO.Path.GetFullPath(System.IO.Path.Combine(staging, rel.Replace('/', System.IO.Path.DirectorySeparatorChar)));
                if (!target.StartsWith(stagingPrefix, StringComparison.OrdinalIgnoreCase)) throw new SandboxException($"快照里的“{rel}”会写到沙箱之外。");
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(target)!);
                using var input = entry.Open();
                using var output = File.Create(target);
                var buffer = new byte[81920];
                long size = 0;
                int n;
                while ((n = input.Read(buffer, 0, buffer.Length)) > 0)   // do not trust the declared sizes alone
                {
                    size += n;
                    written += n;
                    if (size > quota.MaxFileBytes || written > quota.MaxBytes) throw new SandboxException("快照解压后的内容超过沙箱的上限。");
                    output.Write(buffer, 0, n);
                }
            }
        }
        catch
        {
            TryDelete(staging);
            throw;
        }
        return staging;
    }

    /// <summary>
    /// Old sandbox aside, new one in its place, old one deleted; if the second move fails the old folder comes back.
    /// Then the revision goes up and the usage is counted again.
    /// </summary>
    void Swap(string staging)
    {
        var root = sandbox.Paths.Root;
        if (SandboxPaths.IsReparse(root)) throw new SandboxException("沙箱根目录是符号链接或目录联接，不能回滚。");
        foreach (var zone in SandboxPaths.Zones) Directory.CreateDirectory(System.IO.Path.Combine(staging, zone));
        var old = Sibling("old");
        var hadRoot = Directory.Exists(root);
        if (hadRoot) Directory.Move(root, old);
        try
        {
            AfterOldMoved?.Invoke();
            Directory.Move(staging, root);
        }
        catch
        {
            if (hadRoot && !Directory.Exists(root))
                try { Directory.Move(old, root); }
                catch (Exception e) { Log?.Invoke("回滚失败后恢复旧沙箱也失败了：" + e.Message); }
            throw;
        }
        if (hadRoot) TryDelete(old);
        BumpRevision();
        sandbox.Fs.Recount();
        Log?.Invoke("沙箱已替换，版本号 " + Revision);
    }

    string Sibling(string what) =>
        $"{sandbox.Paths.Root}.{what}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant()}";

    static void TryDelete(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log?.Invoke($"删除临时目录失败：{e.Message}"); }
    }

    // ---- revision (§6.6)

    /// <summary>Goes up by one on every restore and clear; P3 compares it before and after consolidating.</summary>
    public int Revision
    {
        get
        {
            try { return JsonNode.Parse(File.ReadAllText(StateFile))?["revision"]?.GetValue<int>() ?? 0; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException) { return 0; }
        }
    }

    void BumpRevision()
    {
        var next = Revision + 1;
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(StateFile)!);
        var tmp = StateFile + ".tmp";
        File.WriteAllText(tmp, new JsonObject { ["revision"] = next }.ToJsonString());
        File.Move(tmp, StateFile, overwrite: true);
    }
}
