namespace VCamNetSampleSourceAOT;

[GeneratedComClass]
public partial class MediaStream : IMFAttributes, IMFMediaStream2, IMFMediaStream, IMFMediaEventGenerator, IKsControl, IDisposable
{
    public const int NUM_IMAGE_COLS = 1920;
    public const int NUM_IMAGE_ROWS = 1080;
    public const int NUM_ALLOCATOR_SAMPLES = 10;

    internal MFAttributes _attributes; // if we derive from it, C#/WinRT doesn't see it for some reason
    private readonly Lock _lock = new();
    private IComObject<IMFMediaEvent>? _forwardedEvent;
    private readonly MediaSource _source;
    private IComObject<IMFMediaEventQueue>? _queue;
    private IComObject<IMFStreamDescriptor>? _descriptor;
    private IComObject<IMFVideoSampleAllocatorEx>? _allocator;
    private MF_STREAM_STATE _state;
    private Guid _format;
    private FrameGenerator _generator = new();
    private long _requestCount;
    private readonly Queue<(long Id, nint Token)> _pendingSamples = new();
    private Timer? _sampleTimer;
    private bool _disposed;
    private const long SampleDuration = 333333;
    private long _nextSampleTime;

    // The receiver publishes the phone capture size here. The virtual camera
    // exposes the same resolution so HALCON receives the real frame size.
    internal int OutputWidth { get; private set; } = NUM_IMAGE_COLS;
    internal int OutputHeight { get; private set; } = NUM_IMAGE_ROWS;

    private readonly SharedFrameReader _sharedFrames = new();

    public MediaStream(MediaSource source, uint index)
    {
        try
        {
            ArgumentNullException.ThrowIfNull(source);
            _attributes = new MFAttributes(nameof(MediaStream));
            _source = source;
            CaptureDiagnostics.Write($"stream-created dll={ComHosting.DllPath}");
            _sampleTimer = new Timer(_ => ProcessPendingSample(), null, Timeout.Infinite, Timeout.Infinite);

            // The output size has to match the frame the receiver publishes,
            // otherwise Media Foundation negotiates a resolution the real frame
            // does not match and the picture has to be scaled on every frame,
            // which is slow and makes the picture stutter.
            var (outputWidth, outputHeight) = ResolveOutputSize();
            OutputWidth = outputWidth;
            OutputHeight = outputHeight;

            _attributes.Set(Constants.MF_DEVICESTREAM_STREAM_CATEGORY, Constants.PINNAME_VIDEO_CAPTURE);
            _attributes.Set(Constants.MF_DEVICESTREAM_STREAM_ID, index);
            _attributes.Set(Constants.MF_DEVICESTREAM_FRAMESERVER_SHARED, 1u);
            _attributes.Set(Constants.MF_DEVICESTREAM_ATTRIBUTE_FRAMESOURCE_TYPES, (uint)MFFrameSourceTypes.MFFrameSourceTypes_Color);

            Functions.MFCreateEventQueue(out var queue).ThrowOnError();
            _queue = new ComObject<IMFMediaEventQueue>(queue);

            // set 1 here to force RGB32 only
            var mediaTypes = new IMFMediaType[1];

            // RGB
            Functions.MFCreateMediaType(out var rgbObj).ThrowOnError();
            using var rgbType = new ComObject<IMFMediaType>(rgbObj);
            rgbType.Set(Constants.MF_MT_MAJOR_TYPE, Constants.MFMediaType_Video);
            rgbType.Set(Constants.MF_MT_SUBTYPE, Constants.MFVideoFormat_RGB32);
            rgbType.SetSize(Constants.MF_MT_FRAME_SIZE, (uint)OutputWidth, (uint)OutputHeight);
            rgbType.Set(Constants.MF_MT_DEFAULT_STRIDE, (uint)OutputWidth * 4u);
            rgbType.Set(Constants.MF_MT_INTERLACE_MODE, (uint)MFVideoInterlaceMode.MFVideoInterlace_Progressive);
            rgbType.Set(Constants.MF_MT_ALL_SAMPLES_INDEPENDENT, 1u);
            rgbType.SetRatio(Constants.MF_MT_FRAME_RATE, 30, 1);
            var bitrate = (uint)Math.Min(uint.MaxValue, (long)OutputWidth * 4 * OutputHeight * 8 * 30);
            rgbType.Set(Constants.MF_MT_AVG_BITRATE, (uint)bitrate);
            rgbType.SetRatio(Constants.MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
            mediaTypes[0] = rgbType.Object;

            // NV12
            ComObject<IMFMediaType>? nv12Type = null!;
            if (mediaTypes.Length > 1)
            {
                Functions.MFCreateMediaType(out var nv12Obj).ThrowOnError();
                nv12Type = new ComObject<IMFMediaType>(nv12Obj);
                nv12Type.Set(Constants.MF_MT_MAJOR_TYPE, Constants.MFMediaType_Video);
                nv12Type.Set(Constants.MF_MT_SUBTYPE, Constants.MFVideoFormat_NV12);
                nv12Type.SetSize(Constants.MF_MT_FRAME_SIZE, (uint)OutputWidth, (uint)OutputHeight);
                nv12Type.Set(Constants.MF_MT_DEFAULT_STRIDE, (uint)(OutputWidth * 3 / 2));
                nv12Type.Set(Constants.MF_MT_INTERLACE_MODE, (uint)MFVideoInterlaceMode.MFVideoInterlace_Progressive);
                nv12Type.Set(Constants.MF_MT_ALL_SAMPLES_INDEPENDENT, 1u);
                nv12Type.SetRatio(Constants.MF_MT_FRAME_RATE, 30, 1);
                bitrate = (uint)Math.Min(uint.MaxValue, (long)OutputWidth * 3 * OutputHeight * 8 * 30 / 2);
                nv12Type.Set(Constants.MF_MT_AVG_BITRATE, (uint)bitrate);
                nv12Type.SetRatio(Constants.MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
                mediaTypes[1] = nv12Type.Object;
            }

            Functions.MFCreateStreamDescriptor(index, mediaTypes.Length(), mediaTypes, out var descriptor).ThrowOnError();
            descriptor.GetMediaTypeHandler(out var obj).ThrowOnError();
            using var handler = new ComObject<IMFMediaTypeHandler>(obj);
            handler.Object.SetCurrentMediaType(mediaTypes[0]).ThrowOnError();
            _descriptor = new ComObject<IMFStreamDescriptor>(descriptor);

            mediaTypes.Dispose();
        }
        catch (Exception e)
        {
            ComHosting.Trace(e.ToString());
            throw;
        }
    }

    /// <summary>
    /// Reads the picture size out of a media type.
    ///
    /// The size is stored as one 64 bit value that carries the width in the
    /// upper and the height in the lower half, so it has to be unpacked.
    /// </summary>
    private static bool TryGetFrameSize(IMFMediaType type, out uint width, out uint height)
    {
        width = 0;
        height = 0;
        if (type.GetUINT64(Constants.MF_MT_FRAME_SIZE, out var packed).IsError) return false;
        width = (uint)(packed >> 32);
        height = (uint)(packed & 0xFFFFFFFF);
        return width > 0 && height > 0;
    }

    /// <summary>
    /// The size the virtual camera exposes, which is the size the receiver
    /// publishes.
    ///
    /// The live frame wins, so the camera always shows the picture in the
    /// resolution the phone really sends. The configured size is only the
    /// fallback for the moment before the phone starts streaming.
    /// </summary>
    private (int Width, int Height) ResolveOutputSize()
    {
        var (frameWidth, frameHeight) = _sharedFrames.CurrentFrameSize();
        if (frameWidth > 0 && frameHeight > 0) return (frameWidth, frameHeight);

        var (configuredWidth, configuredHeight) = CameraOutputConfig.Read();
        if (configuredWidth > 0 && configuredHeight > 0) return (configuredWidth, configuredHeight);

        return (NUM_IMAGE_COLS, NUM_IMAGE_ROWS);
    }

    public HRESULT Start(IMFMediaType? type)
    {
        lock (_lock) return StartCore(type);
    }

    private HRESULT StartCore(IMFMediaType? type)
    {
        if (_disposed) return Constants.MF_E_SHUTDOWN;
        if (type == null)
        {
            if (_descriptor == null) return Constants.MF_E_SHUTDOWN;
            _descriptor.Object.GetMediaTypeHandler(out var handlerObject).ThrowOnError();
            using var handler = new ComObject<IMFMediaTypeHandler>(handlerObject);
            handler.Object.GetCurrentMediaType(out var typeObject).ThrowOnError();
            using var currentType = new ComObject<IMFMediaType>(typeObject);
            return StartCore(currentType.Object);
        }
        var queue = _queue;
        var allocator = _allocator;
        if (queue == null || allocator == null)
        {
            ComHosting.Trace($"MF_E_SHUTDOWN");
            return Constants.MF_E_SHUTDOWN;
        }

        // The output size has to stay exactly as it was advertised in the
        // media type. The sample allocator sizes its buffers from that type,
        // so a different size here would make the frame data get truncated
        // and the picture would break up.
        allocator.Object.InitializeSampleAllocator(NUM_ALLOCATOR_SAMPLES, type).ThrowOnError();

        if (type != null)
        {
            type.GetGUID(Constants.MF_MT_SUBTYPE, out _format).ThrowOnError();
            ComHosting.Trace("Format: " + _format.GetName());
        }

        // The size the consumer agreed on is the one the sample buffers were
        // allocated with, so it is the size the frames have to be written in.
        // When the phone changed the capture size, the consumer still holds
        // the old media type. Writing the new size into the old buffers
        // would cut the picture short, and scaling the frame into the old
        // size on every frame is what made the picture stutter.
        //
        // The stream is started anyway, but the frames are written in the
        // size the consumer asked for, and the mismatch is logged, so the
        // user can see that the grabber has to be reopened.
        if (type != null && TryGetFrameSize(type, out var width, out var height))
        {
            if (width != (uint)OutputWidth || height != (uint)OutputHeight)
            {
                ComHosting.Trace(
                    $"Requested size {width}x{height} does not match the published frame " +
                    $"{OutputWidth}x{OutputHeight}. The capture handle has to be reopened.");
                OutputWidth = (int)width;
                OutputHeight = (int)height;
            }
        }

        // at this point, set D3D manager may have not been called
        // so we want to create a D2D1 renter target anyway
        _generator.EnsureRenderTarget((uint)OutputWidth, (uint)OutputHeight).ThrowOnError();

        queue.Object.QueueEventParamVar((uint)MF_EVENT_TYPE.MEStreamStarted, Guid.Empty, Constants.S_OK, 0).ThrowOnError();
        _state = MF_STREAM_STATE.MF_STREAM_STATE_RUNNING;
        _nextSampleTime = Functions.MFGetSystemTime();
        if (_pendingSamples.Count > 0) _sampleTimer?.Change(0, Timeout.Infinite);
        ComHosting.Trace("Started");
        return Constants.S_OK;
    }

    public HRESULT Stop()
    {
        lock (_lock) return StopCore();
    }

    private HRESULT StopCore()
    {
        _sampleTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        ClearPendingSamples();
        var queue = _queue;
        var allocator = _allocator;
        if (queue == null || allocator == null)
        {
            ComHosting.Trace($"MF_E_SHUTDOWN");
            return Constants.MF_E_SHUTDOWN;
        }

        allocator.Object.UninitializeSampleAllocator();
        queue.Object.QueueEventParamVar((uint)MF_EVENT_TYPE.MEStreamStopped, Guid.Empty, Constants.S_OK, 0).ThrowOnError();
        _state = MF_STREAM_STATE.MF_STREAM_STATE_STOPPED;
        return Constants.S_OK;
    }

    public static MFSampleAllocatorUsage GetAllocatorUsage() => MFSampleAllocatorUsage.MFSampleAllocatorUsage_UsesProvidedAllocator;
    public HRESULT SetAllocator(nint allocator)
    {
        if (allocator == 0)
        {
            ComHosting.Trace($"E_POINTER");
            return Constants.E_POINTER;
        }

        // SetAllocator borrows this pointer. FromPointer consumes an owned
        // reference, so retain our own reference before wrapping it.
        Marshal.AddRef(allocator);
        var previous = _allocator;
        _allocator = DirectN.Extensions.Com.ComObject.FromPointer<IMFVideoSampleAllocatorEx>(allocator);
        previous?.Dispose();
        if (_allocator == null)
        {
            ComHosting.Trace($"E_NOINTERFACE");
            return Constants.E_NOINTERFACE;
        }
        return Constants.S_OK;
    }

    public HRESULT Set3DManager(nint manager)
    {
        var allocator = _allocator;
        if (allocator == null)
        {
            ComHosting.Trace($"E_POINTER");
            return Constants.E_POINTER;
        }

        // Keep system-memory RGB32 samples. HALCON's MediaFoundation producer
        // consumes them directly and the shared-frame reader stays independent
        // from the camera host's D3D device.
        return Constants.S_OK;
    }

    public HRESULT BeginGetEvent(IMFAsyncCallback callback, nint state)
    {
        IComObject<IMFMediaEventQueue>? lease;
        lock (_lock)
        {
            if (_queue == null) { return Constants.MF_E_SHUTDOWN; }
            lease = DirectN.Extensions.Com.ComObject.FromPointer<IMFMediaEventQueue>(
                DirectN.Extensions.Com.ComObject.GetOrCreateComInstance(_queue));
        }
        using (lease)
        {
            if (lease == null) { return Constants.MF_E_SHUTDOWN; }
            var hr = lease.Object.BeginGetEvent(callback, state);
            return hr;
        }
    }

    public HRESULT EndGetEvent(IMFAsyncResult result, out IMFMediaEvent evt)
    {
        IComObject<IMFMediaEventQueue>? lease;
        lock (_lock)
        {
            if (_queue == null) { evt = null!; return Constants.MF_E_SHUTDOWN; }
            lease = DirectN.Extensions.Com.ComObject.FromPointer<IMFMediaEventQueue>(
                DirectN.Extensions.Com.ComObject.GetOrCreateComInstance(_queue));
        }
        using (lease)
        {
            if (lease == null) { evt = null!; return Constants.MF_E_SHUTDOWN; }
            var hr = lease.Object.EndGetEvent(result, out evt);
            // Keep the current out object alive through native marshalling.
            // The next event retrieval releases this local reference; native
            // consumers retain their own references to the previous event.
            if (!hr.IsError && evt != null)
                Interlocked.Exchange(ref _forwardedEvent, new ComObject<IMFMediaEvent>(evt))?.Dispose();
            return hr;
        }
    }

    public HRESULT GetEvent(MEDIA_EVENT_GENERATOR_GET_EVENT_FLAGS flags, out IMFMediaEvent evt)
    {
        // GetEvent may block until another thread queues an event. Keep a
        // private COM reference, then release the producer lock before waiting.
        IComObject<IMFMediaEventQueue>? lease;
        lock (_lock)
        {
            if (_queue == null) { evt = null!; return Constants.MF_E_SHUTDOWN; }
            lease = DirectN.Extensions.Com.ComObject.FromPointer<IMFMediaEventQueue>(
                DirectN.Extensions.Com.ComObject.GetOrCreateComInstance(_queue));
        }
        using (lease)
        {
            if (lease == null) { evt = null!; return Constants.MF_E_SHUTDOWN; }
            var hr = lease.Object.GetEvent((uint)flags, out evt);
            if (!hr.IsError && evt != null)
                Interlocked.Exchange(ref _forwardedEvent, new ComObject<IMFMediaEvent>(evt))?.Dispose();
            return hr;
        }
    }

    public HRESULT GetMediaSource(out IMFMediaSource mediaSource)
    {
        ComHosting.Trace();
        lock (_lock)
        {
            var source = _source;
            if (source == null)
            {
                mediaSource = null!;
                return Constants.MF_E_SHUTDOWN;
            }

            mediaSource = source;
            var hr = Constants.S_OK;
            ComHosting.Trace($" => {hr}");
            return hr;
        }
    }

    public HRESULT GetStreamDescriptor(out IMFStreamDescriptor streamDescriptor)
    {
        ComHosting.Trace();
        try
        {
            lock (_lock)
            {
                var descriptor = _descriptor;
                if (descriptor == null)
                {
                    streamDescriptor = null!;
                    return Constants.MF_E_SHUTDOWN;
                }

                streamDescriptor = descriptor.Object;
                var hr = Constants.S_OK;
                ComHosting.Trace($" => {hr}");
                return hr;
            }
        }
        catch (Exception e)
        {
            ComHosting.Trace(e.ToString());
            throw;
        }
    }

    public HRESULT GetStreamState(out MF_STREAM_STATE value)
    {
        value = _state;
        ComHosting.Trace($"value:{value}");
        return Constants.S_OK;
    }

    public HRESULT KsEvent(in KSIDENTIFIER Event, uint EventLength, nint EventData, uint DataLength, out uint BytesReturned)
    {
        ComHosting.Trace($"Stream Event:{Event.GetDebugName()} Length:{EventLength} DataLength:{DataLength}");
        BytesReturned = 0;
        return HRESULT.FromWin32(WIN32_ERROR.ERROR_SET_NOT_FOUND);
    }

    public HRESULT KsMethod(in KSIDENTIFIER Method, uint MethodLength, nint MethodData, uint DataLength, out uint BytesReturned)
    {
        ComHosting.Trace($"Stream Method:{Method.GetDebugName()} Length:{MethodLength} DataLength:{DataLength}");
        BytesReturned = 0;
        return HRESULT.FromWin32(WIN32_ERROR.ERROR_SET_NOT_FOUND);
    }

    public HRESULT KsProperty(in KSIDENTIFIER Property, uint PropertyLength, nint PropertyData, uint DataLength, out uint BytesReturned)
    {
        ComHosting.Trace($"Stream Property:{Property.GetDebugName()} Length:{PropertyLength} DataLength:{DataLength}");
        BytesReturned = 0;
        return HRESULT.FromWin32(WIN32_ERROR.ERROR_SET_NOT_FOUND);
    }

    public HRESULT QueueEvent(uint type, in Guid extendedType, HRESULT hrStatus, nint value)
    {
        ComHosting.Trace($"type:{type} extendedType:{extendedType.GetName()} value:{value}");
        try
        {
            lock (_lock)
            {
                var queue = _queue;
                if (queue == null)
                {
                    ComHosting.Trace($"MF_E_SHUTDOWN");
                    return Constants.MF_E_SHUTDOWN;
                }

                var hr = queue.Object.QueueEventParamVar(type, extendedType, hrStatus, value);
                ComHosting.Trace($" => {hr}");
                return hr;
            }
        }
        catch (Exception e)
        {
            ComHosting.Trace(e.ToString());
            throw;
        }
    }

    public HRESULT RequestSample(nint token)
    {
        lock (_lock)
        {
            if (_disposed || _queue == null || _allocator == null) return Constants.MF_E_SHUTDOWN;
            if (_state != MF_STREAM_STATE.MF_STREAM_STATE_RUNNING) return Constants.MF_E_INVALIDREQUEST;
            if (_pendingSamples.Count >= 64) return Constants.MF_E_NOTACCEPTING;
            if (token != 0) Marshal.AddRef(token);
            var request = Interlocked.Increment(ref _requestCount);
            _pendingSamples.Enqueue((request, token));
            if (_pendingSamples.Count == 1) ScheduleNextSample();
            return Constants.S_OK;
        }
    }

    private void ScheduleNextSample()
    {
        if (_disposed || _state != MF_STREAM_STATE.MF_STREAM_STATE_RUNNING || _pendingSamples.Count == 0) return;
        var delay = Math.Max(0, (_nextSampleTime - Functions.MFGetSystemTime() + 9999) / 10000);
        _sampleTimer?.Change((int)Math.Min(delay, 1000), Timeout.Infinite);
    }

    private void ClearPendingSamples()
    {
        while (_pendingSamples.TryDequeue(out var request))
            if (request.Token != 0) Marshal.Release(request.Token);
    }

    private void ProcessPendingSample()
    {
        lock (_lock)
        {
            if (_disposed || _state != MF_STREAM_STATE.MF_STREAM_STATE_RUNNING || _pendingSamples.Count == 0) return;
            var request = _pendingSamples.Peek();
            var stage = "allocate";
            var trace = request.Id <= 32 || request.Id % 300 == 0;
            var completed = false;
            try
            {
                var queue = _queue;
                var allocator = _allocator;
                if (queue == null || allocator == null) return;
                if (trace) CaptureDiagnostics.Write($"request={request.Id} stage=allocate pending={_pendingSamples.Count}");
                var hr = allocator.Object.AllocateSample(out var sample);
                if (hr == Constants.MF_E_SAMPLEALLOCATOR_EMPTY)
                {
                    // Backpressure is temporary. Keep both request and token;
                    // retry on a later tick, allowing the consumer to release.
                    CaptureDiagnostics.Write($"request={request.Id} stage=backpressure pending={_pendingSamples.Count}");
                    return;
                }
                hr.ThrowOnError();
                using var inputSample = new ComObject<IMFSample>(sample);
                var now = Functions.MFGetSystemTime();
                sample.SetSampleTime(now).ThrowOnError();
                sample.SetSampleDuration(SampleDuration).ThrowOnError();
                stage = "generate";
                if (trace) CaptureDiagnostics.Write($"request={request.Id} stage=generate");
                var outputSample = _generator.Generate(inputSample, _format);
                try
                {
                    if (request.Token != 0) outputSample.Object.SetUnknown(Constants.MFSampleExtension_Token, request.Token).ThrowOnError();
                    stage = "queue";
                    DirectN.Extensions.Com.ComObject.WithComInstance(outputSample, unknown =>
                        queue.Object.QueueEventParamUnk((uint)MF_EVENT_TYPE.MEMediaSample, Guid.Empty, Constants.S_OK, unknown).ThrowOnError());
                }
                finally
                {
                    // Generate normally returns inputSample itself. Own it once.
                    if (!ReferenceEquals(outputSample, inputSample)) outputSample.Dispose();
                }
                completed = true;
                if (trace) CaptureDiagnostics.Write($"request={request.Id} stage=done sampleTime={now}");
            }
            catch (Exception error)
            {
                completed = true;
                CaptureDiagnostics.Write($"request={request.Id} stage={stage} error={error}");
                // An accepted async request must fail through the event queue.
                _queue?.Object.QueueEventParamVar((uint)MF_EVENT_TYPE.MEError, Guid.Empty, new HRESULT(error.HResult), 0);
            }
            finally
            {
                if (completed)
                {
                    _pendingSamples.Dequeue();
                    if (request.Token != 0) Marshal.Release(request.Token);
                }
                // Never burst ten samples into the downstream pool. Use the
                // advertised frame interval, including when allocation retries.
                _nextSampleTime = Math.Max(_nextSampleTime + SampleDuration, Functions.MFGetSystemTime() + 10000);
                ScheduleNextSample();
            }
        }
    }

    public HRESULT SetStreamState(MF_STREAM_STATE value)
    {
        lock (_lock) return SetStreamStateCore(value);
    }

    private HRESULT SetStreamStateCore(MF_STREAM_STATE value)
    {
        ComHosting.Trace($"value:{value}");
        try
        {
            if (_state != value)
            {
                switch (value)
                {
                    case MF_STREAM_STATE.MF_STREAM_STATE_STOPPED:
                        return Stop();

                    case MF_STREAM_STATE.MF_STREAM_STATE_PAUSED:
                        if (_state != MF_STREAM_STATE.MF_STREAM_STATE_RUNNING)
                        {
                            ComHosting.Trace($"MF_E_INVALID_STATE_TRANSITION");
                            return Constants.MF_E_INVALID_STATE_TRANSITION;
                        }

                        _state = value;
                        _sampleTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                        break;

                    case MF_STREAM_STATE.MF_STREAM_STATE_RUNNING:
                        if (_state == MF_STREAM_STATE.MF_STREAM_STATE_PAUSED)
                        {
                            _state = value;
                            _nextSampleTime = Functions.MFGetSystemTime();
                            ScheduleNextSample();
                            return Constants.S_OK;
                        }
                        return Start(null);

                    default:
                        ComHosting.Trace($"MF_E_INVALID_STATE_TRANSITION");
                        return Constants.MF_E_INVALID_STATE_TRANSITION;
                }
            }
            return Constants.S_OK;
        }
        catch (Exception e)
        {
            ComHosting.Trace(e.ToString());
            throw;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _sampleTimer?.Dispose();
            _sampleTimer = null;
            ClearPendingSamples();
            _queue?.Object.Shutdown();
            Interlocked.Exchange(ref _forwardedEvent, null)?.Dispose();
            Interlocked.Exchange(ref _attributes!, null)?.Dispose();
            Interlocked.Exchange(ref _descriptor!, null)?.Dispose();
            Interlocked.Exchange(ref _queue!, null)?.Dispose();
            Interlocked.Exchange(ref _allocator!, null)?.Dispose();
            Interlocked.Exchange(ref _generator!, null)?.Dispose();
            _sharedFrames.Dispose();
        }
        GC.SuppressFinalize(this);
    }

    HRESULT IMFAttributes.Compare(IMFAttributes? pTheirs, MF_ATTRIBUTES_MATCH_TYPE MatchType, out BOOL pbResult) => ((IMFAttributes)_attributes).Compare(pTheirs, MatchType, out pbResult);
    HRESULT IMFAttributes.CompareItem(in Guid guidKey, in PROPVARIANT Value, out BOOL pbResult) => ((IMFAttributes)_attributes).CompareItem(guidKey, Value, out pbResult);
    HRESULT IMFAttributes.CopyAllItems(IMFAttributes? pDest) => ((IMFAttributes)_attributes).CopyAllItems(pDest);
    HRESULT IMFAttributes.DeleteAllItems() => ((IMFAttributes)_attributes).DeleteAllItems();
    HRESULT IMFAttributes.DeleteItem(in Guid guidKey) => ((IMFAttributes)_attributes).DeleteItem(guidKey);
    HRESULT IMFAttributes.GetAllocatedBlob(in Guid guidKey, out nint ppBuf, out uint pcbSize) => ((IMFAttributes)_attributes).GetAllocatedBlob(guidKey, out ppBuf, out pcbSize);
    HRESULT IMFAttributes.GetAllocatedString(in Guid guidKey, out PWSTR ppwszValue, out uint pcchLength) => ((IMFAttributes)_attributes).GetAllocatedString(guidKey, out ppwszValue, out pcchLength);
    HRESULT IMFAttributes.GetBlob(in Guid guidKey, nint pBuf, uint cbBufSize, nint pcbBlobSize) => ((IMFAttributes)_attributes).GetBlob(guidKey, pBuf, cbBufSize, pcbBlobSize);
    HRESULT IMFAttributes.GetBlobSize(in Guid guidKey, out uint pcbBlobSize) => ((IMFAttributes)_attributes).GetBlobSize(guidKey, out pcbBlobSize);
    HRESULT IMFAttributes.GetCount(out uint pcItems) => ((IMFAttributes)_attributes).GetCount(out pcItems);
    HRESULT IMFAttributes.GetDouble(in Guid guidKey, out double pfValue) => ((IMFAttributes)_attributes).GetDouble(guidKey, out pfValue);
    HRESULT IMFAttributes.GetGUID(in Guid guidKey, out Guid pguidValue) => ((IMFAttributes)_attributes).GetGUID(guidKey, out pguidValue);
    HRESULT IMFAttributes.GetItem(in Guid guidKey, nint pValue) => ((IMFAttributes)_attributes).GetItem(guidKey, pValue);
    HRESULT IMFAttributes.GetItemByIndex(uint unIndex, out Guid pguidKey, nint pValue) => ((IMFAttributes)_attributes).GetItemByIndex(unIndex, out pguidKey, pValue);
    HRESULT IMFAttributes.GetItemType(in Guid guidKey, out MF_ATTRIBUTE_TYPE pType) => ((IMFAttributes)_attributes).GetItemType(guidKey, out pType);
    HRESULT IMFAttributes.GetString(in Guid guidKey, PWSTR pwszValue, uint cchBufSize, nint pcchLength) => ((IMFAttributes)_attributes).GetString(guidKey, pwszValue, cchBufSize, pcchLength);
    HRESULT IMFAttributes.GetStringLength(in Guid guidKey, out uint pcchLength) => ((IMFAttributes)_attributes).GetStringLength(guidKey, out pcchLength);
    HRESULT IMFAttributes.GetUINT32(in Guid guidKey, out uint punValue) => ((IMFAttributes)_attributes).GetUINT32(guidKey, out punValue);
    HRESULT IMFAttributes.GetUINT64(in Guid guidKey, out ulong punValue) => ((IMFAttributes)_attributes).GetUINT64(guidKey, out punValue);
    HRESULT IMFAttributes.GetUnknown(in Guid guidKey, in Guid riid, out nint ppv) => ((IMFAttributes)_attributes).GetUnknown(guidKey, riid, out ppv);
    HRESULT IMFAttributes.LockStore() => ((IMFAttributes)_attributes).LockStore();
    HRESULT IMFAttributes.SetBlob(in Guid guidKey, nint pBuf, uint cbBufSize) => ((IMFAttributes)_attributes).SetBlob(guidKey, pBuf, cbBufSize);
    HRESULT IMFAttributes.SetDouble(in Guid guidKey, double fValue) => ((IMFAttributes)_attributes).SetDouble(guidKey, fValue);
    HRESULT IMFAttributes.SetGUID(in Guid guidKey, in Guid guidValue) => ((IMFAttributes)_attributes).SetGUID(guidKey, guidValue);
    HRESULT IMFAttributes.SetItem(in Guid guidKey, in PROPVARIANT Value) => ((IMFAttributes)_attributes).SetItem(guidKey, Value);
    HRESULT IMFAttributes.SetString(in Guid guidKey, PWSTR wszValue) => ((IMFAttributes)_attributes).SetString(guidKey, wszValue);
    HRESULT IMFAttributes.SetUINT32(in Guid guidKey, uint unValue) => ((IMFAttributes)_attributes).SetUINT32(guidKey, unValue);
    HRESULT IMFAttributes.SetUINT64(in Guid guidKey, ulong unValue) => ((IMFAttributes)_attributes).SetUINT64(guidKey, unValue);
    HRESULT IMFAttributes.SetUnknown(in Guid guidKey, nint pUnknown) => ((IMFAttributes)_attributes).SetUnknown(guidKey, pUnknown);
    HRESULT IMFAttributes.UnlockStore() => ((IMFAttributes)_attributes).UnlockStore();
}
