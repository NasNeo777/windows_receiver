using Ant.MobileCamera.Receiver.Models;
using System.IO;
using SIPSorcery.Net;
using SIPSorcery.SIP.App;
using SIPSorceryMedia.Abstractions;
using Vpx.Net;
using System.Threading.Channels;
using System.Net;
using System.Collections.Concurrent;

namespace Ant.MobileCamera.Receiver.Services;

public sealed class WebRtcReceiverService : IAsyncDisposable
{
    private RTCPeerConnection? _peerConnection;
    private Vp8NetVideoEncoderEndPoint? _videoEndPoint;
    private Channel<VideoFrame>? _frames;
    private Task? _frameConsumer;
    private sealed record EncodedFrame(IPEndPoint Endpoint, uint Timestamp, byte[] Data, VideoFormat Format, long Arrived);
    private Channel<EncodedFrame>? _decodeQueue;
    private Task? _decoderTask;
    private GpuVp8Decoder? _gpuDecoder;
    private bool _gpuUnavailable;
    private string _decoderStatus = "CPU VP8";
    private TaskCompletionSource _firstFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task WaitForFirstFrameAsync(TimeSpan timeout) => _firstFrame.Task.WaitAsync(timeout);
    public bool PreferGpuDecoding { get; set; } = true;
    public string? GpuDecoderExecutable { get; set; }
    public string DecoderStatus => _gpuDecoder is { PendingFrames: >= 8, OutputAgeSeconds: > 1 } ?
        "GPU NVDEC 输出停滞，正在恢复" : Volatile.Read(ref _decoderStatus);
    public string DecodeTimingLabel => _gpuDecoder is null ? "解码" : "提交";
    private readonly object _decodeGate = new();
    private bool _waitingForKeyframe;
    private long _lastKeyframeRequest;
    private long _decodeQueueDrops;
    private double _decodeQueueMilliseconds;
    public long DecodeQueueDrops => Interlocked.Read(ref _decodeQueueDrops);
    public double DecodeQueueMilliseconds => Volatile.Read(ref _decodeQueueMilliseconds);
    private long _decodedFrames;
    private long _encodedFrames;
    private int _lastDecodedWidth, _lastDecodedHeight;
    public bool IsConnected => _peerConnection?.connectionState == RTCPeerConnectionState.connected;
    public async Task WaitForChangedFrameAsync(long previousFrames, int width, int height)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        while (DecodedFrames <= previousFrames || (width > 0 && Volatile.Read(ref _lastDecodedWidth) != width) ||
               (height > 0 && Volatile.Read(ref _lastDecodedHeight) != height))
        {
            if (!IsConnected) throw new IOException("视频连接在切换过程中断开。");
            if (System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds > 10) throw new TimeoutException("未收到切换后的新尺寸画面，请查看诊断日志。");
            await Task.Delay(40);
        }
    }
    private double _decodeMilliseconds;
    private Timer? _feedbackTimer;
    private readonly object _feedbackGate = new();
    private TransportFeedback _transportFeedback = new();
    private int _transportExtensionId;
    private uint _remoteVideoSsrc;
    private int _videoPayloadType = -1;
    private readonly RtpFrameContinuityTracker _frameContinuity = new();
    private readonly ConcurrentDictionary<uint, EncodedFrame> _pendingEncodedFrames = new();
    private long _feedbackReports;
    private string _feedbackStatus = "未协商";
    private ReceiverDiagnosticsLog? _sessionLog;
    private Timer? _statisticsTimer;
    private readonly object _statisticsGate = new();
    private int _feedbackSending;
    private long _rtpPackets, _rtpBytes, _feedbackTimestampFallbacks;
    private long _lastPacketTick, _lastEncodedTick, _lastDecodedTick;
    private long _decodeTotalTicks, _decodeMaxTicks, _decodeCount, _queueMaxTicks;
    private long _previousStatsPackets, _previousStatsBytes, _previousStatsEncoded, _previousStatsDecoded, _lastStatisticsTick;
    private long _previousAllocated;
    private double _previousCpuMilliseconds;
    public string? DiagnosticLogPath => _sessionLog?.FilePath;
    public string? DiagnosticLogError => _sessionLog?.Error;
    public string ReadDiagnosticTail() => _sessionLog?.ReadTail() ?? "尚无接收会话日志。";
    public void LogPhoneStats(System.Text.Json.JsonElement data)
    {
        if (_peerConnection is not null) _sessionLog?.Write("phone-stats", data);
    }
    public void LogPreview(string summary)
    {
        if (_peerConnection is not null) _sessionLog?.Write("preview", new { summary });
    }
    public string FeedbackStatus => Volatile.Read(ref _feedbackStatus);
    public long FeedbackReports => Interlocked.Read(ref _feedbackReports);
    public long DecodedFrames => Interlocked.Read(ref _decodedFrames);
    public long EncodedFrames => Interlocked.Read(ref _encodedFrames);
    public double DecodeMilliseconds => Volatile.Read(ref _decodeMilliseconds);
    public event EventHandler<Exception>? FrameProcessingFailed;

    public event EventHandler<VideoFrame>? FrameReady;
    public event EventHandler<RTCPeerConnectionState>? ConnectionStateChanged;

    public async Task<string> CreateOfferAsync()
    {
        await StopAsync();
        try { return await CreateOfferCoreAsync(); }
        catch { await StopAsync(); throw; }
    }

    private async Task<string> CreateOfferCoreAsync()
    {
        _sessionLog = new ReceiverDiagnosticsLog();
        _firstFrame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _gpuUnavailable = false;
        Volatile.Write(ref _decoderStatus, PreferGpuDecoding ? "等待 GPU 解码初始化" : "CPU VP8");
        _sessionLog.Write("session-start", new { process = Environment.ProcessId, codec = "VP8", decoder = DecoderStatus, gpuPreferred = PreferGpuDecoding, decodeQueueCapacity = 8 });
        _previousStatsPackets = Interlocked.Read(ref _rtpPackets);
        _previousStatsBytes = Interlocked.Read(ref _rtpBytes);
        _previousStatsEncoded = EncodedFrames;
        _previousStatsDecoded = DecodedFrames;
        _lastStatisticsTick = System.Diagnostics.Stopwatch.GetTimestamp();
        _previousAllocated = GC.GetTotalAllocatedBytes(false);
        using (var process = System.Diagnostics.Process.GetCurrentProcess()) _previousCpuMilliseconds = process.TotalProcessorTime.TotalMilliseconds;

        var frames = Channel.CreateBounded<VideoFrame>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest,
        });
        _frames = frames;
        _frameConsumer = Task.Run(async () =>
        {
            await foreach (var frame in frames.Reader.ReadAllAsync())
            {
                try { FrameReady?.Invoke(this, frame); }
                catch (Exception error) { FrameProcessingFailed?.Invoke(this, error); }
            }
        });

        var peer = new RTCPeerConnection(null);
        _peerConnection = peer;
        var videoEndPoint = new Vp8NetVideoEncoderEndPoint();
        _videoEndPoint = videoEndPoint;
        videoEndPoint.OnVideoSinkDecodedSample += OnDecodedFrame;
        videoEndPoint.RestrictFormats(format => format.Codec == VideoCodecsEnum.VP8);
        var decodeQueue = Channel.CreateBounded<EncodedFrame>(new BoundedChannelOptions(8)
        {
            SingleReader = false, // Overflow recovery also drains under _decodeGate.
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
        });
        _decodeQueue = decodeQueue;
        _decoderTask = Task.Run(async () =>
        {
            await foreach (var frame in decodeQueue.Reader.ReadAllAsync())
            {
                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                var queuedTicks = started - frame.Arrived;
                ObserveMax(ref _queueMaxTicks, queuedTicks);
                Volatile.Write(ref _decodeQueueMilliseconds, queuedTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
                try { await DecodeFrameAsync(frame, videoEndPoint); }
                catch (Exception error)
                {
                    lock (_decodeGate)
                    {
                        _waitingForKeyframe = true;
                        while (decodeQueue.Reader.TryRead(out _)) Interlocked.Increment(ref _decodeQueueDrops);
                    }
                    _sessionLog?.Write("decode-error", new { error = error.ToString() });
                    FrameProcessingFailed?.Invoke(this, error);
                    RequestKeyframe(peer);
                }
                finally
                {
                    var elapsed = System.Diagnostics.Stopwatch.GetTimestamp() - started;
                    Interlocked.Add(ref _decodeTotalTicks, elapsed);
                    Interlocked.Increment(ref _decodeCount);
                    ObserveMax(ref _decodeMaxTicks, elapsed);
                    Volatile.Write(ref _decodeMilliseconds, elapsed * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
                }
            }
        });

        void DispatchEncodedFrame(EncodedFrame frame)
        {
            if (!_frameContinuity.Consume(frame.Timestamp, out var missingPackets))
            {
                lock (_decodeGate)
                {
                    _waitingForKeyframe = true;
                    while (decodeQueue.Reader.TryRead(out _)) Interlocked.Increment(ref _decodeQueueDrops);
                    Interlocked.Increment(ref _decodeQueueDrops);
                }
                _sessionLog?.Write("damaged-rtp-frame", new { timestamp = frame.Timestamp, missingPackets, action = "drop-and-request-keyframe" });
                RequestKeyframe(peer);
                return;
            }

            // Keep RTP reception and TWCC feedback independent of CPU decoding.
            // A VP8 dependency chain cannot use DropOldest: recover at a keyframe.
            var keyframe = frame.Data.Length > 0 && (frame.Data[0] & 1) == 0;
            lock (_decodeGate)
            {
                if (!ReferenceEquals(peer, _peerConnection)) return;
                if (_waitingForKeyframe && !keyframe)
                {
                    Interlocked.Increment(ref _decodeQueueDrops);
                    return;
                }
                if (keyframe) _waitingForKeyframe = false;
                if (decodeQueue.Writer.TryWrite(frame)) return;
                _waitingForKeyframe = true;
                while (decodeQueue.Reader.TryRead(out _)) Interlocked.Increment(ref _decodeQueueDrops);
                if (keyframe && decodeQueue.Writer.TryWrite(frame)) _waitingForKeyframe = false;
                else Interlocked.Increment(ref _decodeQueueDrops);
                _sessionLog?.Write("decode-queue-overflow", new { capacity = 8, waitingForKeyframe = _waitingForKeyframe, drops = DecodeQueueDrops });
            }
        }

        void TryDispatchEncodedFrame(uint timestamp)
        {
            if (!_frameContinuity.IsReady(timestamp)) return;
            if (_pendingEncodedFrames.TryRemove(timestamp, out var frame)) DispatchEncodedFrame(frame);
        }

        var videoTrack = new MediaStreamTrack(
            videoEndPoint.GetVideoSinkFormats(),
            MediaStreamStatusEnum.RecvOnly);
        videoTrack.HeaderExtensions[3] = new TransportWideCCExtension(3);
        peer.addTrack(videoTrack);
        peer.OnRtpPacketReceived += (_, media, packet) =>
        {
            if (media != SDPMediaTypesEnum.video) return;
            Interlocked.Increment(ref _rtpPackets);
            Interlocked.Add(ref _rtpBytes, packet.Header.Length + packet.Header.PayloadSize);
            Interlocked.Exchange(ref _lastPacketTick, System.Diagnostics.Stopwatch.GetTimestamp());
            if (packet.Header.PayloadType == Volatile.Read(ref _videoPayloadType))
            {
                _frameContinuity.Record(packet.Header.SyncSource, packet.Header.Timestamp,
                    packet.Header.SequenceNumber, packet.Header.MarkerBit != 0);
                if (packet.Header.MarkerBit != 0) TryDispatchEncodedFrame(packet.Header.Timestamp);
            }
            lock (_feedbackGate)
            {
                if (_transportExtensionId == 0) return;
                var sequence = TransportFeedback.ReadSequence(packet.Header.ExtensionProfile, packet.Header.ExtensionPayload, _transportExtensionId);
                if (sequence is null) return;
                if (_remoteVideoSsrc != packet.Header.SyncSource)
                {
                    _remoteVideoSsrc = packet.Header.SyncSource;
                    _transportFeedback = new TransportFeedback();
                }
                var received = packet.Header.ReceivedTime;
                if (received == default) Interlocked.Increment(ref _feedbackTimestampFallbacks);
                var microseconds = received == default ? DateTime.UtcNow.Ticks / 10 : received.ToUniversalTime().Ticks / 10;
                _transportFeedback.Record(sequence.Value, microseconds);
            }
        };
        peer.OnVideoFrameReceived += (endpoint, timestamp, encoded, format) =>
        {
            Interlocked.Increment(ref _encodedFrames);
            Interlocked.Exchange(ref _lastEncodedTick, System.Diagnostics.Stopwatch.GetTimestamp());
            _pendingEncodedFrames[timestamp] = new EncodedFrame(
                endpoint, timestamp, encoded.ToArray(), format, System.Diagnostics.Stopwatch.GetTimestamp());
            TryDispatchEncodedFrame(timestamp);
        };
        peer.OnVideoFormatsNegotiated += formats =>
        {
            var negotiated = formats.First();
            Volatile.Write(ref _videoPayloadType, negotiated.FormatID);
            videoEndPoint.SetVideoSinkFormat(negotiated);
        };
        peer.onconnectionstatechange += state =>
        {
            _sessionLog?.Write("connection-state", new { state = state.ToString() });
            ConnectionStateChanged?.Invoke(this, state);
        };

        _peerConnection = peer;
        _videoEndPoint = videoEndPoint;
        _feedbackTimer = new Timer(_ => SendTransportFeedback(peer), null, 100, 100);
        _statisticsTimer = new Timer(_ => RecordStatistics(), null, 1000, 1000);

        var offer = peer.createOffer();
        await peer.setLocalDescription(offer);
        return peer.localDescription.sdp.ToString();
    }

    public Task ApplyAnswerAsync(string answerSdp)
    {
        var peer = _peerConnection ?? throw new InvalidOperationException("WebRTC 尚未创建 offer。 ");
        var answer = SDP.ParseSDPDescription(answerSdp)
                     ?? throw new InvalidDataException("手机返回的 SDP answer 无效。 ");
        var result = peer.SetRemoteDescription(SdpType.answer, answer);
        if (result != SetDescriptionResultEnum.OK)
            throw new InvalidOperationException($"无法应用 WebRTC answer：{result}");
        var videoSection = false;
        lock (_feedbackGate)
        {
            _transportExtensionId = 0;
            foreach (var line in answerSdp.Split('\n').Select(line => line.Trim()))
            {
                if (line.StartsWith("m=")) videoSection = line.StartsWith("m=video ");
                if (!videoSection || !line.StartsWith("a=extmap:") || !line.Contains("transport-wide-cc")) continue;
                var id = line[9..].Split(' ', '/')[0];
                if (int.TryParse(id, out var parsed) && parsed is > 0 and <= 255) _transportExtensionId = parsed;
            }
            Volatile.Write(ref _feedbackStatus, _transportExtensionId > 0 ? $"TWCC 已协商 ext={_transportExtensionId}" : "对端未协商 TWCC");
        }
        _sessionLog?.Write("feedback-negotiated", new { extensionId = _transportExtensionId, status = FeedbackStatus });
        return Task.CompletedTask;
    }

    private void SendTransportFeedback(RTCPeerConnection peer)
    {
        if (Interlocked.CompareExchange(ref _feedbackSending, 1, 0) != 0) return;
        try
        {
            if (!ReferenceEquals(peer, _peerConnection)) return;
            if (Volatile.Read(ref _waitingForKeyframe)) RequestKeyframe(peer);
            var reports = new List<byte[]>(4);
            lock (_feedbackGate)
            {
                if (!ReferenceEquals(peer, _peerConnection) || _transportExtensionId == 0 || _remoteVideoSsrc == 0) return;
                // Drain enough feedback batches for a high-bitrate frame. A
                // socket write must never hold the RTP reception lock.
                for (var index = 0; index < 8; index++)
                {
                    var report = _transportFeedback.Build(peer.VideoRtcpSession?.Ssrc ?? 0, _remoteVideoSsrc);
                    if (report is null) break;
                    reports.Add(report);
                }
            }
            foreach (var report in reports)
            {
                peer.SendRtcpRaw(SDPMediaTypesEnum.video, report);
                Interlocked.Increment(ref _feedbackReports);
            }
        }
        catch (Exception error)
        {
            Volatile.Write(ref _feedbackStatus, $"TWCC 发送失败：{error.Message}");
            _sessionLog?.Write("feedback-error", new { error = error.ToString() });
        }
        finally { Interlocked.Exchange(ref _feedbackSending, 0); }
    }

    private void RequestKeyframe(RTCPeerConnection peer)
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        var previous = Interlocked.Read(ref _lastKeyframeRequest);
        if (previous != 0 && System.Diagnostics.Stopwatch.GetElapsedTime(previous, now).TotalSeconds < 1) return;
        if (Interlocked.CompareExchange(ref _lastKeyframeRequest, now, previous) != previous) return;
        try
        {
            var remote = peer.VideoRemoteTrack?.Ssrc ?? 0;
            if (remote != 0) peer.SendRtcpFeedback(SDPMediaTypesEnum.video,
                new RTCPFeedback(peer.VideoRtcpSession?.Ssrc ?? 0, remote, PSFBFeedbackTypesEnum.PLI));
            _sessionLog?.Write("keyframe-request", new { sent = remote != 0 });
        }
        catch (Exception error) { FrameProcessingFailed?.Invoke(this, error); }
    }

    private void OnDecodedFrame(
        byte[] sample,
        uint width,
        uint height,
        int stride,
        VideoPixelFormatsEnum pixelFormat)
    {
        if (pixelFormat != VideoPixelFormatsEnum.Bgr || width == 0 || height == 0) return;
        // The decoder owns sample. Copy before returning, then let an independent
        // consumer publish/display only the latest decoded frame. Never queue
        // compressed VP8 frames this way: those have inter-frame dependencies.
        QueueDecodedFrame(new VideoFrame(
            sample.ToArray(),
            checked((int)width),
            checked((int)height),
            stride,
            DateTimeOffset.UtcNow));
    }

    private void QueueDecodedFrame(VideoFrame frame)
    {
        Volatile.Write(ref _lastDecodedWidth, frame.Width);
        Volatile.Write(ref _lastDecodedHeight, frame.Height);
        _firstFrame.TrySetResult();
        Interlocked.Increment(ref _decodedFrames);
        Interlocked.Exchange(ref _lastDecodedTick, System.Diagnostics.Stopwatch.GetTimestamp());
        Volatile.Read(ref _frames)?.Writer.TryWrite(frame);
    }

    private async Task DecodeFrameAsync(EncodedFrame frame, Vp8NetVideoEncoderEndPoint cpu)
    {
        if (PreferGpuDecoding && !_gpuUnavailable)
        {
            var keyframe = GpuVp8Decoder.GetKeyframeSize(frame.Data, out var width, out var height);
            try
            {
                if (_gpuDecoder is not null && keyframe && (_gpuDecoder.Width != width || _gpuDecoder.Height != height))
                {
                    _sessionLog?.Write("gpu-resize", new { oldWidth = _gpuDecoder.Width, oldHeight = _gpuDecoder.Height, width, height });
                    var old = _gpuDecoder; _gpuDecoder = null;
                    await old.DisposeAsync();
                }
                if (_gpuDecoder is null)
                {
                    if (!keyframe) { lock (_decodeGate) _waitingForKeyframe = true; return; }
                    var executable = GpuVp8Decoder.FindExecutable(GpuDecoderExecutable);
                    if (executable is null)
                    {
                        _gpuUnavailable = true;
                        Volatile.Write(ref _decoderStatus, "CPU VP8 · 未找到 FFmpeg，GPU 未启用");
                        _sessionLog?.Write("gpu-unavailable", new { reason = "ffmpeg.exe not found" });
                    }
                    else
                    {
                        GpuVp8Decoder? gpu = null;
                        gpu = new GpuVp8Decoder(executable, width, height, (pixels, w, h) =>
                        {
                            if (!ReferenceEquals(_gpuDecoder, gpu)) return;
                            Volatile.Write(ref _decoderStatus, "GPU NVDEC · VP8（BGR 回读）");
                            QueueDecodedFrame(new VideoFrame(pixels, w, h, w * 3, DateTimeOffset.UtcNow));
                        });
                        _gpuDecoder = gpu;
                        Volatile.Write(ref _decoderStatus, "GPU NVDEC 初始化中");
                        _sessionLog?.Write("gpu-start", new { executable, width, height, codec = "vp8_cuvid" });
                    }
                }
                if (_gpuDecoder is not null)
                {
                    await _gpuDecoder.SubmitAsync(frame.Data);
                    return;
                }
            }
            catch (Exception error)
            {
                _gpuUnavailable = true;
                var failed = _gpuDecoder; _gpuDecoder = null;
                if (failed is not null) await failed.DisposeAsync();
                Volatile.Write(ref _decoderStatus, "CPU VP8 · GPU 失败已回退，详情见日志");
                _sessionLog?.Write("gpu-fallback", new { error = error.ToString() });
                // The CPU decoder has not seen preceding GPU reference frames.
                lock (_decodeGate)
                {
                    _waitingForKeyframe = true;
                    while (_decodeQueue?.Reader.TryRead(out _) == true) Interlocked.Increment(ref _decodeQueueDrops);
                }
                return;
            }
        }
        cpu.GotVideoFrame(frame.Endpoint, frame.Timestamp, frame.Data, frame.Format);
    }

    public async Task StopAsync()
    {
        _firstFrame.TrySetCanceled();
        var statisticsTimer = Interlocked.Exchange(ref _statisticsTimer, null);
        if (statisticsTimer is not null) await statisticsTimer.DisposeAsync();
        var feedbackTimer = Interlocked.Exchange(ref _feedbackTimer, null);
        if (feedbackTimer is not null) await feedbackTimer.DisposeAsync();
        lock (_feedbackGate)
        {
            _transportExtensionId = 0;
            _remoteVideoSsrc = 0;
            _transportFeedback = new TransportFeedback();
            Interlocked.Exchange(ref _feedbackReports, 0);
            Volatile.Write(ref _feedbackStatus, "未协商");
        }
        Volatile.Write(ref _videoPayloadType, -1);
        _frameContinuity.Reset();
        _pendingEncodedFrames.Clear();
        var peer = Interlocked.Exchange(ref _peerConnection, null);
        peer?.Close("receiver stopped");
        lock (_decodeGate)
        {
            Interlocked.Exchange(ref _decodeQueue, null)?.Writer.TryComplete();
            _waitingForKeyframe = false;
            Interlocked.Exchange(ref _lastKeyframeRequest, 0);
        }
        var decoder = Interlocked.Exchange(ref _decoderTask, null);
        if (decoder is not null) await decoder;
        var gpu = _gpuDecoder; _gpuDecoder = null;
        if (gpu is not null) await gpu.DisposeAsync();
        var video = Interlocked.Exchange(ref _videoEndPoint, null);
        if (video is not null)
        {
            video.OnVideoSinkDecodedSample -= OnDecodedFrame;
            video.Dispose();
        }
        Interlocked.Exchange(ref _frames, null)?.Writer.TryComplete();
        var consumer = Interlocked.Exchange(ref _frameConsumer, null);
        if (consumer is not null) await consumer;
        if (_sessionLog is not null)
        {
            _sessionLog.Write("session-stop", new { encoded = EncodedFrames, decoded = DecodedFrames, drops = DecodeQueueDrops });
            await _sessionLog.DisposeAsync();
        }
    }

    private static void ObserveMax(ref long location, long value)
    {
        var previous = Interlocked.Read(ref location);
        while (value > previous)
        {
            var found = Interlocked.CompareExchange(ref location, value, previous);
            if (found == previous) return;
            previous = found;
        }
    }

    private void RecordStatistics()
    {
        if (!Monitor.TryEnter(_statisticsGate)) return;
        try
        {
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            var seconds = Math.Max(0.001, System.Diagnostics.Stopwatch.GetElapsedTime(_lastStatisticsTick, now).TotalSeconds);
            var packets = Interlocked.Read(ref _rtpPackets);
            var bytes = Interlocked.Read(ref _rtpBytes);
            var encoded = EncodedFrames;
            var decoded = DecodedFrames;
            var decodeCount = Interlocked.Exchange(ref _decodeCount, 0);
            var decodeTicks = Interlocked.Exchange(ref _decodeTotalTicks, 0);
            var decodeMax = Interlocked.Exchange(ref _decodeMaxTicks, 0);
            var queueMax = Interlocked.Exchange(ref _queueMaxTicks, 0);
            var allocated = GC.GetTotalAllocatedBytes(false);
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            var cpu = process.TotalProcessorTime.TotalMilliseconds;
            double? Age(long timestamp) => timestamp == 0 ? null : System.Diagnostics.Stopwatch.GetElapsedTime(timestamp, now).TotalMilliseconds;
            _sessionLog?.Write("metrics", new
            {
                intervalSeconds = seconds,
                rtpPacketsPerSecond = (packets - _previousStatsPackets) / seconds,
                rtpKbps = (bytes - _previousStatsBytes) * 8 / seconds / 1000,
                completeFramesPerSecond = (encoded - _previousStatsEncoded) / seconds,
                decodedFramesPerSecond = (decoded - _previousStatsDecoded) / seconds,
                decodeAverageMs = decodeCount == 0 ? 0 : decodeTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / decodeCount,
                decoder = DecoderStatus,
                timingKind = DecodeTimingLabel,
                decodeMaxMs = decodeMax * 1000.0 / System.Diagnostics.Stopwatch.Frequency,
                queueMaxMs = queueMax * 1000.0 / System.Diagnostics.Stopwatch.Frequency,
                queueDepth = _decodeQueue?.Reader.Count ?? 0,
                queueDrops = DecodeQueueDrops,
                waitingForKeyframe = Volatile.Read(ref _waitingForKeyframe),
                packetAgeMs = Age(Interlocked.Read(ref _lastPacketTick)),
                completeFrameAgeMs = Age(Interlocked.Read(ref _lastEncodedTick)),
                decodedFrameAgeMs = Age(Interlocked.Read(ref _lastDecodedTick)),
                twccReports = FeedbackReports,
                gpuPendingFrames = _gpuDecoder?.PendingFrames,
                gpuOutputAgeSeconds = _gpuDecoder?.OutputAgeSeconds,
                twccTimestampFallbacks = Interlocked.Read(ref _feedbackTimestampFallbacks),
                feedback = FeedbackStatus,
                cpuPercent = (cpu - _previousCpuMilliseconds) / (seconds * 1000 * Environment.ProcessorCount) * 100,
                workingSetMb = process.WorkingSet64 / 1048576.0,
                allocationMbPerSecond = (allocated - _previousAllocated) / seconds / 1048576,
                gc0 = GC.CollectionCount(0), gc1 = GC.CollectionCount(1), gc2 = GC.CollectionCount(2),
                logDrops = _sessionLog?.DroppedEntries,
            });
            _previousStatsPackets = packets; _previousStatsBytes = bytes;
            _previousStatsEncoded = encoded; _previousStatsDecoded = decoded;
            _lastStatisticsTick = now; _previousAllocated = allocated; _previousCpuMilliseconds = cpu;
        }
        catch (Exception error) { _sessionLog?.Write("metrics-error", new { error = error.Message }); }
        finally { Monitor.Exit(_statisticsGate); }
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}

