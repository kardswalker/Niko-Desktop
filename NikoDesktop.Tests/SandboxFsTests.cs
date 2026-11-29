using System.IO;
using System.Text;
using System.Text.Json.Nodes;

namespace NikoDesktop.Tests;

public class SandboxFsTests
{
    [Fact]
    public void Layout_is_created_on_first_use()
    {
        using var sb = new TempSandbox();
        Directory.Delete(sb.Root);
        sb.Fs();
        foreach (var zone in new[] { "files", "memory", "scripts" }) Assert.True(Directory.Exists(sb.File(zone)));
    }

    [Fact]
    public void Write_read_append_exists()
    {
        using var sb = new TempSandbox();
        var fs = sb.Fs();
        Assert.Null(fs.Read("files/a.txt"));
        Assert.False(fs.Exists("files/a.txt"));
        fs.Write("files/sub/deeper/a.txt", "你好");
        Assert.Equal("你好", fs.Read("files/sub/deeper/a.txt"));
        Assert.True(fs.Exists("files/sub"));
        fs.Append("files/sub/deeper/a.txt", "，Niko");
        fs.Append("files/log.txt", "first");
        Assert.Equal("你好，Niko", fs.Read("files/sub/deeper/a.txt"));
        Assert.Equal("first", fs.Read("files/log.txt"));
        Assert.Equal(new UTF8Encoding(false).GetBytes("你好，Niko"), File.ReadAllBytes(sb.File("files/sub/deeper/a.txt")));   // no BOM
        Assert.Equal(2, fs.Usage.Files);
        Assert.Equal(Encoding.UTF8.GetByteCount("你好，Niko") + 5, fs.Usage.Bytes);
    }

    [Fact]
    public void A_bom_is_accepted_when_reading()
    {
        using var sb = new TempSandbox();
        sb.Paths.EnsureLayout();
        File.WriteAllText(sb.File("files/bom.json"), "{\"a\":1}", new UTF8Encoding(true));
        var fs = sb.Fs();
        Assert.Equal("{\"a\":1}", fs.Read("files/bom.json"));
        Assert.Equal("{\"a\":1}", fs.ReadJson("files/bom.json"));
    }

    [Fact]
    public void Read_json()
    {
        using var sb = new TempSandbox();
        var fs = sb.Fs();
        Assert.Null(fs.ReadJson("files/none.json"));
        fs.Write("files/j.json", "{ \"jokes\": [\"a\", \"笑\"], \"n\": 2 }");
        Assert.Equal("{\"jokes\":[\"a\",\"笑\"],\"n\":2}", fs.ReadJson("files/j.json"));
        fs.Write("files/null.json", "null");
        Assert.Equal("null", fs.ReadJson("files/null.json"));
        fs.Write("files/bad.json", "{ nope");
        Assert.Contains("不是合法的 JSON", Assert.Throws<SandboxException>(() => fs.ReadJson("files/bad.json")).Message);
    }

    [Fact]
    public void List_shows_files_and_folders_but_not_temporary_files()
    {
        using var sb = new TempSandbox();
        var fs = sb.Fs();
        fs.Write("files/b.txt", "123");
        fs.Write("files/a/x.txt", "1");
        File.WriteAllText(sb.File("files/b.txt.tmp-0123abcd"), "half");
        var list = JsonNode.Parse(fs.List("files")!)!.AsArray();
        Assert.Equal(["a", "b.txt"], list.Select(e => e!["name"]!.GetValue<string>()));
        Assert.Equal("dir", list[0]!["type"]!.GetValue<string>());
        Assert.Equal("file", list[1]!["type"]!.GetValue<string>());
        Assert.Equal(3, list[1]!["size"]!.GetValue<long>());
        Assert.True(DateTimeOffset.TryParse(list[1]!["modified"]!.GetValue<string>(), out _));
        Assert.Equal(fs.List("files"), fs.List("files/"));

        var root = JsonNode.Parse(fs.List(null)!)!.AsArray().Select(e => e!["name"]!.GetValue<string>()).ToList();
        Assert.Equal(["files", "memory", "scripts"], root);
        Assert.Equal(fs.List(null), fs.List(""));
        Assert.Null(fs.List("files/none"));
        Assert.Throws<SandboxException>(() => fs.List("files/b.txt"));
    }

    [Fact]
    public void Remove_files_and_empty_folders()
    {
        using var sb = new TempSandbox();
        var fs = sb.Fs();
        fs.Write("files/d/a.txt", "abc");
        Assert.Throws<SandboxException>(() => fs.Remove("files/d"));
        Assert.True(fs.Remove("files/d/a.txt"));
        Assert.False(fs.Remove("files/d/a.txt"));
        Assert.True(fs.Remove("files/d"));
        Assert.False(fs.Exists("files/d"));
        Assert.Equal(0, fs.Usage.Files);
        Assert.Equal(0, fs.Usage.Bytes);
        Assert.Throws<SandboxException>(() => fs.Remove("files"));
    }

    [Fact]
    public void Move_files()
    {
        using var sb = new TempSandbox();
        var fs = sb.Fs();
        fs.Write("files/a.txt", "a");
        fs.Write("files/b.txt", "b");
        Assert.Throws<SandboxException>(() => fs.Move("files/a.txt", "files/b.txt"));
        fs.Move("files/a.txt", "files/archive/old.txt");
        Assert.Null(fs.Read("files/a.txt"));
        Assert.Equal("a", fs.Read("files/archive/old.txt"));
        fs.Move("files/b.txt", "files/B.txt");   // case-only rename
        Assert.Contains("B.txt", fs.List("files")!);
        Assert.Throws<SandboxException>(() => fs.Move("files/none.txt", "files/c.txt"));
        Assert.Throws<SandboxException>(() => fs.Move("files/archive", "files/archive2"));
        Assert.Equal(2, fs.Usage.Files);
    }

    [Theory]
    [InlineData("memory/a.json")]
    [InlineData("Memory/a.json")]
    [InlineData("scripts/x")]
    public void Read_only_zones_refuse_write_remove_and_move(string path)
    {
        using var sb = new TempSandbox();
        Directory.CreateDirectory(Path.GetDirectoryName(sb.File(path))!);
        File.WriteAllText(sb.File(path), "{\"kept\":true}");
        var fs = sb.Fs();
        foreach (var act in new Action[]
                 {
                     () => fs.Write(path, "x"),
                     () => fs.Append(path, "x"),
                     () => fs.Remove(path),
                     () => fs.Move(path, "files/stolen.json"),
                     () => fs.Move("files/f.txt", path),
                     () => fs.Remove(path.Split('/')[0]),
                 })
        {
            fs.Write("files/f.txt", "f");
            Assert.Contains("是只读的", Assert.Throws<SandboxException>(act).Message);
        }
        Assert.Equal("{\"kept\":true}", fs.Read(path));
        Assert.Equal("{\"kept\":true}", fs.ReadJson(path));
        Assert.True(fs.Exists(path));
        Assert.NotNull(fs.List(path.Split('/')[0]));
    }

    [Fact]
    public void Read_only_files_count_towards_the_usage()
    {
        using var sb = new TempSandbox();
        sb.Paths.EnsureLayout();
        File.WriteAllText(sb.File("memory/m.json"), "12345");
        File.WriteAllText(sb.File("top.txt"), "12");
        var fs = sb.Fs();
        Assert.Equal(new SandboxUsage(7, 2, SandboxQuota.Default.MaxBytes, SandboxQuota.Default.MaxFiles), fs.Usage);
    }

    // ---- quotas

    [Fact]
    public void Single_file_limit_at_the_boundary()
    {
        using var sb = new TempSandbox();
        var fs = sb.Fs(new SandboxQuota(MaxBytes: 1000, MaxFiles: 10, MaxFileBytes: 100));
        fs.Write("files/a.txt", new string('a', 100));
        Assert.Throws<SandboxException>(() => fs.Write("files/b.txt", new string('a', 101)));
        Assert.Throws<SandboxException>(() => fs.Append("files/a.txt", "a"));
        Assert.Equal(100, fs.Read("files/a.txt")!.Length);
        Assert.Throws<SandboxException>(() => fs.Write("files/c.txt", new string('字', 34)));   // 102 bytes in UTF-8
        File.WriteAllText(sb.File("files/big.txt"), new string('x', 101));                       // placed from outside
        Assert.Throws<SandboxException>(() => fs.Read("files/big.txt"));
    }

    [Fact]
    public void Total_size_limit_at_the_boundary()
    {
        using var sb = new TempSandbox();
        var fs = sb.Fs(new SandboxQuota(MaxBytes: 250, MaxFiles: 10, MaxFileBytes: 100));
        fs.Write("files/a.txt", new string('a', 100));
        fs.Write("files/b.txt", new string('a', 100));
        fs.Write("files/c.txt", new string('a', 50));
        Assert.Equal(250, fs.Usage.Bytes);
        Assert.Contains("沙箱空间不足", Assert.Throws<SandboxException>(() => fs.Write("files/d.txt", "a")).Message);
        Assert.Throws<SandboxException>(() => fs.Append("files/c.txt", "a"));
        fs.Write("files/a.txt", new string('a', 99));    // shrinking is fine
        fs.Write("files/d.txt", "a");                    // and frees room
        Assert.Equal(250, fs.Usage.Bytes);
        Assert.False(fs.Exists("files/e.txt"));
    }

    [Fact]
    public void File_count_limit_at_the_boundary()
    {
        using var sb = new TempSandbox();
        var fs = sb.Fs(new SandboxQuota(MaxBytes: 1000, MaxFiles: 3, MaxFileBytes: 100));
        for (var i = 0; i < 3; i++) fs.Write($"files/{i}.txt", "x");
        Assert.Throws<SandboxException>(() => fs.Write("files/3.txt", "x"));
        Assert.Throws<SandboxException>(() => fs.Append("files/3.txt", "x"));
        fs.Write("files/0.txt", "overwrite is fine");
        fs.Remove("files/1.txt");
        fs.Write("files/3.txt", "x");
        Assert.Equal(3, fs.Usage.Files);
    }

    [Fact]
    public void Operation_budget_at_the_boundary_and_sticky()
    {
        using var sb = new TempSandbox();
        var fs = sb.Fs();
        var budget = new FsBudget(maxOps: 5);
        for (var i = 0; i < 5; i++) fs.Exists("files/a.txt", budget);
        Assert.False(budget.Exceeded);
        Assert.Throws<SandboxBudgetException>(() => fs.Read("files/a.txt", budget));
        Assert.True(budget.Exceeded);
        Assert.Throws<SandboxBudgetException>(() => fs.UsageFor(budget));
    }

    [Fact]
    public void Write_budget_at_the_boundary()
    {
        using var sb = new TempSandbox();
        var fs = sb.Fs();
        var budget = new FsBudget(maxBytes: 10);
        fs.Write("files/a.txt", "12345", budget);
        fs.Append("files/a.txt", "", budget);               // counts the whole rewrite: 5 more
        Assert.Equal(10, budget.Bytes);
        Assert.Throws<SandboxBudgetException>(() => fs.Write("files/b.txt", "1", budget));
        Assert.False(fs.Exists("files/b.txt"));
        Assert.True(budget.Exceeded);
        Assert.Throws<SandboxBudgetException>(() => fs.Read("files/a.txt", budget));
    }

    [Fact]
    public void Default_limits_match_the_design()
    {
        Assert.Equal(50L * 1024 * 1024, SandboxQuota.Default.MaxBytes);
        Assert.Equal(2000, SandboxQuota.Default.MaxFiles);
        Assert.Equal(1024 * 1024, SandboxQuota.Default.MaxFileBytes);
        Assert.Equal(200, new FsBudget().MaxOps);
        Assert.Equal(2L * 1024 * 1024, new FsBudget().MaxBytes);
    }

    // ---- atomic writes

    [Fact]
    public void A_failed_write_leaves_the_target_as_it_was()
    {
        using var sb = new TempSandbox();
        var fs = sb.Fs();
        fs.Write("files/a.txt", "original");
        fs.BeforeCommit = _ => throw new IOException("disk on fire at " + sb.Root);
        var e = Assert.Throws<SandboxException>(() => fs.Write("files/a.txt", "new content"));
        Assert.DoesNotContain(sb.Root, e.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Throws<SandboxException>(() => fs.Append("files/a.txt", "more"));
        Assert.Throws<SandboxException>(() => fs.Write("files/new.txt", "x"));
        fs.BeforeCommit = null;
        Assert.Equal("original", fs.Read("files/a.txt"));
        Assert.False(fs.Exists("files/new.txt"));
        Assert.Single(Directory.GetFiles(sb.File("files")));   // no temporary file left
        Assert.Equal(1, fs.Usage.Files);
        Assert.Equal(8, fs.Usage.Bytes);
    }

    [Fact]
    public void Leftover_temporary_files_are_cleaned_at_start()
    {
        using var sb = new TempSandbox();
        sb.Paths.EnsureLayout();
        File.WriteAllText(sb.File("files/a.txt.tmp-0123abcd"), "half");
        Directory.CreateDirectory(sb.File("files/deep"));
        File.WriteAllText(sb.File("files/deep/b.json.tmp-deadbeef"), "half");
        File.WriteAllText(sb.File("files/keep.tmp-notes"), "a real file");
        var fs = sb.Fs();
        Assert.False(File.Exists(sb.File("files/a.txt.tmp-0123abcd")));
        Assert.False(File.Exists(sb.File("files/deep/b.json.tmp-deadbeef")));
        Assert.True(File.Exists(sb.File("files/keep.tmp-notes")));
        Assert.Equal(1, fs.Usage.Files);
    }
}
