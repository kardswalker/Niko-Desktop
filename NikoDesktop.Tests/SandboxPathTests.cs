using System.Diagnostics;
using System.IO;

namespace NikoDesktop.Tests;

/// <summary>A fresh sandbox folder under the test data folder, deleted afterwards.</summary>
public sealed class TempSandbox : IDisposable
{
    public string Dir { get; } = Path.Combine(TestSetup.DataDir, "sb-" + Guid.NewGuid().ToString("N")[..8]);
    public string Root => Path.Combine(Dir, "sandbox");
    public SandboxPaths Paths { get; }

    public TempSandbox()
    {
        Directory.CreateDirectory(Root);
        Paths = new SandboxPaths(Root);
    }

    public SandboxFs Fs(SandboxQuota? quota = null) => new(Paths, quota);
    public string File(string rel) => Path.Combine(Root, rel.Replace('/', '\\'));

    /// <summary><c>mklink /J</c>: a directory junction, which needs no administrator rights.</summary>
    public static void Junction(string link, string target)
    {
        var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!;
        p.WaitForExit();
        Assert.True(p.ExitCode == 0 && Directory.Exists(link), "mklink /J failed: " + p.StandardError.ReadToEnd());
    }

    public void Dispose()
    {
        // Junctions first, so deleting the tree never walks into their targets.
        foreach (var d in Directory.Exists(Dir) ? Directory.GetDirectories(Dir, "*", SearchOption.AllDirectories) : [])
            if (Directory.Exists(d) && new DirectoryInfo(d).Attributes.HasFlag(FileAttributes.ReparsePoint)) Directory.Delete(d);
        try { Directory.Delete(Dir, recursive: true); } catch (Exception) { }
    }
}

public class SandboxPathTests
{
    [Theory]
    [InlineData("files/a.txt", "files/a.txt")]
    [InlineData("./files/a.txt", "files/a.txt")]
    [InlineData("files\\sub\\a.json", "files/sub/a.json")]
    [InlineData("files/笑话本.json", "files/笑话本.json")]
    [InlineData("top.txt", "top.txt")]
    [InlineData("files/a b.txt", "files/a b.txt")]
    [InlineData("files/.hidden", "files/.hidden")]
    [InlineData("files/console.txt", "files/console.txt")]
    [InlineData("files/COM10", "files/COM10")]
    public void Normal_paths_are_accepted(string input, string expected) => Assert.Equal(expected, SandboxPaths.Normalize(input));

    [Theory]
    [InlineData("")]
    [InlineData("./")]
    [InlineData("..")]
    [InlineData("../a.txt")]
    [InlineData("files/../../a.txt")]
    [InlineData("files/./a.txt")]
    [InlineData("files//a.txt")]
    [InlineData("files/")]
    [InlineData("/files/a.txt")]
    [InlineData("\\files\\a.txt")]
    [InlineData("C:/Windows/win.ini")]
    [InlineData("c:a.txt")]
    [InlineData("C:\\Users")]
    [InlineData("\\\\server\\share\\a.txt")]
    [InlineData("//server/share/a.txt")]
    [InlineData("files/a:b.txt")]
    [InlineData("files/a.txt:stream")]
    [InlineData("files/a<b")]
    [InlineData("files/a>b")]
    [InlineData("files/a\"b")]
    [InlineData("files/a|b")]
    [InlineData("files/a?b")]
    [InlineData("files/a*b")]
    [InlineData("files/a\u0001b")]
    [InlineData("files/a\nb")]
    [InlineData("files/a ")]
    [InlineData("files/a.")]
    [InlineData("files /a")]
    public void Bad_paths_are_refused(string input) => Assert.Throws<SandboxException>(() => SandboxPaths.Normalize(input));

    [Fact]
    public void Null_is_refused() => Assert.Throws<SandboxException>(() => SandboxPaths.Normalize(null));

    [Theory]
    [InlineData("CON")]
    [InlineData("con")]
    [InlineData("Con.txt")]
    [InlineData("nul.tar.gz")]
    [InlineData("PRN")]
    [InlineData("aux.json")]
    [InlineData("COM1")]
    [InlineData("com9.log")]
    [InlineData("LPT1")]
    [InlineData("lPt9.txt")]
    [InlineData("COM¹")]
    [InlineData("CON .txt")]
    public void Reserved_names_are_refused_in_any_case_and_with_extensions(string name)
    {
        Assert.Throws<SandboxException>(() => SandboxPaths.Normalize("files/" + name));
        Assert.Throws<SandboxException>(() => SandboxPaths.Normalize(name + "/a.txt"));
    }

    [Fact]
    public void Segment_and_depth_limits()
    {
        Assert.Equal(64, SandboxPaths.Normalize("files/" + new string('a', 64))[6..].Length);
        Assert.Throws<SandboxException>(() => SandboxPaths.Normalize("files/" + new string('a', 65)));
        Assert.Equal(64, SandboxPaths.Normalize("files/" + new string('字', 64))[6..].Length);

        var eight = string.Join("/", Enumerable.Range(1, 8).Select(i => "d" + i));
        Assert.Equal(eight, SandboxPaths.Normalize(eight));
        Assert.Throws<SandboxException>(() => SandboxPaths.Normalize(eight + "/x"));

        var p200 = "files/" + new string('a', 60) + "/" + new string('b', 60) + "/" + new string('c', 60) + "/" + new string('d', 11);
        Assert.Equal(200, p200.Length);
        Assert.Equal(p200, SandboxPaths.Normalize(p200));
        Assert.Throws<SandboxException>(() => SandboxPaths.Normalize(p200 + "e"));
    }

    [Fact]
    public void Resolve_stays_inside_the_root()
    {
        using var sb = new TempSandbox();
        var (full, rel) = sb.Paths.Resolve("files/a.txt", forWrite: true);
        Assert.Equal(Path.Combine(sb.Root, "files", "a.txt"), full);
        Assert.Equal("files/a.txt", rel);
        Assert.StartsWith(sb.Paths.Root + "\\", full);
    }

    [Theory]
    [InlineData("memory/a.json")]
    [InlineData("Memory/a.json")]
    [InlineData("MEMORY/x/y.txt")]
    [InlineData("memory")]
    [InlineData("scripts/x")]
    [InlineData("Scripts/x.json")]
    public void Read_only_zones_refuse_writes_but_not_reads(string path)
    {
        using var sb = new TempSandbox();
        var e = Assert.Throws<SandboxException>(() => sb.Paths.Resolve(path, forWrite: true));
        Assert.Contains("是只读的", e.Message);
        sb.Paths.Resolve(path, forWrite: false);
    }

    [Fact]
    public void Names_like_our_temporary_files_cannot_be_written()
    {
        using var sb = new TempSandbox();
        Assert.Throws<SandboxException>(() => sb.Paths.Resolve("files/a.txt.tmp-0123abcd", forWrite: true));
        sb.Paths.Resolve("files/a.txt.tmp-0123abcd", forWrite: false);
        sb.Paths.Resolve("files/a.tmp-notes", forWrite: true);
    }

    [Fact]
    public void A_junction_on_the_way_is_refused_for_reading_and_writing()
    {
        using var sb = new TempSandbox();
        sb.Paths.EnsureLayout();
        var outside = Path.Combine(sb.Dir, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "secret.txt"), "secret");
        TempSandbox.Junction(sb.File("files/link"), outside);

        Assert.Throws<SandboxException>(() => sb.Paths.Resolve("files/link/secret.txt", forWrite: false));
        Assert.Throws<SandboxException>(() => sb.Paths.Resolve("files/link/new.txt", forWrite: true));
        Assert.Throws<SandboxException>(() => sb.Paths.Resolve("files/link", forWrite: false));

        var fs = sb.Fs();
        Assert.Throws<SandboxException>(() => fs.Read("files/link/secret.txt"));
        Assert.Throws<SandboxException>(() => fs.Write("files/link/new.txt", "x"));
        Assert.Throws<SandboxException>(() => fs.List("files/link"));
        Assert.Throws<SandboxException>(() => fs.Exists("files/link/secret.txt"));
        Assert.Throws<SandboxException>(() => fs.Remove("files/link"));
        Assert.False(File.Exists(Path.Combine(outside, "new.txt")));
        Assert.Equal("secret", File.ReadAllText(Path.Combine(outside, "secret.txt")));
        // The junction is neither listed nor counted.
        Assert.DoesNotContain("link", fs.List("files")!);
        Assert.Equal(0, fs.Usage.Files);
    }

    [Fact]
    public void A_junction_as_a_zone_folder_is_refused()
    {
        using var sb = new TempSandbox();
        var outside = Path.Combine(sb.Dir, "outside");
        Directory.CreateDirectory(outside);
        TempSandbox.Junction(sb.File("files"), outside);
        Assert.Throws<SandboxException>(() => sb.Paths.Resolve("files/a.txt", forWrite: true));
    }

    [Fact]
    public void A_root_that_is_a_junction_is_refused()
    {
        using var sb = new TempSandbox();
        var real = Path.Combine(sb.Dir, "real");
        Directory.CreateDirectory(Path.Combine(real, "files"));
        File.WriteAllText(Path.Combine(real, "files", "a.txt"), "x");
        var link = Path.Combine(sb.Dir, "linked-root");
        TempSandbox.Junction(link, real);
        var paths = new SandboxPaths(link);
        var e = Assert.Throws<SandboxException>(() => paths.Resolve("files/a.txt", forWrite: false));
        Assert.DoesNotContain(sb.Dir, e.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Throws<SandboxException>(() => paths.ResolveRoot());
        var fs = new SandboxFs(paths);
        Assert.Throws<SandboxException>(() => fs.Read("files/a.txt"));
        Assert.Throws<SandboxException>(() => fs.List(null));
        Assert.Equal(0, fs.Usage.Files);
    }

    [Fact]
    public void Paths_differing_in_case_reach_the_same_file()
    {
        using var sb = new TempSandbox();
        var fs = sb.Fs();
        fs.Write("files/Notes.txt", "one");
        Assert.Equal("one", fs.Read("FILES/notes.TXT"));
        fs.Write("Files/NOTES.txt", "two");
        Assert.Equal("two", fs.Read("files/Notes.txt"));
        Assert.Equal(1, fs.Usage.Files);
        Assert.Throws<SandboxException>(() => fs.Write("MEMORY/x.txt", "x"));
    }

    [Fact]
    public void Error_messages_never_contain_the_host_path()
    {
        using var sb = new TempSandbox();
        var fs = sb.Fs();
        var messages = new List<string>();
        void Catch(Action a) { try { a(); } catch (SandboxException e) { messages.Add(e.Message); } }
        Catch(() => fs.Read("../x"));
        Catch(() => fs.Write("memory/x", "x"));
        Catch(() => fs.Remove("files/none/x"));
        Catch(() => fs.Move("files/none.txt", "files/b.txt"));
        Directory.CreateDirectory(sb.File("files/d"));
        File.WriteAllText(sb.File("files/d/x"), "1");
        Catch(() => fs.Remove("files/d"));
        Catch(() => fs.Read("files/d"));
        Catch(() => fs.Write("files/d", "x"));
        using (File.Open(sb.File("files/d/x"), FileMode.Open, FileAccess.Read, FileShare.None))
            Catch(() => fs.Write("files/d/x", "locked"));
        Assert.True(messages.Count >= 7);
        foreach (var m in messages)
        {
            Assert.DoesNotContain(sb.Root, m, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(TestSetup.DataDir, m, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(":\\", m);
        }
    }
}
