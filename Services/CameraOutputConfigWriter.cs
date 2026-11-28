using System.IO;

namespace Ant.MobileCamera.Receiver.Services;

/// <summary>
/// Publishes the resolution the virtual camera should expose to the phone
/// capture size. The virtual camera reads this file when it creates its media
/// source. The receiver recreates an active camera session after writing it,
/// because Windows Frame Server can otherwise retain the old media source.
/// </summary>
public sealed class CameraOutputConfigWriter
{
    private static readonly string ConfigPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "Ant Mobile Camera",
        "camera-v1.txt");

    public void Write(int width, int height)
    {
        if (width <= 0 || height <= 0) return;
        var directory = Path.GetDirectoryName(ConfigPath)!;
        Directory.CreateDirectory(directory);
        var content = $"# Ant Mobile Camera virtual camera output size{Environment.NewLine}" +
                      $"width={width}{Environment.NewLine}" +
                      $"height={height}{Environment.NewLine}";
        var temporary = ConfigPath + ".tmp";
        File.WriteAllText(temporary, content);
        File.Move(temporary, ConfigPath, overwrite: true);
    }
}
