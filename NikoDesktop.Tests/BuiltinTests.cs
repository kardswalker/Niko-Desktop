using System.IO;

namespace NikoDesktop.Tests;

public class BuiltinTests
{
    static string RepoFile(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "NikoDesktop.csproj"))) dir = dir.Parent;
        return Path.Combine(dir!.FullName, relative);
    }

    [Fact]
    public void EveryBuiltinScriptInTheRepoIsValid()
    {
        var lib = BuiltinScripts.Load(File.ReadAllText(RepoFile("Builtin/builtin-scripts.json")));
        Assert.Empty(lib.Problems);
        foreach (var g in BuiltinScripts.Groups) Assert.NotEmpty(lib.Group(g));
        Assert.Contains(lib.Group("offline_reply"), e => e.Match.Count == 0);    // a catch-all exists
    }

    [Fact]
    public void EmbeddedLibraryMatchesTheFile()
    {
        var file = BuiltinScripts.Load(File.ReadAllText(RepoFile("Builtin/builtin-scripts.json")));
        Assert.Equal(file.Entries.Count, BuiltinScripts.Current.Entries.Count);
        Assert.Empty(BuiltinScripts.Current.Problems);
    }

    [Fact]
    public void IdleNeverUsesAiSay() =>
        Assert.DoesNotContain(BuiltinScripts.Current.Group("idle"), e => ScriptWalk.All(e.Script.Steps).Any(x => x.Step is AiSayStep));

    [Fact]
    public void BadEntriesAreDropped()
    {
        var lib = BuiltinScripts.Load("""
            {"v":1,"groups":{
              "idle":[{"script":{"v":1,"steps":[{"say":"好"}]}},{"script":{"v":1,"steps":[{"wait":99}]}},
                      {"script":{"v":1,"steps":[{"ai_say":{"hint":"h","fallback":"f"}}]}}],
              "greeting":[{"script":{"v":1,"steps":[{"ai_say":{"hint":"h","fallback":"f"}}]}}],
              "other":[]
            }}
            """);
        Assert.Single(lib.Group("idle"));
        Assert.Single(lib.Group("greeting"));                 // ai_say is fine outside idle
        Assert.Equal(3, lib.Problems.Count);
    }

    [Fact]
    public void OfflineReplyPicksByKeyword()
    {
        for (var i = 0; i < 20; i++)
        {
            var s = BuiltinScripts.OfflineReply("我今天吃了 Pancake");
            Assert.Contains(s.Steps, x => x is EmoteStep { Emote: "hop" });
            Assert.Contains(s.Steps, x => x is SayStep { Face: "pancakes" });
        }
        var catchAll = BuiltinScripts.Current.Group("offline_reply").Where(e => e.Match.Count == 0).Select(e => e.Script).ToList();
        for (var i = 0; i < 20; i++) Assert.Contains(BuiltinScripts.OfflineReply("量子力学"), catchAll);
    }

    [Theory]
    [InlineData("小明", "小明")]
    [InlineData("", "噢！怎么了？|啊！你找我吗？")]
    public async Task GreetingUsesTheName(string name, string expected)
    {
        foreach (var entry in BuiltinScripts.Current.Group("greeting"))
        {
            var rig = new Rig();
            rig.Director.UserName = () => name;
            await rig.Director.RunAsync(entry.Script, ScriptSource.Builtin, rig.Session, default, RunKind.Greeting);
            var said = rig.Lines.Single(l => l.StartsWith("say"));
            Assert.True(expected.Split('|').Any(said.Contains), said);
            Assert.EndsWith("(last)", said);                   // the greeting stays on screen
        }
    }
}
