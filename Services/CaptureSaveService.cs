using System.IO;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Ant.MobileCamera.Receiver.Models;

namespace Ant.MobileCamera.Receiver.Services;

public sealed record AppSettings(
    string CaptureDirectory,
    string SaveHotkey,
    string ToggleOrientationHotkey,
    bool AllowMultipleInstances = false,
    bool PreferGpuDecoding = true,
    string? GpuDecoderExecutable = null,
    string DiscoveryTargets = "",
    string SelectedDiscoverySubnets = "*");

/// <summary>
/// Stores the user settings and saves the received frame at its real capture
/// size. The frame is decoded from BGR24 into a bitmap and encoded as PNG, so
/// the file keeps the exact capture resolution.
/// </summary>
public sealed class CaptureSaveService
{
    private const string SettingsPathName = "ant-camera-settings.json";

    private readonly string _settingsPath;
    private readonly object _gate = new();

    public CaptureSaveService(string? settingsPath = null)
    {
        _settingsPath = settingsPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Ant Mobile Camera",
            SettingsPathName);
    }

    public AppSettings Load()
    {
        try
        {
            if (!File.Exists(_settingsPath)) return Default();
            using var document = JsonDocument.Parse(File.ReadAllText(_settingsPath));
            var root = document.RootElement;
            var directory = root.TryGetProperty("captureDirectory", out var directoryElement)
                ? directoryElement.GetString()
                : null;
            var saveHotkey = root.TryGetProperty("saveHotkey", out var saveElement)
                ? saveElement.GetString()
                : null;
            var orientationHotkey = root.TryGetProperty("toggleOrientationHotkey", out var orientationElement)
                ? orientationElement.GetString()
                : null;
            var defaults = Default();
            return new AppSettings(
                string.IsNullOrWhiteSpace(directory) ? defaults.CaptureDirectory : directory,
                string.IsNullOrWhiteSpace(saveHotkey) ? defaults.SaveHotkey : saveHotkey,
                string.IsNullOrWhiteSpace(orientationHotkey) ? defaults.ToggleOrientationHotkey : orientationHotkey,
                root.TryGetProperty("allowMultipleInstances", out var multi) && multi.ValueKind == JsonValueKind.True,
                !root.TryGetProperty("preferGpuDecoding", out var gpu) || gpu.ValueKind != JsonValueKind.False,
                root.TryGetProperty("gpuDecoderExecutable", out var executable) && executable.ValueKind == JsonValueKind.String ? executable.GetString() : null,
                root.TryGetProperty("discoveryTargets", out var targets) && targets.ValueKind == JsonValueKind.String ? targets.GetString() ?? "" : "",
                root.TryGetProperty("selectedDiscoverySubnets", out var subnets) && subnets.ValueKind == JsonValueKind.String ? subnets.GetString() ?? "*" : "*");
        }
        catch
        {
            return Default();
        }
    }

    public void Save(AppSettings settings)
    {
        lock (_gate)
        {
            var directory = Path.GetDirectoryName(_settingsPath)!;
            Directory.CreateDirectory(directory);
            var json = JsonSerializer.Serialize(new
            {
                captureDirectory = settings.CaptureDirectory,
                saveHotkey = settings.SaveHotkey,
                toggleOrientationHotkey = settings.ToggleOrientationHotkey,
                allowMultipleInstances = settings.AllowMultipleInstances,
                preferGpuDecoding = settings.PreferGpuDecoding,
                gpuDecoderExecutable = settings.GpuDecoderExecutable,
                discoveryTargets = settings.DiscoveryTargets,
                selectedDiscoverySubnets = settings.SelectedDiscoverySubnets,
            }, new JsonSerializerOptions { WriteIndented = true });
            var temporary = _settingsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, json);
                File.Move(temporary, _settingsPath, overwrite: true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
    }

    public static AppSettings Default() => new(
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            "Ant Mobile Camera"),
        "Ctrl+S",
        "Ctrl+O");

    public string SaveFrame(VideoFrame frame)
    {
        var settings = Load();
        var directory = settings.CaptureDirectory;
        Directory.CreateDirectory(directory);
        var name = $"ANT_{DateTime.Now:yyyyMMdd_HHmmss_fff}_{frame.Width}x{frame.Height}.png";
        var path = Path.Combine(directory, name);

        var bitmap = BitmapSource.Create(
            frame.Width,
            frame.Height,
            96,
            96,
            PixelFormats.Bgr24,
            null,
            frame.Bgr24,
            frame.Stride);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
        return path;
    }
}
