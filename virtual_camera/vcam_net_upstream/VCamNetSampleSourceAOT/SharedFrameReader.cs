using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;

namespace VCamNetSampleSourceAOT;

internal sealed class SharedFrameReader : IDisposable
{
    private const uint Magic = 0x46544E41;
    private const ushort Version = 1;
    private const long HeaderSize = 48;
    private static readonly string FrameFilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "Ant Mobile Camera",
        "frame-v1.bin");

    private FileStream? _stream;
    private MemoryMappedFile? _mapping;
    private MemoryMappedViewAccessor? _view;
    private DateTime _lastOpenAttempt;

    // The buffer the frame is read into. The buffer is only ever used by one
    // read at a time, because the frame is copied out of it before the next
    // frame is read.
    private byte[] _source = [];

    /// <summary>
    /// The size of the frame the receiver is currently publishing. The virtual
    /// camera uses it as its output size so Media Foundation negotiates a
    /// resolution that matches the real frame. Without this the negotiated
    /// size and the frame size drift apart and the frame has to be letterboxed.
    /// </summary>
    public (int Width, int Height) CurrentFrameSize()
    {
        if (!EnsureOpen()) return (0, 0);
        try
        {
            var sequenceBefore = _view!.ReadUInt32(8);
            if ((sequenceBefore & 1) != 0) return (0, 0);
            if (_view.ReadUInt32(0) != Magic || _view.ReadUInt16(4) != Version || _view.ReadUInt32(44) != 0)
                return (0, 0);

            var width = checked((int)_view.ReadUInt32(12));
            var height = checked((int)_view.ReadUInt32(16));
            if (width is <= 0 or > 3840 || height is <= 0 or > 3840 || (long)width * height > 3840L * 2160) return (0, 0);
            return (width, height);
        }
        catch
        {
            Close();
            return (0, 0);
        }
    }

    private bool EnsureOpen()
    {
        if (_view != null) return true;
        if (DateTime.UtcNow - _lastOpenAttempt < TimeSpan.FromSeconds(1)) return false;
        _lastOpenAttempt = DateTime.UtcNow;
        if (!File.Exists(FrameFilePath)) return false;
        try
        {
            _stream = new FileStream(FrameFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            _mapping = MemoryMappedFile.CreateFromFile(
                _stream, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true);
            _view = _mapping.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            return true;
        }
        catch
        {
            Close();
            return false;
        }
    }

    /// <summary>
    /// Reads the frame the receiver publishes without converting it. The
    /// caller converts straight into the sample buffer, which avoids an
    /// intermediate copy of the whole picture on every frame.
    /// </summary>
    private bool TryReadSourceOnce(
        out byte[] source,
        out int width,
        out int height,
        out int stride)
    {
        source = [];
        width = 0;
        height = 0;
        stride = 0;
        if (!EnsureOpen()) return false;

        try
        {
            var sequenceBefore = _view!.ReadUInt32(8);
            if ((sequenceBefore & 1) != 0) return false;
            if (_view.ReadUInt32(0) != Magic || _view.ReadUInt16(4) != Version || _view.ReadUInt32(44) != 0)
                return false;

            width = checked((int)_view.ReadUInt32(12));
            height = checked((int)_view.ReadUInt32(16));
            stride = checked((int)_view.ReadUInt32(20));
            var pixelFormat = _view.ReadUInt32(24);
            var dataLength = checked((int)_view.ReadUInt32(40));
            if (width is <= 0 or > 3840 || height is <= 0 or > 3840 ||
                (long)width * height > 3840L * 2160 || stride < width * 3 || dataLength != stride * height || pixelFormat != 1)
                return false;

            if (_source.Length != dataLength) _source = new byte[dataLength];
            _view.ReadArray(HeaderSize, _source, 0, dataLength);
            var sequenceAfter = _view.ReadUInt32(8);
            if (sequenceBefore != sequenceAfter || (sequenceAfter & 1) != 0) return false;

            source = _source;
            return true;
        }
        catch
        {
            Close();
            return false;
        }
    }

    /// <summary>
    /// Reads the frame the receiver publishes, and waits for the writer when
    /// it happens to be in the middle of a frame.
    ///
    /// The writer marks the file as busy while it copies a frame in. Reading
    /// it in that moment would give a half written picture, so the read is
    /// retried a few times before it gives up. Giving up right away is what
    /// made the camera show the test pattern while the phone was streaming.
    /// </summary>
    public bool TryReadSource(
        out byte[] source,
        out int width,
        out int height,
        out int stride)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            if (TryReadSourceOnce(out source, out width, out height, out stride))
            {
                return true;
            }

            // The writer is busy or the frame was replaced while it was read.
            // A short pause lets the writer finish, and the next attempt
            // picks up the frame it wrote.
            if (attempt < 3) Thread.Sleep(2);
        }

        source = [];
        width = 0;
        height = 0;
        stride = 0;
        return false;
    }

    private void Close()
    {
        _view?.Dispose();
        _mapping?.Dispose();
        _stream?.Dispose();
        _view = null;
        _mapping = null;
        _stream = null;
    }

    public void Dispose() => Close();
}
