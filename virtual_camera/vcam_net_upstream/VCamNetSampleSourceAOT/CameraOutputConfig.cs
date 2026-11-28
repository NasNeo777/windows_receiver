namespace VCamNetSampleSourceAOT;

using Ant.MobileCamera.Frames;

/// <summary>
/// Reads the output resolution the receiver wants the virtual camera to use.
/// The receiver writes this file whenever the phone capture size changes and
/// then restarts the camera session, so the size is only sampled when a new
/// media source is created.
/// </summary>
internal static class CameraOutputConfig
{
    private static readonly string ConfigPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "Ant Mobile Camera",
        "camera-v1.txt");

    public static (int Width, int Height) Read()
    {
        try
        {
            if (!File.Exists(ConfigPath)) return (0, 0);
            var width = 0;
            var height = 0;
            foreach (var rawLine in File.ReadAllLines(ConfigPath))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line[0] == '#') continue;
                var separator = line.IndexOf('=');
                if (separator <= 0) continue;
                var key = line[..separator].Trim();
                var value = line[(separator + 1)..].Trim();
                if (!int.TryParse(value, out var parsed)) continue;
                if (key.Equals("width", StringComparison.OrdinalIgnoreCase)) width = parsed;
                else if (key.Equals("height", StringComparison.OrdinalIgnoreCase)) height = parsed;
            }

            if (!IsValid(width, height)) return (0, 0);
            return (width, height);
        }
        catch
        {
            return (0, 0);
        }
    }

    public static bool IsValid(int width, int height) =>
        width >= 64 && height >= 64 && VideoFrameLimits.IsSupported(width, height) &&
        (width & 1) == 0 && (height & 1) == 0;
}
