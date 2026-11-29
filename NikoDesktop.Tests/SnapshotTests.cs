using System.IO;
using System.IO.Compression;

namespace NikoDesktop.Tests;

public sealed class SnapRig : IDisposable
{
    public TestBox Box { get; }
    public Snapshots Snaps { get; }
    public DateTime Now { get; set; } = new(2026, 11, 29, 10, 0, 0);
    public string Folder => Snaps.Folder;
    public SandboxFs Fs => Box.Sandbox.Fs;

    public SnapRig(int keep = Snapshots.DefaultKeep, long maxTotal = Snapshots.DefaultMaxTotalBytes, SandboxQuota? quota = null)
    {
        Box = new TestBox(quota);
        Snaps = new Snapshots(Box.Sandbox, Path.Combine(Box.Temp.Dir, "snapshots"), Path.Combine(Box.Temp.Dir, "sandbox-state.json"), keep, maxTotal)
        {
            Clock = () => Now,
        };
    }

    public SnapshotInfo Make(SnapshotReason reason = SnapshotReason.Manual)
    {
        var s = Snaps.CreateAsync(reason).GetAwaiter().GetResult();
        Now = Now.AddMinutes(1);
        return s!;
    }

    public string Zip(params (string Name, string Content)[] entries)
    {
        Directory.CreateDirectory(Folder);
        var path = Path.Combine(Folder, $"sandbox-{Now:yyyyMMdd-HHmmss}-manual.zip");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
            foreach (var (name, content) in entries)
            {
                var e = zip.CreateEntry(name);
                using var w = new StreamWriter(e.Open());
                w.Write(content);
            }
        Now = Now.AddMinutes(1);
        return path;
    }

    /// <summary>Staging or old folders beside the sandbox ("sandbox.restore-…", "sandbox.old-…").</summary>
    public List<string> Leftovers() =>
        Directory.GetDirectories(Box.Temp.Dir).Select(Path.GetFileName).Where(n => n!.StartsWith("sandbox.", StringComparison.Ordinal)).ToList()!;

    public SnapshotInfo Info(string path) => Snaps.List().Single(s => s.Path == path);

    /// <summary>Relative path → content of every file in the sandbox.</summary>
    public Dictionary<string, string> Contents() =>
        Directory.GetFiles(Box.Temp.Root, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(Box.Temp.Root, f).Replace('\\', '/'), File.ReadAllText);

    public void Dispose() => Box.Dispose();
}

public class SnapshotTests
{
    [Fact]
    public void Create_holds_every_file_by_relative_path_but_no_temporary_files()
    {
        using var rig = new SnapRig();
        rig.Fs.Write("files/a.txt", "a");
        rig.Fs.Write("files/sub/b.json", "{}");
        rig.Fs.Write("top.txt", "t");
        File.WriteAllText(rig.Box.Temp.File("memory/m.json"), "m");
        File.WriteAllText(rig.Box.Temp.File("files/a.txt.tmp-0123abcd"), "half");
        var s = rig.Make();
        Assert.Matches(@"^sandbox-20261129-100000-manual\.zip$", s.FileName);
        Assert.Equal(SnapshotReason.Manual, s.Reason);
        Assert.Equal(new DateTime(2026, 11, 29, 10, 0, 0), s.Time);
        Assert.False(s.Path.StartsWith(rig.Box.Sandbox.Paths.Root, StringComparison.OrdinalIgnoreCase));   // outside the sandbox
        using var zip = ZipFile.OpenRead(s.Path);
        Assert.Equal(["files/a.txt", "files/sub/b.json", "memory/m.json", "top.txt"], zip.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal));
        Assert.Empty(Directory.GetFiles(rig.Folder, "*.tmp-*"));
    }

    [Fact]
    public async Task Names_for_every_reason_and_within_one_second()
    {
        using var rig = new SnapRig();
        rig.Fs.Write("files/a", "a");
        foreach (var r in Enum.GetValues<SnapshotReason>())
        {
            var s = (await rig.Snaps.CreateAsync(r))!;
            Assert.EndsWith($"-{Snapshots.ReasonName(r)}.zip", s.FileName);
            Assert.Equal(r, s.Reason);
        }
        var again = (await rig.Snaps.CreateAsync(SnapshotReason.Manual))!;
        Assert.Equal("sandbox-20261129-100000-manual-2.zip", again.FileName);
        Assert.Equal(again.FileName, rig.Snaps.List()[0].FileName);   // newest first
        Assert.Equal(5, rig.Snaps.List().Count);
        File.WriteAllText(Path.Combine(rig.Folder, "notes.txt"), "not a snapshot");
        File.WriteAllText(Path.Combine(rig.Folder, "sandbox-bad-name.zip"), "x");
        Assert.Equal(5, rig.Snaps.List().Count);
    }

    [Fact]
    public async Task Daily_is_skipped_for_an_empty_sandbox_and_made_once_a_day()
    {
        using var rig = new SnapRig();
        Assert.Null(await rig.Snaps.DailyIfNeededAsync());
        Assert.Empty(rig.Snaps.List());
        rig.Fs.Write("files/a", "a");
        Assert.False(rig.Snaps.HasDaily(rig.Now));
        Assert.NotNull(await rig.Snaps.DailyIfNeededAsync());
        Assert.True(rig.Snaps.HasDaily(rig.Now));
        rig.Now = rig.Now.AddHours(5);
        Assert.Null(await rig.Snaps.DailyIfNeededAsync());
        rig.Make(SnapshotReason.Manual);
        rig.Now = new DateTime(2026, 11, 30, 0, 5, 0);
        Assert.False(rig.Snaps.HasDaily(rig.Now));
        Assert.NotNull(await rig.Snaps.DailyIfNeededAsync());
        Assert.Equal(2, rig.Snaps.List().Count(s => s.Reason == SnapshotReason.Daily));
        // A manual snapshot made today does not count as the daily one.
        rig.Now = new DateTime(2026, 12, 1, 9, 0, 0);
        rig.Make(SnapshotReason.Manual);
        Assert.False(rig.Snaps.HasDaily(rig.Now));
    }

    [Fact]
    public void Keeps_fourteen_oldest_removed_first()
    {
        using var rig = new SnapRig();
        rig.Fs.Write("files/a", "a");
        var made = Enumerable.Range(0, 20).Select(_ => rig.Make()).ToList();
        var left = rig.Snaps.List();
        Assert.Equal(14, left.Count);
        Assert.Equal(made.Skip(6).Select(s => s.FileName).Reverse(), left.Select(s => s.FileName));
    }

    [Fact]
    public void The_newest_before_restore_is_kept_and_not_counted()
    {
        using var rig = new SnapRig();
        rig.Fs.Write("files/a", "a");
        var oldRestore = rig.Make(SnapshotReason.BeforeRestore);
        var newRestore = rig.Make(SnapshotReason.BeforeRestore);
        for (var i = 0; i < 16; i++) rig.Make(SnapshotReason.Daily);
        var left = rig.Snaps.List();
        Assert.Equal(15, left.Count);
        Assert.Contains(left, s => s.FileName == newRestore.FileName);
        Assert.DoesNotContain(left, s => s.FileName == oldRestore.FileName);
        Assert.Equal(14, left.Count(s => s.Reason == SnapshotReason.Daily));
    }

    [Fact]
    public void Total_size_limit_removes_the_oldest()
    {
        using var probe = new SnapRig();
        probe.Fs.Write("files/a", new string('x', 1000) + Guid.NewGuid());
        var size = probe.Make().Size;

        using var rig = new SnapRig(maxTotal: size * 3 + size / 2);
        rig.Fs.Write("files/a", new string('x', 1000) + Guid.NewGuid());
        var made = Enumerable.Range(0, 5).Select(_ => rig.Make()).ToList();
        var left = rig.Snaps.List();
        Assert.Equal(3, left.Count);
        Assert.Equal(made.Skip(2).Select(s => s.FileName).Reverse(), left.Select(s => s.FileName));
        Assert.True(rig.Snaps.LastPruneBySize);
        Assert.True(rig.Snaps.TotalBytes <= size * 3 + size / 2);
    }

    [Fact]
    public void Defaults_match_the_design()
    {
        Assert.Equal(14, Snapshots.DefaultKeep);
        Assert.Equal(500L * 1024 * 1024, Snapshots.DefaultMaxTotalBytes);
        var d = Snapshots.ForDefault();
        Assert.Equal(Path.Combine(Settings.DataDir, "snapshots"), d.Folder);
        Assert.Equal(Path.Combine(Settings.DataDir, "sandbox-state.json"), d.StateFile);
    }

    // ---- restore (§6.4)

    [Fact]
    public async Task Restore_brings_back_the_old_content_and_can_be_undone()
    {
        using var rig = new SnapRig();
        rig.Fs.Write("files/a.txt", "old");
        rig.Fs.Write("files/keep/b.txt", "b");
        var before = rig.Make();
        rig.Fs.Write("files/a.txt", "new");
        rig.Fs.Write("files/test.txt", "added later");
        rig.Fs.Remove("files/keep/b.txt");
        Assert.Equal(0, rig.Snaps.Revision);

        await rig.Snaps.RestoreAsync(before);
        Assert.Equal(new Dictionary<string, string> { ["files/a.txt"] = "old", ["files/keep/b.txt"] = "b" }, rig.Contents());
        foreach (var zone in SandboxPaths.Zones) Assert.True(Directory.Exists(rig.Box.Temp.File(zone)));
        Assert.Equal(1, rig.Snaps.Revision);
        Assert.Equal(2, rig.Fs.Usage.Files);
        Assert.Equal(4, rig.Fs.Usage.Bytes);

        var undo = rig.Snaps.List().First(s => s.Reason == SnapshotReason.BeforeRestore);
        rig.Now = rig.Now.AddMinutes(1);
        await rig.Snaps.RestoreAsync(undo);
        Assert.Equal(new Dictionary<string, string> { ["files/a.txt"] = "new", ["files/test.txt"] = "added later" }, rig.Contents());
        Assert.Equal(2, rig.Snaps.Revision);
        Assert.Empty(rig.Leftovers());   // no staging or old folders left
        Assert.Equal("{\"revision\":2}", File.ReadAllText(rig.Snaps.StateFile));
    }

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("..\\evil.txt")]
    [InlineData("files/../../evil.txt")]
    [InlineData("files\\..\\..\\evil.txt")]
    [InlineData("/evil.txt")]
    [InlineData("\\evil.txt")]
    [InlineData("C:/evil.txt")]
    [InlineData("C:evil.txt")]
    [InlineData("\\\\server\\share\\evil.txt")]
    [InlineData("files/CON")]
    [InlineData("files/a:b")]
    [InlineData("files/./a")]
    public async Task Malicious_paths_are_refused_and_the_sandbox_stays_as_it_was(string evil)
    {
        using var rig = new SnapRig();
        rig.Fs.Write("files/current.txt", "current");
        var zip = rig.Info(rig.Zip(("files/fine.txt", "fine"), (evil, "evil")));
        var e = await Assert.ThrowsAsync<SandboxException>(() => rig.Snaps.RestoreAsync(zip));
        Assert.DoesNotContain(rig.Box.Temp.Dir, e.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(new Dictionary<string, string> { ["files/current.txt"] = "current" }, rig.Contents());
        Assert.Empty(Directory.GetFiles(rig.Box.Temp.Dir, "evil.txt", SearchOption.AllDirectories));
        Assert.False(File.Exists(Path.Combine(Path.GetPathRoot(rig.Box.Temp.Dir)!, "evil.txt")) && File.ReadAllText(Path.Combine(Path.GetPathRoot(rig.Box.Temp.Dir)!, "evil.txt")) == "evil");
        Assert.Equal(0, rig.Snaps.Revision);
        Assert.Empty(rig.Leftovers());
    }

    [Fact]
    public async Task Zips_over_the_quota_or_with_duplicates_are_refused()
    {
        using var rig = new SnapRig(quota: new SandboxQuota(MaxBytes: 100, MaxFiles: 3, MaxFileBytes: 40));
        rig.Fs.Write("files/current.txt", "current");
        foreach (var zip in new[]
                 {
                     rig.Zip(("files/big", new string('x', 41))),
                     rig.Zip(("files/a", new string('x', 40)), ("files/b", new string('x', 40)), ("files/c", new string('x', 40))),
                     rig.Zip(("a", "1"), ("b", "2"), ("c", "3"), ("d", "4")),
                     rig.Zip(("files/a.txt", "1"), ("FILES/A.TXT", "2")),
                 })
            await Assert.ThrowsAsync<SandboxException>(() => rig.Snaps.RestoreAsync(rig.Info(zip)));
        Assert.Equal(new Dictionary<string, string> { ["files/current.txt"] = "current" }, rig.Contents());
        Assert.Equal(0, rig.Snaps.Revision);
    }

    [Fact]
    public async Task Directory_entries_and_temporary_files_in_a_zip_are_fine()
    {
        using var rig = new SnapRig();
        var zip = rig.Info(rig.Zip(("files/", ""), ("files/empty/", ""), ("files/a.txt", "a"), ("files/a.txt.tmp-0123abcd", "half")));
        await rig.Snaps.RestoreAsync(zip);
        Assert.Equal(new Dictionary<string, string> { ["files/a.txt"] = "a" }, rig.Contents());
    }

    [Fact]
    public async Task A_failure_in_the_middle_puts_the_old_sandbox_back()
    {
        using var rig = new SnapRig();
        rig.Fs.Write("files/a.txt", "old");
        var snap = rig.Make();
        rig.Fs.Write("files/a.txt", "current");
        rig.Snaps.AfterOldMoved = () => throw new IOException("disk full");
        await Assert.ThrowsAsync<IOException>(() => rig.Snaps.RestoreAsync(snap));
        Assert.Equal(new Dictionary<string, string> { ["files/a.txt"] = "current" }, rig.Contents());
        Assert.Equal(0, rig.Snaps.Revision);
        Assert.Empty(rig.Leftovers());
        rig.Snaps.AfterOldMoved = null;
        await rig.Snaps.RestoreAsync(snap);
        Assert.Equal("old", rig.Fs.Read("files/a.txt"));
    }

    [Fact]
    public async Task Compute_is_busy_during_a_restore()
    {
        using var rig = new SnapRig();
        rig.Fs.Write("files/a.txt", "old");
        var snap = rig.Make();
        ComputeResult? during = null;
        rig.Snaps.WhileRestoring = async () =>
            during = await SandboxEngine.RunAsync(rig.Box.Sandbox, "return fs.read('files/a.txt');", TestBox.Env(), CancellationToken.None, TimeSpan.FromMilliseconds(200));
        await rig.Snaps.RestoreAsync(snap);
        Assert.Equal(ComputeKind.Busy, during!.Kind);
        Assert.Equal("old", rig.Box.Run("return fs.read('files/a.txt');").Value);
    }

    [Fact]
    public async Task Clear_keeps_the_zone_folders_and_can_be_undone()
    {
        using var rig = new SnapRig();
        rig.Fs.Write("files/a.txt", "a");
        rig.Fs.Write("top.txt", "t");
        File.WriteAllText(rig.Box.Temp.File("memory/m.json"), "{}");
        await rig.Snaps.ClearAsync();
        Assert.Empty(rig.Contents());
        foreach (var zone in SandboxPaths.Zones) Assert.True(Directory.Exists(rig.Box.Temp.File(zone)));
        Assert.Equal(1, rig.Snaps.Revision);
        Assert.Equal(0, rig.Fs.Usage.Files);
        var undo = Assert.Single(rig.Snaps.List());
        Assert.Equal(SnapshotReason.BeforeRestore, undo.Reason);
        rig.Now = rig.Now.AddMinutes(1);
        await rig.Snaps.RestoreAsync(undo);
        Assert.Equal(3, rig.Contents().Count);
        Assert.Equal(2, rig.Snaps.Revision);
    }

    [Fact]
    public void Revision_starts_at_zero_and_survives_a_broken_state_file()
    {
        using var rig = new SnapRig();
        Assert.Equal(0, rig.Snaps.Revision);
        File.WriteAllText(rig.Snaps.StateFile, "not json");
        Assert.Equal(0, rig.Snaps.Revision);
    }
}
