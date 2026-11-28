using Ant.MobileCamera.Receiver.Models;
using System.IO;
using SIPSorcery.Net;
using SIPSorcery.SIP.App;
using SIPSorceryMedia.Abstractions;
using Vpx.Net;

namespace Ant.MobileCamera.Receiver.Services;

public sealed class WebRtcReceiverService : IAsyncDisposable
{
    private RTCPeerConnection? _peerConnection;
    private Vp8NetVideoEncoderEndPoint? _videoEndPoint;

    public event EventHandler<VideoFrame>? FrameReady;
    public event EventHandler<RTCPeerConnectionState>? ConnectionStateChanged;

    public async Task<string> CreateOfferAsync()
    {
        await StopAsync();

        var peer = new RTCPeerConnection(null);
        var videoEndPoint = new Vp8NetVideoEncoderEndPoint();
        videoEndPoint.OnVideoSinkDecodedSample += OnDecodedFrame;
        videoEndPoint.RestrictFormats(format => format.Codec == VideoCodecsEnum.VP8);

        var videoTrack = new MediaStreamTrack(
            videoEndPoint.GetVideoSinkFormats(),
            MediaStreamStatusEnum.RecvOnly);
        peer.addTrack(videoTrack);
        peer.OnVideoFrameReceived += videoEndPoint.GotVideoFrame;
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
        FrameReady?.Invoke(this, new VideoFrame(
            sample.ToArray(),
            checked((int)width),
            checked((int)height),
            stride,
            DateTimeOffset.UtcNow));
    }

    public Task StopAsync()
    {
        var peer = Interlocked.Exchange(ref _peerConnection, null);
        var video = Interlocked.Exchange(ref _videoEndPoint, null);
        if (video is not null)
        {
            video.OnVideoSinkDecodedSample -= OnDecodedFrame;
            video.Dispose();
        }
        peer?.Close("receiver stopped");
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}

