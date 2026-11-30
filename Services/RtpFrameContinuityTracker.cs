namespace Ant.MobileCamera.Receiver.Services;

/// <summary>
/// Tracks the RTP packets that make up each encoded video frame. A decoder
/// must never receive a VP8 frame with a missing packet: it can output a
/// partially corrupted picture and keep referencing it until the next keyframe.
/// </summary>
internal sealed class RtpFrameContinuityTracker
{
    private const int MaximumTrackedFrames = 16;
    private const int MaximumPacketsPerFrame = 8192;
    private readonly object _gate = new();
    private readonly Dictionary<uint, FramePackets> _frames = new();
    private readonly Queue<uint> _arrivalOrder = new();
    private uint? _ssrc;
    private ushort? _nextSequence;

    private sealed class FramePackets
    {
        public HashSet<ushort> Sequences { get; } = new();
        public ushort? MarkerSequence { get; set; }
    }

    public void Record(uint ssrc, uint timestamp, ushort sequence, bool marker)
    {
        lock (_gate)
        {
            if (_ssrc != ssrc)
            {
                ResetCore();
                _ssrc = ssrc;
            }

            if (!_frames.TryGetValue(timestamp, out var frame))
            {
                frame = new FramePackets();
                _frames.Add(timestamp, frame);
                _arrivalOrder.Enqueue(timestamp);
            }

            frame.Sequences.Add(sequence);
            if (marker) frame.MarkerSequence = sequence;

            while (_arrivalOrder.Count > MaximumTrackedFrames && _arrivalOrder.TryDequeue(out var oldest))
                _frames.Remove(oldest);
        }
    }

    public bool Consume(uint timestamp, out int missingPackets)
    {
        lock (_gate)
        {
            missingPackets = 0;
            if (!_frames.Remove(timestamp, out var frame) || frame.MarkerSequence is not ushort marker)
            {
                missingPackets = 1;
                return false;
            }

            // On the first observed frame there is no preceding marker from
            // which to derive the first sequence. A contiguous run ending at
            // the marker is the strongest validation available.
            var start = _nextSequence ?? unchecked((ushort)(marker - frame.Sequences.Count + 1));
            var expectedCount = ForwardDistance(start, marker) + 1;
            _nextSequence = unchecked((ushort)(marker + 1));

            if (expectedCount <= 0 || expectedCount > MaximumPacketsPerFrame)
            {
                missingPackets = 1;
                return false;
            }

            for (var offset = 0; offset < expectedCount; offset++)
            {
                var expected = unchecked((ushort)(start + offset));
                if (!frame.Sequences.Contains(expected)) missingPackets++;
            }
            return missingPackets == 0;
        }
    }

    public bool IsReady(uint timestamp)
    {
        lock (_gate)
            return _frames.TryGetValue(timestamp, out var frame) && frame.MarkerSequence.HasValue;
    }

    public void Reset()
    {
        lock (_gate) ResetCore();
    }

    private void ResetCore()
    {
        _frames.Clear();
        _arrivalOrder.Clear();
        _nextSequence = null;
        _ssrc = null;
    }

    private static int ForwardDistance(ushort start, ushort end) => unchecked((ushort)(end - start));
}
