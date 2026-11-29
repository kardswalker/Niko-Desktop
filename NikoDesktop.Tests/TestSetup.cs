using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;

namespace NikoDesktop.Tests;

static class TestSetup
{
    public static readonly string DataDir = Path.Combine(Path.GetTempPath(), "NikoDesktop.Tests", Guid.NewGuid().ToString("N"));

    /// <summary>Runs before any test: the program's data folder points at a throw-away folder, never at %APPDATA%.</summary>
    [ModuleInitializer]
    public static void Init()
    {
        Directory.CreateDirectory(DataDir);
        Environment.SetEnvironmentVariable("NIKO_DATA_DIR", DataDir);
        Environment.SetEnvironmentVariable("NIKO_API_KEY", null);
    }
}

/// <summary>A tiny OpenAI-compatible /chat/completions endpoint that answers from a queue and records each request.</summary>
public sealed class FakeOpenAI : IDisposable
{
    readonly HttpListener listener = new();
    public Queue<(int Status, string Body)> Responses { get; } = new();
    public List<string> Requests { get; } = [];
    public string BaseUrl { get; }

    public FakeOpenAI()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        BaseUrl = $"http://127.0.0.1:{port}/v1";
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        _ = Serve();
    }

    /// <summary>Queues a normal answer whose message content is <paramref name="content"/>.</summary>
    public void Answer(string content) => Responses.Enqueue((200, System.Text.Json.JsonSerializer.Serialize(new
    {
        choices = new[] { new { message = new { role = "assistant", content } } },
    })));

    async Task Serve()
    {
        while (listener.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await listener.GetContextAsync(); }
            catch (Exception) { return; }
            string request;
            using (var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8)) request = await reader.ReadToEndAsync();
            lock (Requests) Requests.Add(request);
            var (status, body) = Responses.TryDequeue(out var r) ? r : (500, "{\"error\":\"no more answers\"}");
            var bytes = Encoding.UTF8.GetBytes(body);
            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.OutputStream.WriteAsync(bytes);
            ctx.Response.Close();
        }
    }

    public void Dispose() => listener.Close();
}
