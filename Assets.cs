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
        var wav = Path.Combine(dir, "Audio", "SE", "text.wav");
        if (File.Exists(wav)) { blip = new SoundPlayer(wav); blip.LoadAsync(); }
    }

    public static bool Valid(string gameDir) => File.Exists(Path.Combine(gameDir, "Graphics", "Characters", "niko.png"));

    public BitmapSource Walk(Direction d, int frame) => walk[(int)d, frame % 4];

    public BitmapSource Face(string name)
    {
        if (faces.TryGetValue(name, out var cached)) return cached;
        var file = name switch { "normal" => "niko", "cat" => "niko_83c", _ => "niko_" + name };
        if (name != "normal" && !File.Exists(Path.Combine(dir, "Graphics", "Faces", file + ".png"))) return Face("normal");
        return faces[name] = Load($"Graphics/Faces/{file}.png");
    }

    public void Blip()
    {
        try { blip?.Play(); }
        catch (Exception e) when (e is InvalidOperationException or IOException) { }   // a broken sound file must not stop the text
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
