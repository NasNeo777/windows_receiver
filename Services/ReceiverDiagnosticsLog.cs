using System.IO;
using System.Text.Json;
using System.Text;
using System.Threading.Channels;

namespace Ant.MobileCamera.Receiver.Services;

/// <summary>Bounded, asynchronous session log. Video callbacks never perform file I/O.</summary>
public sealed class ReceiverDiagnosticsLog : IAsyncDisposable
{
    private const long MaxFileBytes = 1024 * 1024;
    private readonly Channel<string> _entries = Channel.CreateBounded<string>(new BoundedChannelOptions(256)
    { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly Task _writer;
    private long _dropped;
    private string? _error;
    public string FilePath { get; }
    public long DroppedEntries => Interlocked.Read(ref _dropped);
    public string? Error => Volatile.Read(ref _error);

    public ReceiverDiagnosticsLog(string? directory = null)
    {
        directory ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AntCamera", "Logs");
        FilePath = Path.Combine(directory, $"receiver-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Environment.ProcessId}-{Guid.NewGuid():N}.jsonl");
        _writer = Task.Run(WriteLoopAsync);
    }

    public void Write(string name, object data)
    {
        try
        {
            var entry = JsonSerializer.Serialize(new { time = DateTimeOffset.UtcNow, name, data });
            if (entry.Length > 32768)
                entry = JsonSerializer.Serialize(new { time = DateTimeOffset.UtcNow, name, truncated = true, preview = entry[..16000] });
            if (!_entries.Writer.TryWrite(entry)) Interlocked.Increment(ref _dropped);
        }
        catch (Exception error) { Volatile.Write(ref _error, error.Message); }
    }

    private async Task WriteLoopAsync()
    {
        try
        {
            var directory = Path.GetDirectoryName(FilePath)!;
            Directory.CreateDirectory(directory);
            // Only this logger's generated files are candidates for retention cleanup.
            foreach (var old in new DirectoryInfo(directory).GetFiles("receiver-*.jsonl*")
                .OrderByDescending(file => file.LastWriteTimeUtc).Skip(36))
            {
                try { old.Delete(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            StreamWriter Open() => new(new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite));
            var writer = Open();
            var writtenBytes = writer.BaseStream.Length;
            try
            {
                while (await _entries.Reader.WaitToReadAsync())
                {
                    while (_entries.Reader.TryRead(out var entry))
                    {
                        var bytes = Encoding.UTF8.GetByteCount(entry) + Encoding.UTF8.GetByteCount(writer.NewLine);
                        if (writtenBytes > 0 && writtenBytes + bytes > MaxFileBytes)
                        {
                            await writer.DisposeAsync();
                            for (var index = 2; index >= 1; index--)
                            {
                                var from = index == 1 ? FilePath : FilePath + ".1";
                                var to = FilePath + "." + index;
                                if (File.Exists(from)) File.Move(from, to, overwrite: true);
                            }
                            writer = Open();
                            writtenBytes = 0;
                        }
                        await writer.WriteLineAsync(entry);
                        writtenBytes += bytes;
                    }
                    await writer.FlushAsync();
                }
            }
            finally { await writer.DisposeAsync(); }
        }
        catch (Exception error)
        {
            Volatile.Write(ref _error, error.Message);
            _entries.Writer.TryComplete();
        }
    }

    public string ReadTail()
    {
        if (!File.Exists(FilePath)) return "本次会话日志尚未写入。";
        using var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length > 32768) stream.Seek(-32768, SeekOrigin.End);
        using var reader = new StreamReader(stream);
        if (stream.Position > 0) reader.ReadLine(); // Discard a partial first line.
        return reader.ReadToEnd();
    }

    public async ValueTask DisposeAsync()
    {
        _entries.Writer.TryComplete();
        await _writer;
    }
}
