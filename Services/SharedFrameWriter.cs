using System.IO;
using System.IO.MemoryMappedFiles;
using System.Security.AccessControl;
using System.Security.Principal;
using Ant.MobileCamera.Receiver.Models;
using Ant.MobileCamera.Frames;

namespace Ant.MobileCamera.Receiver.Services;

/// <summary>Publishes the latest decoded frame for the native virtual camera.</summary>
public sealed class SharedFrameWriter : IDisposable
{
    public static readonly string FrameFilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "Ant Mobile Camera",
        // New storage generation avoids extending an old file while a camera
        // host still has its smaller memory mapping open. Header ABI is v1.
        "frame-v2.bin");
    private const uint Magic = 0x46544E41; // "ANTF" in little-endian
    private const ushort Version = 1;
    private const ushort HeaderSize = 48;
    private const uint PixelFormatBgr24 = 1;
    private const long Capacity = HeaderSize + VideoFrameLimits.MaximumBgrBytes;

    private readonly object _gate = new();
    private readonly FileStream _stream;
    private readonly MemoryMappedFile _mapping;
    private readonly MemoryMappedViewAccessor _view;
    private uint _sequence;
    private bool _disposed;

    public SharedFrameWriter()
    {
        EnsureSharedDirectory();
        // ReadWrite sharing is required. MemoryMappedFile.CreateFromFile(path)
        // uses FileShare.Read, which rejects the camera process while this
        // writer keeps the file open.
        _stream = new FileStream(
            FrameFilePath,
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.ReadWrite);
        _mapping = MemoryMappedFile.CreateFromFile(
            _stream,
            null,
            Capacity,
            MemoryMappedFileAccess.ReadWrite,
            HandleInheritability.None,
            leaveOpen: true);
        _view = _mapping.CreateViewAccessor(0, Capacity, MemoryMappedFileAccess.ReadWrite);
        WriteHeader(0, 0, 0, 0, 0, 1);
    }

    private static void EnsureSharedDirectory()
    {
        var directory = Path.GetDirectoryName(FrameFilePath)!;
        Directory.CreateDirectory(directory);
        try
        {
            var security = new DirectorySecurity(directory, AccessControlSections.Access);
            var localService = new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null);
            security.AddAccessRule(new FileSystemAccessRule(
                localService,
                FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            new DirectoryInfo(directory).SetAccessControl(security);
        }
        catch (UnauthorizedAccessException)
        {
            // An installer can apply this ACL later; keep the receiver usable for preview.
        }
    }

    public void Publish(VideoFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        var dataLength = checked(frame.Stride * frame.Height);
        if (!VideoFrameLimits.IsSupported(frame.Width, frame.Height) || frame.Stride < frame.Width * 3 ||
            dataLength > Capacity - HeaderSize || dataLength > frame.Bgr24.Length)
            throw new InvalidOperationException($"共享帧超出上限：{frame.Width}×{frame.Height}。");

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var writing = NextOddSequence();
            _view.Write(8, writing);
            _view.WriteArray(HeaderSize, frame.Bgr24, 0, dataLength);
            WriteHeader(writing, frame.Width, frame.Height, frame.Stride, dataLength, 0);
            // Readers use the same mapped pages; disk durability is unnecessary.
            // Flushing the entire mapping here blocks the video decode callback.
            Thread.MemoryBarrier();
            _view.Write(8, writing + 1); // even means complete
            _sequence = writing + 1;
        }
    }

    /// <summary>
    /// Marks the shared frame as empty so the virtual camera stops showing the
    /// last picture. The mapping stays open so a later reconnect can publish
    /// again without recreating it.
    /// </summary>
    public void Clear()
    {
        lock (_gate)
        {
            if (_disposed) return;
            var writing = NextOddSequence();
            _view.Write(8, writing);
            WriteHeader(writing, 0, 0, 0, 0, 1);
            _view.Flush();
            _view.Write(8, writing + 1);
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
            _stream.Dispose();
        }
    }
}
