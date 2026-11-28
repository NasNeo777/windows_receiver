namespace VCamNetSampleSourceAOT;

/// <summary>
/// A media type handler that only offers the size the phone really sends.
///
/// Media Foundation ships a default handler that lets a consumer pick any
/// size it likes. A consumer like HALCON then opens the camera in 4K while
/// the phone streams a much smaller picture, and every frame has to be
/// scaled on the way out. That scaling is expensive and makes the picture
/// stutter, and the consumer never finds out that it asked for a size the
/// camera cannot deliver.
///
/// This handler offers the published frame size and nothing else, so the
/// consumer either opens the camera in the size the phone really sends, or
/// the negotiation fails and the user is told to reopen the capture handle.
/// </summary>
[GeneratedComClass]
public partial class LiveSizeMediaTypeHandler : IMFMediaTypeHandler
{
    private readonly object _gate = new();
    private readonly List<IMFMediaType> _mediaTypes = [];
    private IMFMediaType? _current;

    /// <summary>
    /// The size the camera exposes. It is read when a media type is asked
    /// for, so a consumer that opens the camera later gets the size the
    /// phone is sending at that moment.
    /// </summary>
    private readonly Func<(int Width, int Height)> _sizeProvider;

    public LiveSizeMediaTypeHandler(Func<(int Width, int Height)> sizeProvider)
    {
        _sizeProvider = sizeProvider;
    }

    public HRESULT GetMediaTypeCount(out uint pCount)
    {
        pCount = 1;
        return Constants.S_OK;
    }

    public HRESULT GetMajorType(out Guid pMajorType)
    {
        pMajorType = Constants.MFMediaType_Video;
        return Constants.S_OK;
    }

    public HRESULT GetMediaTypeByIndex(uint index, out IMFMediaType pType)
    {
        pType = null!;
        if (index != 0) return Constants.E_INVALIDARG;

        var (width, height) = _sizeProvider();
        if (width <= 0 || height <= 0) return Constants.E_FAIL;

        Functions.MFCreateMediaType(out var obj).ThrowOnError();
        var type = new ComObject<IMFMediaType>(obj);
        type.Set(Constants.MF_MT_MAJOR_TYPE, Constants.MFMediaType_Video);
        type.Set(Constants.MF_MT_SUBTYPE, Constants.MFVideoFormat_RGB32);
        type.SetSize(Constants.MF_MT_FRAME_SIZE, (uint)width, (uint)height);
        type.Set(Constants.MF_MT_DEFAULT_STRIDE, (uint)width * 4u);
        type.Set(Constants.MF_MT_INTERLACE_MODE, (uint)MFVideoInterlaceMode.MFVideoInterlace_Progressive);
        type.Set(Constants.MF_MT_ALL_SAMPLES_INDEPENDENT, 1u);
        type.SetRatio(Constants.MF_MT_FRAME_RATE, 30, 1);
        type.Set(Constants.MF_MT_AVG_BITRATE, (uint)(width * 4 * height * 8 * 30));
        type.SetRatio(Constants.MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
        pType = type.Object;
        return Constants.S_OK;
    }

    public HRESULT GetCurrentMediaType(out IMFMediaType pType)
    {
        pType = null!;
        lock (_gate)
        {
            if (_current != null)
            {
                pType = _current;
                return Constants.S_OK;
            }
        }

        var hr = GetMediaTypeByIndex(0, out pType);
        if (hr.IsError) return hr;
        lock (_gate) _current = pType;
        return Constants.S_OK;
    }

    public HRESULT SetCurrentMediaType(IMFMediaType? pType)
    {
        if (pType == null) return Constants.E_POINTER;

        // Only the size the camera really delivers is accepted. A consumer
        // that asks for a different size has to reopen the camera, because
        // the picture would have to be scaled on every frame.
        var (width, height) = _sizeProvider();
        if (!TryGetFrameSize(pType, out var requestedWidth, out var requestedHeight))
        {
            return Constants.MF_E_INVALIDMEDIATYPE;
        }

        if (requestedWidth != (uint)width || requestedHeight != (uint)height)
        {
            ComHosting.Trace(
                $"Requested size {requestedWidth}x{requestedHeight} is not the published size " +
                $"{width}x{height}. The capture handle has to be reopened.");
            return Constants.MF_E_INVALIDMEDIATYPE;
        }

        lock (_gate) _current = pType;
        return Constants.S_OK;
    }

    public unsafe HRESULT IsMediaTypeSupported(IMFMediaType pType, nint pTypeSupport)
    {
        // The support value is written through a pointer, because that is how
        // the interface declares it. Zero means the type is not supported,
        // one means it is.
        if (pTypeSupport == 0) return Constants.E_POINTER;
        if (pType == null) return Constants.E_POINTER;

        var (width, height) = _sizeProvider();
        if (!TryGetFrameSize(pType, out var requestedWidth, out var requestedHeight))
        {
            return Constants.MF_E_INVALIDMEDIATYPE;
        }

        if (requestedWidth == (uint)width && requestedHeight == (uint)height)
        {
            *(int*)pTypeSupport = 1;
        }

        // The size the consumer asked for is not the size the camera
        // delivers. It stays reported as not supported, so the consumer opens
        // the camera in the published size instead of getting a picture that
        // has to be scaled on every frame.
        return Constants.S_OK;
    }

    public HRESULT GetMediaTypeHandlerFlags(out uint pdwFlags)
    {
        // The handler does not need to be reset when the stream is stopped.
        pdwFlags = 0;
        return Constants.S_OK;
    }

    private static bool TryGetFrameSize(IMFMediaType type, out uint width, out uint height)
    {
        width = 0;
        height = 0;
        if (type.GetUINT64(Constants.MF_MT_FRAME_SIZE, out var packed).IsError) return false;
        width = (uint)(packed & 0xFFFFFFFF);
        height = (uint)(packed >> 32);
        return width > 0 && height > 0;
    }
}
