using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using Ant.MobileCamera.Frames;

namespace Ant.MobileCamera.Receiver.Services;

/// <summary>Strict NVDEC decoding via FFmpeg; never silently substitutes a software decoder.</summary>
internal sealed class GpuVp8Decoder : IAsyncDisposable
{
    private readonly Process _process;
    private readonly Task _reader;
    private readonly Task _errors;
    private string _error = "";
    private long _frameIndex;
    private bool _closing;
    private long _lastOutputTimestamp = Stopwatch.GetTimestamp();
    private long _lastInputTimestamp;
    private long _submittedFrames;
    private long _decodedFrames;
    public int Width { get; }
    public int Height { get; }
    public Exception? Failure { get; private set; }
    public string ErrorText => _error;
    public long DecodedFrames => Interlocked.Read(ref _decodedFrames);
    public long PendingFrames => Math.Max(0, Interlocked.Read(ref _submittedFrames) - DecodedFrames);
    public double OutputAgeSeconds => Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastOutputTimestamp)).TotalSeconds;

    public static string? FindExecutable(string? selected = null)
    {
        if (!string.IsNullOrWhiteSpace(selected)) return File.Exists(selected) ? selected : null;
        var configured = Environment.GetEnvironmentVariable("ANTCAMERA_FFMPEG");
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured)) return configured;
        var bundled = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
        if (File.Exists(bundled)) return bundled;
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            try { var path = Path.Combine(directory.Trim('"'), "ffmpeg.exe"); if (File.Exists(path)) return path; }
            catch (ArgumentException) { }
        }
        return null;
    }

    public static bool GetKeyframeSize(byte[] frame, out int width, out int height)
    {
        width = height = 0;
        if (frame.Length < 10 || (frame[0] & 1) != 0 || frame[3] != 0x9d || frame[4] != 1 || frame[5] != 0x2a) return false;
        width = BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(6)) & 0x3fff;
        height = BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(8)) & 0x3fff;
        return VideoFrameLimits.IsSupported(width, height);
    }

    public GpuVp8Decoder(string executable, int width, int height, Action<byte[], int, int> decoded)
    {
        if (!VideoFrameLimits.IsSupported(width, height)) throw new ArgumentOutOfRangeException(nameof(width), $"不支持的解码尺寸：{width}×{height}");
        Width = width; Height = height;
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var argument in new[] { "-hide_banner", "-loglevel", "error", "-nostdin", "-probesize", "32", "-analyzeduration", "1", "-fpsprobesize", "0", "-flags", "low_delay",
            "-hwaccel", "cuda", "-hwaccel_output_format", "cuda", "-c:v", "vp8_cuvid", "-surfaces", "8", "-f", "ivf", "-i", "pipe:0",
            "-an", "-sn", "-vf", "hwdownload,format=nv12,setparams=colorspace=smpte170m:color_primaries=bt709:color_trc=bt709:range=limited", "-fps_mode", "passthrough", "-threads", "2", "-pix_fmt", "bgr24", "-f", "rawvideo", "pipe:1" })
            start.ArgumentList.Add(argument);
        _process = Process.Start(start) ?? throw new InvalidOperationException("无法启动 FFmpeg GPU 解码器。");
        _errors = Task.Run(async () =>
        {
            while (await _process.StandardError.ReadLineAsync() is { } line)
            {
                var text = _error + "\n" + line;
                _error = text.Length > 8192 ? text[^8192..] : text;
            }
        });
        _reader = Task.Run(async () =>
        {
            try
            {
                var size = checked(width * height * 3);
                while (!_closing)
                {
                    var pixels = new byte[size];
                    await _process.StandardOutput.BaseStream.ReadExactlyAsync(pixels);
                    Interlocked.Increment(ref _decodedFrames);
                    Interlocked.Exchange(ref _lastOutputTimestamp, Stopwatch.GetTimestamp());
                    decoded(pixels, width, height);
                }
            }
            catch (Exception error)
            {
                if (!_closing) Failure = new IOException($"NVDEC 输出中断：{_error}", error);
            }
        });
    }

    public async Task SubmitAsync(byte[] encoded)
    {
        if (Failure is { } failure) throw failure;
        if (_process.HasExited) throw new IOException($"NVDEC 已退出 ({_process.ExitCode})：{_error}");
        var now = Stopwatch.GetTimestamp();
        var lastInput = Interlocked.Read(ref _lastInputTimestamp);
        if (PendingFrames >= 8 && OutputAgeSeconds > 2 && lastInput != 0 && Stopwatch.GetElapsedTime(lastInput, now).TotalSeconds < 1.5)
            throw new TimeoutException($"NVDEC 持续接收数据但 {OutputAgeSeconds:F1}s 未输出，待处理 {PendingFrames} 帧。{_error}");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var pipe = _process.StandardInput.BaseStream;
        if (_frameIndex == 0)
        {
            var header = new byte[32];
            "DKIF"u8.CopyTo(header);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(6), 32);
            "VP80"u8.CopyTo(header.AsSpan(8));
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(12), (ushort)Width);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(14), (ushort)Height);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16), 30);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(20), 1);
            await pipe.WriteAsync(header, timeout.Token);
        }
        var frameHeader = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(frameHeader, (uint)encoded.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(frameHeader.AsSpan(4), (ulong)_frameIndex++);
        await pipe.WriteAsync(frameHeader, timeout.Token);
        await pipe.WriteAsync(encoded, timeout.Token);
        await pipe.FlushAsync(timeout.Token);
        Interlocked.Increment(ref _submittedFrames);
        Interlocked.Exchange(ref _lastInputTimestamp, Stopwatch.GetTimestamp());
    }

    public async ValueTask DisposeAsync()
    {
        _closing = true;
        if (!_process.HasExited) _process.Kill(entireProcessTree: true);
        await _process.WaitForExitAsync();
        await Task.WhenAll(_reader, _errors);
        _process.Dispose();
    }
}
