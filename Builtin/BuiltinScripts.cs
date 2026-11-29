namespace NikoDesktop;

/// <summary>Scripts that ship with the program: offline replies, idle talk and greetings (§6.6).</summary>
public static class BuiltinScripts
{
    static Script Line(string face, string text) => Script.Of(ScriptJson.Say(0, text, face));

    public static Script OfflineReply(string message)
    {
        bool Has(params string[] words) => words.Any(w => message.Contains(w, StringComparison.OrdinalIgnoreCase));
        if (Has("煎饼", "松饼", "pancake")) return Line("pancakes", "薄煎饼！你也喜欢吗？");
        if (Has("你好", "嗨", "hello")) return Line("smile", "噢！你好。我们又见面了。");
        if (Has("晚安", "再见", "拜拜")) return Line("smile", "嗯，晚安。做个好梦。");
        if (Has("难过", "伤心", "累")) return Line("less_sad", "噢... 那先歇一会儿吧。我在这里陪你。");
        if (Has("喵", "猫")) return Line("upset", "我不是猫！");
        return Pick(
            Line("what", "嗯... 我现在还听不太懂。接上 AI 以后应该就可以了。"),
            Line("huh", "那个... 你能在设置里帮我接上 AI 吗？"),
            Line("smile", "嗯，我在听。"));
    }

    public static Script Idle() => Pick(
        Line("yawn", "*哈欠*... 有点困了。"),
        Line("smile", "这里的地面好平。村子里可没有这样的路。"),
        Line("huh", "等等，那些小方块是做什么用的？"),
        Line("pancakes", "不知道这里... 有没有薄煎饼。"),
        Line("normal", "你还在忙吗？记得喝点水。"));

    public static Script Greeting(string name) => Line("smile", name.Length > 0 ? $"噢！{name}。怎么了？" : "噢！怎么了？");

    static Script Pick(params Script[] list) => list[Random.Shared.Next(list.Length)];
}
