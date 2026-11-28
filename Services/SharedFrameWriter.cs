using System.IO.MemoryMappedFiles;
using Ant.MobileCamera.Receiver.Models;

namespace Ant.MobileCamera.Receiver.Services;

/// <summary>Publishes the latest decoded frame for the native virtual camera.</summary>
public sealed class SharedFrameWriter : IDisposable
{
    public const string MappingName = @"Local\AntMobileCamera.Frame.v1";
    private const uint Magic = 0x46544E41; // "ANTF" in little-endian
    private const ushort Version = 1;
    private const ushort HeaderSize = 48;
    private const uint PixelFormatBgr24 = 1;
    private const int MaxWidth = 1920;
    private const int MaxHeight = 1080;
    private const long Capacity = HeaderSize + (long)MaxWidth * MaxHeight * 3;

    private readonly object _gate = new();
    private readonly MemoryMappedFile _mapping;
    private readonly MemoryMappedViewAccessor _view;
    private uint _sequence;
    private bool _disposed;

    public SharedFrameWriter()
    {
        _mapping = MemoryMappedFile.CreateOrOpen(MappingName, Capacity, MemoryMappedFileAccess.ReadWrite);
        _view = _mapping.CreateViewAccessor(0, Capacity, MemoryMappedFileAccess.ReadWrite);
        WriteHeader(0, 0, 0, 0, 0, 1);
    }

    public void Publish(VideoFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        var dataLength = checked(frame.Stride * frame.Height);
        if (frame.Width > MaxWidth || frame.Height > MaxHeight || dataLength > Capacity - HeaderSize)
            throw new InvalidOperationException($"共享帧超出上限：{frame.Width}×{frame.Height}。");

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var writing = NextOddSequence();
            _view.Write(8, writing);
            _view.WriteArray(HeaderSize, frame.Bgr24, 0, dataLength);
            WriteHeader(writing, frame.Width, frame.Height, frame.Stride, dataLength, 0);
            _view.Flush();
            _view.Write(8, writing + 1); // even means complete
            _sequence = writing + 1;
        }
    }

    private uint NextOddSequence()
    {
        var next = unchecked(_sequence + 1);
        return (next & 1) == 0 ? unchecked(next + 1) : next;
    }

    private void WriteHeader(uint sequence, int width, int height, int stride, int dataLength, uint status)
    {
        _view.Write(0, Magic);
        _view.Write(4, Version);
        _view.Write(6, HeaderSize);
        _view.Write(8, sequence);
        _view.Write(12, (uint)width);
        _view.Write(16, (uint)height);
        _view.Write(20, (uint)stride);
        _view.Write(24, PixelFormatBgr24);
        _view.Write(28, 0u);
        _view.Write(32, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 10_000L);
        _view.Write(40, (uint)dataLength);
        _view.Write(44, status);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            WriteHeader(_sequence, 0, 0, 0, 0, 2);
            _view.Flush();
            _disposed = true;
            _view.Dispose();
            _mapping.Dispose();
        }
    }
}
