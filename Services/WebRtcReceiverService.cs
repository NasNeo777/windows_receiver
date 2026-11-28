using Ant.MobileCamera.Receiver.Models;
using System.IO;
using SIPSorcery.Net;
using SIPSorcery.SIP.App;
using SIPSorceryMedia.Abstractions;
using Vpx.Net;
using System.Threading.Channels;

namespace Ant.MobileCamera.Receiver.Services;

public sealed class WebRtcReceiverService : IAsyncDisposable
{
    private RTCPeerConnection? _peerConnection;
    private Vp8NetVideoEncoderEndPoint? _videoEndPoint;
    private Channel<VideoFrame>? _frames;
    private Task? _frameConsumer;
    private long _decodedFrames;
    private long _encodedFrames;
    private double _decodeMilliseconds;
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

        var videoTrack = new MediaStreamTrack(
            videoEndPoint.GetVideoSinkFormats(),
            MediaStreamStatusEnum.RecvOnly);
        peer.addTrack(videoTrack);
        peer.OnVideoFrameReceived += (endpoint, timestamp, encoded, format) =>
        {
            Interlocked.Increment(ref _encodedFrames);
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            try { videoEndPoint.GotVideoFrame(endpoint, timestamp, encoded, format); }
            finally { Volatile.Write(ref _decodeMilliseconds, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds); }
        };
        peer.OnVideoFormatsNegotiated += formats =>
            videoEndPoint.SetVideoSinkFormat(formats.First());
        peer.onconnectionstatechange += state =>
        {
            ConnectionStateChanged?.Invoke(this, state);
        };

        _peerConnection = peer;
        _videoEndPoint = videoEndPoint;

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
        return Task.CompletedTask;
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
        var peer = Interlocked.Exchange(ref _peerConnection, null);
        var video = Interlocked.Exchange(ref _videoEndPoint, null);
        if (video is not null)
        {
            video.OnVideoSinkDecodedSample -= OnDecodedFrame;
            video.Dispose();
        }
        peer?.Close("receiver stopped");
        Interlocked.Exchange(ref _frames, null)?.Writer.TryComplete();
        var consumer = Interlocked.Exchange(ref _frameConsumer, null);
        if (consumer is not null) await consumer;
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}

