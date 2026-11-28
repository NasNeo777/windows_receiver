namespace VCamNetSampleSourceAOT;

internal static class CaptureDiagnostics
{
    private static readonly object Gate = new();
    public static void Write(string message)
    {
        try
        {
            var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Ant Mobile Camera");
            var path = Path.Combine(directory, $"capture-{Environment.ProcessId}.log");
            lock (Gate)
            {
                if (File.Exists(path) && new FileInfo(path).Length > 1024 * 1024)
                    File.WriteAllText(path, "Log restarted\n");
                File.AppendAllText(path, $"{DateTime.UtcNow:O} T{Environment.CurrentManagedThreadId} {message}\n");
            }
        }
        catch { /* Diagnostics must never prevent frame delivery. */ }
    }
}
