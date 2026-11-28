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
    private byte[] _source = [];
    private byte[] _bgra = [];
    private int _cachedWidth;
    private int _cachedHeight;
    private bool _hasFrame;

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
            if (width is <= 0 or > 3840 || height is <= 0 or > 2160) return (0, 0);
            return (width, height);
        }
        catch
        {
            Close();
            return (0, 0);
        }
    }

    public bool TryReadBgra(int targetWidth, int targetHeight, out byte[] pixels)
    {
        pixels = [];
        if (!EnsureOpen()) return ReturnCached(targetWidth, targetHeight, out pixels);

        try
        {
            var sequenceBefore = _view!.ReadUInt32(8);
            if ((sequenceBefore & 1) != 0)
                return ReturnCached(targetWidth, targetHeight, out pixels);
            if (_view.ReadUInt32(0) != Magic || _view.ReadUInt16(4) != Version || _view.ReadUInt32(44) != 0)
                return false;

            var width = checked((int)_view.ReadUInt32(12));
            var height = checked((int)_view.ReadUInt32(16));
            var stride = checked((int)_view.ReadUInt32(20));
            var pixelFormat = _view.ReadUInt32(24);
            var dataLength = checked((int)_view.ReadUInt32(40));
            if (width is <= 0 or > 3840 || height is <= 0 or > 2160 ||
                stride < width * 3 || dataLength != stride * height || pixelFormat != 1)
                return false;

            if (_source.Length != dataLength) _source = new byte[dataLength];
            _view.ReadArray(HeaderSize, _source, 0, dataLength);
            var sequenceAfter = _view.ReadUInt32(8);
            if (sequenceBefore != sequenceAfter || (sequenceAfter & 1) != 0)
                return ReturnCached(targetWidth, targetHeight, out pixels);

            ScaleLetterboxed(width, height, stride, targetWidth, targetHeight);
            _cachedWidth = targetWidth;
            _cachedHeight = targetHeight;
            _hasFrame = true;
            pixels = _bgra;
            return true;
        }
        catch
        {
            Close();
            return ReturnCached(targetWidth, targetHeight, out pixels);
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

    private void ScaleLetterboxed(int sourceWidth, int sourceHeight, int sourceStride, int targetWidth, int targetHeight)
    {
        var targetLength = checked(targetWidth * targetHeight * 4);
        if (_bgra.Length != targetLength) _bgra = new byte[targetLength];

        // The virtual camera output size follows the real frame size, so the
        // common case is a straight copy without any scaling or padding.
        if (sourceWidth == targetWidth && sourceHeight == targetHeight)
        {
            CopyBgrToBgra(sourceWidth, sourceHeight, sourceStride, targetWidth);
            return;
        }

        // The negotiated size and the real frame can still differ, because the
        // consumer negotiated the resolution before the phone changed it. The
        // frame is scaled to fill the whole output and the overflow is
        // cropped, so no black borders ever show up.
        var scale = Math.Max((double)targetWidth / sourceWidth, (double)targetHeight / sourceHeight);
        var drawWidth = Math.Max(1, (int)Math.Ceiling(sourceWidth * scale));
        var drawHeight = Math.Max(1, (int)Math.Ceiling(sourceHeight * scale));
        var offsetX = (targetWidth - drawWidth) / 2;
        var offsetY = (targetHeight - drawHeight) / 2;

        for (var y = 0; y < targetHeight; y++)
        {
            var sourceY = Math.Clamp((int)((y - offsetY) * sourceHeight / (double)drawHeight), 0, sourceHeight - 1);
            var sourceRow = sourceY * sourceStride;
            var targetRow = y * targetWidth * 4;
            for (var x = 0; x < targetWidth; x++)
            {
                var sourceX = Math.Clamp((int)((x - offsetX) * sourceWidth / (double)drawWidth), 0, sourceWidth - 1);
                var sourceIndex = sourceRow + sourceX * 3;
                var targetIndex = targetRow + x * 4;
                _bgra[targetIndex] = _source[sourceIndex];
                _bgra[targetIndex + 1] = _source[sourceIndex + 1];
                _bgra[targetIndex + 2] = _source[sourceIndex + 2];
                _bgra[targetIndex + 3] = 255;
            }
        }
    }

    /// <summary>
    /// Converts the BGR24 frame to BGRA without a per pixel loop. At 4K this
    /// runs for every frame, so the per pixel version was the main reason the
    /// picture stuttered.
    /// </summary>
    private void CopyBgrToBgra(int sourceWidth, int sourceHeight, int sourceStride, int targetWidth)
    {
        BgrToBgra.Convert(_source, sourceStride, _bgra, targetWidth * 4, sourceWidth, sourceHeight);
    }

    /// <summary>
    /// Reads the frame the receiver publishes without converting it. The
    /// caller converts straight into the sample buffer, which avoids an
    /// intermediate copy of the whole picture on every frame.
    /// </summary>
    public bool TryReadSource(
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
            if (width is <= 0 or > 3840 || height is <= 0 or > 2160 ||
                stride < width * 3 || dataLength != stride * height || pixelFormat != 1)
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

    private bool ReturnCached(int targetWidth, int targetHeight, out byte[] pixels)
    {
        if (_hasFrame && _cachedWidth == targetWidth && _cachedHeight == targetHeight)
        {
            pixels = _bgra;
            return true;
        }

        pixels = [];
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
