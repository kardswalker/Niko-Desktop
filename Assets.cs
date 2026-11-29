using System.IO;
using System.Media;
using System.Windows;
using System.Windows.Media.Imaging;

namespace NikoDesktop;

/// <summary>Row order of an RPG Maker XP character sheet.</summary>
public enum Direction { Down, Left, Right, Up }

/// <summary>Everything is read from the player's own OneShot folder; no game file ships with this program.</summary>
public sealed class Assets
{
    public const int FrameW = 48, FrameH = 64;
    readonly string dir;
    readonly BitmapSource[,] walk = new BitmapSource[4, 4];       // [direction, frame]
    readonly Dictionary<string, BitmapSource> faces = [];
    readonly Dictionary<string, SoundPlayer?> sounds = [];
    readonly SoundPlayer? blip;

    public Assets(string gameDir)
    {
        dir = gameDir;
        var sheet = Load("Graphics/Characters/niko.png");
        if (sheet.PixelWidth != FrameW * 4 || sheet.PixelHeight != FrameH * 4)
            throw new InvalidDataException("niko.png 的尺寸和预期不同。");
        for (var row = 0; row < 4; row++)
            for (var col = 0; col < 4; col++)
            {
                var frame = new CroppedBitmap(sheet, new Int32Rect(col * FrameW, row * FrameH, FrameW, FrameH));
                frame.Freeze();
                walk[row, col] = frame;
            }
        Face("normal");
        blip = Sound("text");
    }

    public static bool Valid(string gameDir) => File.Exists(Path.Combine(gameDir, "Graphics", "Characters", "niko.png"));

    public BitmapSource Walk(Direction d, int frame) => walk[(int)d, frame % 4];

    /// <summary>A face image; unknown names and missing files show the normal face.</summary>
    public BitmapSource Face(string name)
    {
        name = Faces.OrDefault(name);
        if (faces.TryGetValue(name, out var cached)) return cached;
        var file = Faces.File(name);
        if (name != Faces.Default && !File.Exists(Path.Combine(dir, "Graphics", "Faces", file + ".png"))) return Face(Faces.Default);
        return faces[name] = Load($"Graphics/Faces/{file}.png");
    }

    public void Blip() => Play(blip);

    /// <summary>Plays Audio/SE/&lt;name&gt;.wav. The name was checked by the parser (letters, digits, _ and -).</summary>
    public bool PlaySound(string name)
    {
        if (!ScriptParser.SoundName().IsMatch(name)) return false;
        return Sound(name) is { } player && Play(player);
    }

    SoundPlayer? Sound(string name)
    {
        if (sounds.TryGetValue(name, out var cached)) return cached;
        var wav = Path.Combine(dir, "Audio", "SE", name + ".wav");
        SoundPlayer? player = null;
        if (File.Exists(wav))
        {
            player = new SoundPlayer(wav);
            try { player.LoadAsync(); } catch (Exception e) when (e is InvalidOperationException or IOException) { player = null; }
        }
        return sounds[name] = player;
    }

    static bool Play(SoundPlayer? player)
    {
        if (player is null) return false;
        try { player.Play(); return true; }
        catch (Exception e) when (e is InvalidOperationException or IOException or TimeoutException) { return false; }   // a broken sound file must not stop the text
    }

    BitmapSource Load(string relative)
    {
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.UriSource = new Uri(Path.GetFullPath(Path.Combine(dir, relative)));
        image.EndInit();
        image.Freeze();
        return image;
    }
}
