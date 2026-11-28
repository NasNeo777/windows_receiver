namespace VCamNetSampleSourceAOT;

public class FrameGenerator : IDisposable
{
    public const float DIVISOR = 20;

    private bool _disposedValue;
    private uint _width;
    private uint _height;
    private ulong _frameCount;
    private long _prevTime;
    private uint _fps;
    private HANDLE _deviceHandle;
    private IComObject<ID3D11Texture2D>? _texture;
    private IComObject<ID2D1RenderTarget>? _renderTarget;
    private IComObject<ID2D1SolidColorBrush>? _whiteBrush;
    private IComObject<ID2D1SolidColorBrush>[]? _blockBrushes;
    private IComObject<IDWriteTextFormat>? _textFormat;
    private IComObject<IDWriteFactory>? _dwrite;
    private IComObject<IMFTransform>? _converter;
    private IComObject<IWICBitmap>? _bitmap;
    private IComObject<IMFDXGIDeviceManager>? _dxgiManager;
    private readonly SharedFrameReader _sharedFrames = new();

    // The lookup tables for the scaled conversion. They are rebuilt only when
    // the source size changes, so a frame that has to be scaled does not pay
    // for the arithmetic on every pixel.
    private int[]? _scaleSourceX;
    private int[]? _scaleSourceY;
    private int _scaleSourceWidth;
    private int _scaleSourceHeight;
    private int _scaleTargetWidth;
    private int _scaleTargetHeight;

    public bool HasD3DManager => _texture != null;
    public ulong FrameCount => _frameCount;

    // common to CPU & GPU
    private HRESULT CreateRenderTargetResources(uint width, uint height)
    {
        if (_renderTarget == null)
            return Constants.E_FAIL;

        _whiteBrush = _renderTarget.CreateSolidColorBrush(new D3DCOLORVALUE(1, 1, 1, 1));
        _dwrite = DWriteFunctions.DWriteCreateFactory(DWRITE_FACTORY_TYPE.DWRITE_FACTORY_TYPE_SHARED);
        _textFormat = _dwrite.CreateTextFormat("Segoe UI", 40);
        _textFormat.Object.SetParagraphAlignment(DWRITE_PARAGRAPH_ALIGNMENT.DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
        _textFormat.Object.SetTextAlignment(DWRITE_TEXT_ALIGNMENT.DWRITE_TEXT_ALIGNMENT_CENTER);

        // colors for HSL blocks
        var brushes = new List<IComObject<ID2D1SolidColorBrush>>();
        for (var i = 0; i < width / DIVISOR; i++)
        {
            for (var j = 0; j < height / DIVISOR; j++)
            {
                var color = LocalExtensions.HSL2RGB(i / (height / DIVISOR), 1, (j / (width / DIVISOR)));
                brushes.Add(_renderTarget.CreateSolidColorBrush(color));
            }
        }

        _blockBrushes = [.. brushes];
        _width = width;
        _height = height;
        return Constants.S_OK;
    }

    private void SetConverterTypes(uint width, uint height)
    {
        Functions.MFCreateMediaType(out var inputObj).ThrowOnError();
        using var inputType = new ComObject<IMFMediaType>(inputObj);
        inputType.Set(Constants.MF_MT_MAJOR_TYPE, Constants.MFMediaType_Video);
        inputType.Set(Constants.MF_MT_SUBTYPE, Constants.MFVideoFormat_RGB32);
        inputType.SetSize(Constants.MF_MT_FRAME_SIZE, width, height);
        _converter!.Object.SetInputType(0, inputType.Object, 0).ThrowOnError();

        Functions.MFCreateMediaType(out var outputObj).ThrowOnError();
        using var outputType = new ComObject<IMFMediaType>(inputObj);
        outputType.Set(Constants.MF_MT_MAJOR_TYPE, Constants.MFMediaType_Video);
        outputType.Set(Constants.MF_MT_SUBTYPE, Constants.MFVideoFormat_NV12);
        outputType.SetSize(Constants.MF_MT_FRAME_SIZE, width, height);
        _converter!.Object.SetOutputType(0, outputType.Object, 0).ThrowOnError();
    }

    public HRESULT SetD3DManager(nint manager, uint width, uint height)
    {
        if (manager == 0)
            return Constants.E_POINTER;

        if (width == 0 || height == 0)
            return Constants.E_INVALIDARG;

        _dxgiManager = DirectN.Extensions.Com.ComObject.FromPointer<IMFDXGIDeviceManager>(manager);
        if (_dxgiManager == null)
            return Constants.E_NOINTERFACE;

        _dxgiManager.Object.OpenDeviceHandle(out _deviceHandle).ThrowOnError();
        _dxgiManager.Object.GetVideoService(_deviceHandle, typeof(ID3D11Device).GUID, out var unk).ThrowOnError();

        // create a texture/surface to write
        using var device = DirectN.Extensions.Com.ComObject.FromPointer<ID3D11Device>(unk)!;
        _texture = device.CreateTexture2D(new D3D11_TEXTURE2D_DESC
        {
            Format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
            Width = width,
            Height = height,
            ArraySize = 1,
            MipLevels = 1,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
            BindFlags = (uint)(D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET)
        });

        // create a D2D1 render target from 2D GPU surface
        var surface = _texture.As<IDXGISurface>()!;
        using var factory = D2D1Functions.D2D1CreateFactory(D2D1_FACTORY_TYPE.D2D1_FACTORY_TYPE_MULTI_THREADED);
        _renderTarget = factory.CreateDxgiSurfaceRenderTarget(surface, new D2D1_RENDER_TARGET_PROPERTIES { pixelFormat = new D2D1_PIXEL_FORMAT { alphaMode = D2D1_ALPHA_MODE.D2D1_ALPHA_MODE_PREMULTIPLIED } });

        CreateRenderTargetResources(width, height).ThrowOnError();

        // create GPU RGB => NV12 converter
        _converter = DirectN.Extensions.Com.ComObject.CoCreate<IMFTransform>(Constants.CLSID_VideoProcessorMFT)!;
        SetConverterTypes(width, height);

        // make sure the video processor works on GPU
        DirectN.Extensions.Com.ComObject.WithComInstance(_dxgiManager, unk =>
        {
            _converter.Object.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_SET_D3D_MANAGER, (nuint)unk).ThrowOnError();
        });

        ComHosting.Trace($"w:{width} h:{height} OK");
        return Constants.S_OK;
    }

    public HRESULT EnsureRenderTarget(uint width, uint height)
    {
        try
        {
            if (!HasD3DManager)
            {
                // create a D2D1 render target from WIC bitmap
                using var factory = D2D1Functions.D2D1CreateFactory(D2D1_FACTORY_TYPE.D2D1_FACTORY_TYPE_MULTI_THREADED);
                _bitmap = WicImagingFactory.CreateBitmap(width, height, Constants.GUID_WICPixelFormat32bppPBGRA, WICBitmapCreateCacheOption.WICBitmapCacheOnDemand);
                _renderTarget = factory.CreateWicBitmapRenderTarget(_bitmap, new D2D1_RENDER_TARGET_PROPERTIES
                {
                    pixelFormat = new D2D1_PIXEL_FORMAT
                    {
                        alphaMode = D2D1_ALPHA_MODE.D2D1_ALPHA_MODE_PREMULTIPLIED,
                        format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM
                    }
                });

                CreateRenderTargetResources(width, height).ThrowOnError();

                // create CPU RGB => NV12 converter
                _converter = DirectN.Extensions.Com.ComObject.CoCreate<IMFTransform>(Constants.CLSID_CColorConvertDMO);
                SetConverterTypes(width, height);
            }

            _prevTime = Functions.MFGetSystemTime();
            _frameCount = 0;
            return Constants.S_OK;
        }
        catch (Exception e)
        {
            ComHosting.Trace(e.ToString());
            throw;
        }
    }

    public IComObject<IMFSample> Generate(IComObject<IMFSample> sample, Guid format)
    {
        try
        {
            ArgumentNullException.ThrowIfNull(sample);
            IComObject<IMFSample> outSample;

            var hasSharedFrame = _sharedFrames.TryReadSource(
                out var sourcePixels, out var sourceWidth, out var sourceHeight, out var sourceStride);
            // The D2D render target owns the WIC bitmap, so a shared frame is copied
            // straight into the CPU sample. Locking that bitmap fails while the
            // placeholder render target exists.
            //
            // The shared frame path has to handle both formats the consumer may
            // pick. The NV12 case used to fall through to the WIC bitmap, which
            // was never drawn into, so the consumer received uninitialized memory
            // and the picture broke up.
            if (hasSharedFrame && !HasD3DManager)
            {
                if (format == Constants.MFVideoFormat_NV12)
                {
                    // Feed the shared frame through the same RGB32 to NV12
                    // converter the placeholder path uses.
                    var rgbLength = checked(_width * _height * 4);
                    Functions.MFCreateSample(out var obj).ThrowOnError();
                    using var rgbSample = new ComObject<IMFSample>(obj);
                    Functions.MFCreateMemoryBuffer((uint)rgbLength, out var bufferObj).ThrowOnError();
                    using var rgbBuffer = new ComObject<IMFMediaBuffer>(bufferObj);
                    rgbSample.AddBuffer(rgbBuffer);
                    rgbBuffer.WithLock((scanline, length, _) =>
                    {
                        // The conversion writes straight into the sample
                        // buffer, so the picture is not copied through an
                        // intermediate array on every frame.
                        var capacity = (int)length;
                        if (capacity < rgbLength)
                        {
                            // The buffer is smaller than the picture, so it
                            // is filled with black instead of being left
                            // uninitialized. The converter would otherwise
                            // turn memory that was never written into
                            // colored noise.
                            ClearBuffer(scanline, capacity);
                            return;
                        }

                        WriteBgra(scanline, capacity, sourcePixels, sourceWidth, sourceHeight, sourceStride);
                    });
                    rgbBuffer.SetCurrentLength((uint)rgbLength);

                    _converter!.Object.ProcessInput(0, rgbSample.Object, 0).ThrowOnError();

                    DirectN.Extensions.Com.ComObject.WithComInstance(sample, outSamplePtr =>
                    {
                        var buffers = new MFT_OUTPUT_DATA_BUFFER[1];
                        buffers[0].pSample = outSamplePtr;
                        _converter.Object.ProcessOutput(0, 1, buffers, out var status).ThrowOnError();
                    });
                }
                else
                {
                    using var sharedBuffer = sample.GetBufferByIndex(0);
                    var needed = checked((int)(_width * _height * 4));
                    var usable = 0;
                    sharedBuffer.WithLock((scanline, length, _) =>
                    {
                        var capacity = (int)length;
                        usable = Math.Min(capacity, needed);
                        if (capacity < needed)
                        {
                            // The consumer holds a buffer for the old size,
                            // for example because the resolution changed
                            // while the capture handle was still open. The
                            // buffer cannot hold the whole picture, so it is
                            // filled with black instead of being left
                            // uninitialized. The consumer would otherwise
                            // read memory that was never written, which is
                            // what makes the picture break up into noise.
                            ClearBuffer(scanline, capacity);
                            return;
                        }

                        WriteBgra(scanline, capacity, sourcePixels, sourceWidth, sourceHeight, sourceStride);
                    });

                    // Only the part that was really written is announced, so
                    // the consumer never reads memory that still holds
                    // leftovers of an earlier frame.
                    sharedBuffer.SetCurrentLength((uint)usable);
                }

                _frameCount++;
                return sample;
            }

            // render something on image common to CPU & GPU
            if (!hasSharedFrame && _renderTarget != null && _textFormat != null && _dwrite != null && _whiteBrush != null && _blockBrushes != null)
            {
                _renderTarget.BeginDraw();
                _renderTarget.Clear(new D3DCOLORVALUE(1, 0, 0, 1));

                // draw some HSL blocks
                var k = 0;
                for (uint i = 0; i < _width / DIVISOR; i++)
                {
                    for (uint j = 0; j < _height / DIVISOR; j++)
                    {
                        var brush = _blockBrushes[k++];
                        _renderTarget.FillRectangle(new D2D_RECT_F(i * DIVISOR, j * DIVISOR, (i + 1) * DIVISOR, (j + 1) * DIVISOR), brush);
                    }
                }

                var radius = DIVISOR * 2;
                const float padding = 1;
                _renderTarget.DrawEllipse(new D2D1_ELLIPSE(new D2D_POINT_2F(radius + padding, radius + padding), radius, radius), _whiteBrush);
                _renderTarget.DrawEllipse(new D2D1_ELLIPSE(new D2D_POINT_2F(radius + padding, _height - radius - padding), radius, radius), _whiteBrush);
                _renderTarget.DrawEllipse(new D2D1_ELLIPSE(new D2D_POINT_2F(_width - radius - padding, radius + padding), radius, radius), _whiteBrush);
                _renderTarget.DrawEllipse(new D2D1_ELLIPSE(new D2D_POINT_2F(_width - radius - padding, _height - radius - padding), radius, radius), _whiteBrush);
                _renderTarget.DrawRectangle(new D2D_RECT_F(radius, radius, _width - radius, _height - radius), _whiteBrush);

                // draw resolution at center
                // note: we could optimize here and compute layout only once if text doesn't change (depending on the font, etc.)
                string fmt;
                if (format == Constants.MFVideoFormat_NV12)
                {
                    if (HasD3DManager)
                    {
                        fmt = "NV12 (GPU)";
                    }
                    else
                    {
                        fmt = "NV12 (CPU)";
                    }
                }
                else
                {
                    if (HasD3DManager)
                    {
                        fmt = "RGB32 (GPU)";
                    }
                    else
                    {
                        fmt = "RGB32 (CPU)";
                    }
                }

                const int FRAMES_FOR_FPS = 60; // number of frames to wait to compute fps from last measure
                const int NS_PER_MS = 10000;
                const int MS_PER_S = 1000;

                if (_fps == 0 || (_frameCount % FRAMES_FOR_FPS) == 0)
                {
                    var time = Functions.MFGetSystemTime();
                    _fps = (uint)(MS_PER_S * NS_PER_MS * FRAMES_FOR_FPS / (time - _prevTime));
                    _prevTime = time;
                }

                var text = $"Format: {fmt}\n.NET AOT Frame#: {_frameCount}\nFps: {_fps}\nResolution: {_width} x {_height}";

                using var layout = _dwrite.CreateTextLayout(_textFormat, text, text.Length, _width, _height);
                _renderTarget.DrawTextLayout(new D2D_POINT_2F(0, 0), layout, _whiteBrush);
                _renderTarget.EndDraw();
            }

            //ComHosting.Trace("format: " + format + " generated 3D:" + HasD3DManager);

            if (HasD3DManager)
            {
                sample.RemoveAllBuffers(); // or create a new one?

                // create a buffer from texture and add to sample
                DirectN.Extensions.Com.ComObject.WithComInstance(_texture, unk =>
                {
                    Functions.MFCreateDXGISurfaceBuffer(typeof(ID3D11Texture2D).GUID, unk, 0, false, out var obj).ThrowOnError();
                    using var mediaBuffer = new ComObject<IMFMediaBuffer>(obj);
                    sample.Object.AddBuffer(mediaBuffer.Object).ThrowOnError();
                });

                // if we're on GPU & format is not RGB, convert using GPU (VideoProcessorMFT)
                if (format == Constants.MFVideoFormat_NV12)
                {
                    _converter!.Object.ProcessInput(0, sample.Object, 0).ThrowOnError();

                    // let converter build the sample for us, note it works because we gave it the D3DManager
                    var buffers = new MFT_OUTPUT_DATA_BUFFER[1];
                    _converter.Object.ProcessOutput(0, (uint)buffers.Length, buffers, out var status).ThrowOnError();
                    outSample = DirectN.Extensions.Com.ComObject.FromPointer<IMFSample>(buffers[0].pSample)!;
                }
                else
                {
                    outSample = sample; // nothing to do
                }

                _frameCount++;
                return outSample;
            }

            // lock WIC bitmap to write to sample
            using var locked = _bitmap!.Lock(WICBitmapLockFlags.WICBitmapLockRead);
            locked.Object.GetSize(out var w, out var h).ThrowOnError();
            locked.Object.GetStride(out var wicStride).ThrowOnError();
            locked.Object.GetDataPointer(out var wicSize, out var wicPointer).ThrowOnError();

            // if we're on CPU & format is NOT RGB, convert using CPU (CColorConvertDMO)
            if (format == Constants.MFVideoFormat_NV12)
            {
                // create temp RGB sample for WIC bitmap
                Functions.MFCreateSample(out var obj).ThrowOnError();
                using var wicSample = new ComObject<IMFSample>(obj);
                Functions.MFCreateMemoryBuffer(wicSize, out var bufferObj);
                using var wicBuffer = new ComObject<IMFMediaBuffer>(bufferObj);
                wicSample.AddBuffer(wicBuffer);
                wicBuffer.WithLock((scanline, length, _) => wicPointer.CopyTo(scanline, length));
                wicBuffer.SetCurrentLength(wicSize);

                _converter!.Object.ProcessInput(0, wicSample.Object, 0).ThrowOnError();

                // convert RGB sample to NV12 sample
                DirectN.Extensions.Com.ComObject.WithComInstance(sample, outSamplePtr =>
                {
                    var buffers = new MFT_OUTPUT_DATA_BUFFER[1];
                    buffers[0].pSample = outSamplePtr;
                    _converter.Object.ProcessOutput(0, 1, buffers, out var status).ThrowOnError();
                });
            }
            else
            {
                // sample is already for RGB
                using var buffer = sample.GetBufferByIndex(0);
                buffer.WithLock((scanline, length, _) => wicPointer.CopyTo(scanline, length));
                ComHosting.Trace("format: " + format + " max: " + buffer.GetMaxLength() + " wicSize:" + wicSize);
                buffer.SetCurrentLength(wicSize);
            }

            _frameCount++;
            return sample;
        }
        catch (Exception e)
        {
            ComHosting.Trace(e.ToString());
            throw;
        }
    }

    /// <summary>
    /// Fills the buffer with black.
    ///
    /// A buffer that cannot hold the picture is still handed to the consumer,
    /// so it has to hold something. Black is used because it is the picture
    /// the consumer can show without any doubt, while memory that was never
    /// written shows up as colored noise.
    /// </summary>
    private static unsafe void ClearBuffer(nint target, int capacity)
    {
        if (target == 0 || capacity <= 0) return;
        new Span<byte>((void*)target, capacity).Clear();
    }

    /// <summary>
    /// Writes the BGR frame into the target buffer as BGRA. When the frame and
    /// the output have the same size this is a straight vectorized conversion,
    /// otherwise the frame is scaled to fill the output and the overflow is
    /// cropped, so the picture never gets black borders.
    ///
    /// The scaled path looks the source pixel of every target pixel up in a
    /// table that is built once per size change. Calculating the position on
    /// the fly would cost a division and a clamp per pixel, and at 4K that
    /// is what made the picture stutter.
    /// </summary>
    private unsafe void WriteBgra(
        nint target,
        int targetCapacity,
        byte[] source,
        int sourceWidth,
        int sourceHeight,
        int sourceStride)
    {
        var targetWidth = (int)_width;
        var targetHeight = (int)_height;
        if (targetWidth <= 0 || targetHeight <= 0) return;

        var targetPtr = (byte*)target;
        if (sourceWidth == targetWidth && sourceHeight == targetHeight)
        {
            BgrToBgra.ConvertToPointer(source, sourceStride, targetPtr, targetWidth * 4, sourceWidth, sourceHeight);
            return;
        }

        var tables = EnsureScaleTables(sourceWidth, sourceHeight, targetWidth, targetHeight);
        if (tables is null) return;
        var sourceX = tables.Value.X;
        var sourceY = tables.Value.Y;

        fixed (byte* sourcePtr = source)
        {
            for (var y = 0; y < targetHeight; y++)
            {
                var sourceRow = sourcePtr + (long)sourceY[y] * sourceStride;
                var targetRow = targetPtr + (long)y * targetWidth * 4;
                for (var x = 0; x < targetWidth; x++)
                {
                    var sourceIndex = sourceRow + sourceX[x] * 3;
                    var targetIndex = targetRow + x * 4;
                    targetIndex[0] = sourceIndex[0];
                    targetIndex[1] = sourceIndex[1];
                    targetIndex[2] = sourceIndex[2];
                    targetIndex[3] = 255;
                }
            }
        }
    }

    /// <summary>
    /// Builds the tables that map every target position to its source pixel.
    ///
    /// The table is only rebuilt when the sizes change, so the cost is paid
    /// once instead of on every frame. The source picture is scaled to fill
    /// the output and the overflow is cropped, so the picture never gets
    /// black borders.
    /// </summary>
    private (int[] X, int[] Y)? EnsureScaleTables(int sourceWidth, int sourceHeight, int targetWidth, int targetHeight)
    {
        if (_scaleSourceX is not null && _scaleSourceY is not null &&
            _scaleSourceWidth == sourceWidth && _scaleSourceHeight == sourceHeight &&
            _scaleTargetWidth == targetWidth && _scaleTargetHeight == targetHeight)
        {
            return (_scaleSourceX, _scaleSourceY);
        }

        var scale = Math.Max((double)targetWidth / sourceWidth, (double)targetHeight / sourceHeight);
        var drawWidth = Math.Max(1, (int)Math.Ceiling(sourceWidth * scale));
        var drawHeight = Math.Max(1, (int)Math.Ceiling(sourceHeight * scale));
        var offsetX = (targetWidth - drawWidth) / 2;
        var offsetY = (targetHeight - drawHeight) / 2;

        var xTable = new int[targetWidth];
        for (var x = 0; x < targetWidth; x++)
        {
            var position = (x - offsetX) * sourceWidth / (double)drawWidth;
            xTable[x] = Math.Clamp((int)position, 0, sourceWidth - 1);
        }

        var yTable = new int[targetHeight];
        for (var y = 0; y < targetHeight; y++)
        {
            var position = (y - offsetY) * sourceHeight / (double)drawHeight;
            yTable[y] = Math.Clamp((int)position, 0, sourceHeight - 1);
        }

        _scaleSourceX = xTable;
        _scaleSourceY = yTable;
        _scaleSourceWidth = sourceWidth;
        _scaleSourceHeight = sourceHeight;
        _scaleTargetWidth = targetWidth;
        _scaleTargetHeight = targetHeight;
        return (xTable, yTable);
    }

    protected virtual void Dispose(bool disposing)
    {
        ComHosting.Trace();
        try
        {
            if (!_disposedValue)
            {
                if (disposing)
                {
                    // dispose managed state (managed objects)
                    var dxgiManager = _dxgiManager;
                    if (_deviceHandle != 0 && dxgiManager != null)
                    {
                        dxgiManager.Object.CloseDeviceHandle(_deviceHandle);
                    }

                    _whiteBrush.SafeDispose();
                    _blockBrushes.Dispose();
                    _bitmap.SafeDispose();
                    _texture.SafeDispose();
                    _textFormat.SafeDispose();
                    _dwrite.SafeDispose();
                    _renderTarget.SafeDispose();
                    _converter.SafeDispose();
                    _sharedFrames.Dispose();
                }

                // free unmanaged resources (unmanaged objects) and override finalizer
                // set large fields to null
                _disposedValue = true;
                ComHosting.Trace("Disposed");
            }
        }
        catch (Exception e)
        {
            ComHosting.Trace(e.ToString());
            throw;
        }
    }

    ~FrameGenerator() { Dispose(disposing: false); }
    public void Dispose() { Dispose(disposing: true); GC.SuppressFinalize(this); }
}
