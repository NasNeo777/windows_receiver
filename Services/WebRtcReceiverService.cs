using Ant.MobileCamera.Receiver.Models;
using System.IO;
using SIPSorcery.Net;
using SIPSorcery.SIP.App;
using SIPSorceryMedia.Abstractions;
using Vpx.Net;
using System.Threading.Channels;
using System.Net;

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
    private readonly object _decodeGate = new();
    private bool _waitingForKeyframe;
    private long _lastKeyframeRequest;
    private long _decodeQueueDrops;
    private double _decodeQueueMilliseconds;
    public long DecodeQueueDrops => Interlocked.Read(ref _decodeQueueDrops);
    public double DecodeQueueMilliseconds => Volatile.Read(ref _decodeQueueMilliseconds);
    private long _decodedFrames;
    private long _encodedFrames;
    private double _decodeMilliseconds;
    private Timer? _feedbackTimer;
    private readonly object _feedbackGate = new();
    private TransportFeedback _transportFeedback = new();
    private int _transportExtensionId;
    private uint _remoteVideoSsrc;
    private long _feedbackReports;
    private string _feedbackStatus = "未协商";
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
        var videoEndPoint = new Vp8NetVideoEncoderEndPoint();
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
                Volatile.Write(ref _decodeQueueMilliseconds, System.Diagnostics.Stopwatch.GetElapsedTime(frame.Arrived, started).TotalMilliseconds);
                try { videoEndPoint.GotVideoFrame(frame.Endpoint, frame.Timestamp, frame.Data, frame.Format); }
                catch (Exception error)
                {
                    lock (_decodeGate) _waitingForKeyframe = true;
                    FrameProcessingFailed?.Invoke(this, error);
                    RequestKeyframe(peer);
                }
                finally { Volatile.Write(ref _decodeMilliseconds, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds); }
            }
        });

        var videoTrack = new MediaStreamTrack(
            videoEndPoint.GetVideoSinkFormats(),
            MediaStreamStatusEnum.RecvOnly);
        videoTrack.HeaderExtensions[3] = new TransportWideCCExtension(3);
        peer.addTrack(videoTrack);
        peer.OnRtpPacketReceived += (_, media, packet) =>
        {
            if (media != SDPMediaTypesEnum.video) return;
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
                var microseconds = received == default ? DateTime.UtcNow.Ticks / 10 : received.ToUniversalTime().Ticks / 10;
                _transportFeedback.Record(sequence.Value, microseconds);
            }
        };
        peer.OnVideoFrameReceived += (endpoint, timestamp, encoded, format) =>
        {
            Interlocked.Increment(ref _encodedFrames);
            // Keep RTP reception and TWCC feedback independent of CPU decoding.
            // A VP8 dependency chain cannot use DropOldest: recover at a keyframe.
            var keyframe = encoded.Length > 0 && (encoded[0] & 1) == 0;
            lock (_decodeGate)
            {
                if (!ReferenceEquals(peer, _peerConnection)) return;
                if (_waitingForKeyframe && !keyframe)
                {
                    Interlocked.Increment(ref _decodeQueueDrops);
                    RequestKeyframe(peer);
                    return;
                }
                if (keyframe) _waitingForKeyframe = false;
                var frame = new EncodedFrame(endpoint, timestamp, encoded.ToArray(), format, System.Diagnostics.Stopwatch.GetTimestamp());
                if (decodeQueue.Writer.TryWrite(frame)) return;
                _waitingForKeyframe = true;
                while (decodeQueue.Reader.TryRead(out _)) Interlocked.Increment(ref _decodeQueueDrops);
                if (keyframe && decodeQueue.Writer.TryWrite(frame)) _waitingForKeyframe = false;
                else Interlocked.Increment(ref _decodeQueueDrops);
                RequestKeyframe(peer);
            }
        };
        peer.OnVideoFormatsNegotiated += formats =>
            videoEndPoint.SetVideoSinkFormat(formats.First());
        peer.onconnectionstatechange += state =>
        {
            ConnectionStateChanged?.Invoke(this, state);
        };

        _peerConnection = peer;
        _videoEndPoint = videoEndPoint;
        _feedbackTimer = new Timer(_ => SendTransportFeedback(peer), null, 100, 100);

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
        return Task.CompletedTask;
    }

    private void SendTransportFeedback(RTCPeerConnection peer)
    {
        try
        {
            lock (_feedbackGate)
            {
                if (!ReferenceEquals(peer, _peerConnection) || _transportExtensionId == 0 || _remoteVideoSsrc == 0) return;
                var report = _transportFeedback.Build(peer.VideoRtcpSession?.Ssrc ?? 0, _remoteVideoSsrc);
                if (report is null) return;
                peer.SendRtcpRaw(SDPMediaTypesEnum.video, report);
                Interlocked.Increment(ref _feedbackReports);
            }
        }
        catch (Exception error) { Volatile.Write(ref _feedbackStatus, $"TWCC 发送失败：{error.Message}"); }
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
        Interlocked.Increment(ref _decodedFrames);
        // The decoder owns sample. Copy before returning, then let an independent
        // consumer publish/display only the latest decoded frame. Never queue
        // compressed VP8 frames this way: those have inter-frame dependencies.
        Volatile.Read(ref _frames)?.Writer.TryWrite(new VideoFrame(
            sample.ToArray(),
            checked((int)width),
            checked((int)height),
            stride,
            DateTimeOffset.UtcNow));
    }

    public async Task StopAsync()
    {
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
        var video = Interlocked.Exchange(ref _videoEndPoint, null);
        if (video is not null)
        {
            video.OnVideoSinkDecodedSample -= OnDecodedFrame;
            video.Dispose();
        }
        Interlocked.Exchange(ref _frames, null)?.Writer.TryComplete();
        var consumer = Interlocked.Exchange(ref _frameConsumer, null);
        if (consumer is not null) await consumer;
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}

