using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;

namespace NikoDesktop;

public enum Provider { Offline, OpenAICompatible, Claude }

public sealed class Settings
{
    public string GameDir { get; set; } = @"D:\oneshot";
    public string PlayerName { get; set; } = "";
    public Provider Provider { get; set; } = Provider.Offline;
    public string BaseUrl { get; set; } = "";
    public string Model { get; set; } = "";
    public string ProtectedKey { get; set; } = "";
    public int Scale { get; set; } = 2;
    public bool Wander { get; set; } = true;
    public bool Sound { get; set; } = true;
    /// <summary>Model capability chosen by the player; null in an old config.json (then see <see cref="EffectiveTier"/>).</summary>
    public Tier? Tier { get; set; }
    /// <summary>OpenAI-compatible only: ask for response_format json_object.</summary>
    public bool JsonMode { get; set; }

    /// <summary>The player's choice, or the default: full for Claude, basic for everything else (§7.1).</summary>
    public Tier EffectiveTier => Tier ?? DefaultTier(Provider);
    public static Tier DefaultTier(Provider p) => p == Provider.Claude ? NikoDesktop.Tier.Full : NikoDesktop.Tier.Basic;

    public static string DataDir { get; } =
        Environment.GetEnvironmentVariable("NIKO_DATA_DIR") is { Length: > 0 } d
            ? d : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NikoDesktop");

    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    static string FilePath => Path.Combine(DataDir, "config.json");

    public static Settings Load()
    {
        try { return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath), Json) ?? new(); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }

    public void Save()
    {
        Directory.CreateDirectory(DataDir);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
    }

    // The key is stored encrypted for the current Windows user (DPAPI), never in plain text.
    public string ApiKey
    {
        get
        {
            if (Environment.GetEnvironmentVariable("NIKO_API_KEY") is { Length: > 0 } env) return env;
            if (ProtectedKey.Length == 0) return "";
            try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(ProtectedKey), null, DataProtectionScope.CurrentUser)); }
            catch (Exception e) when (e is CryptographicException or FormatException) { return ""; }
        }
    }

    public void SetApiKey(string key) =>
        ProtectedKey = key.Length == 0 ? "" : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(key), null, DataProtectionScope.CurrentUser));
}
