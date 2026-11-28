using System.Buffers.Binary;

namespace Ant.MobileCamera.Receiver.Services;

/// <summary>Builds transport-wide RTCP feedback from actual received RTP timestamps.</summary>
internal sealed class TransportFeedback
{
    private readonly SortedDictionary<long, long> _arrivals = new();
    private long? _highest;
    private long? _next;
    private byte _counter;

    // Caller serializes access. Arrival values are microseconds on one clock.
    public void Record(ushort sequence, long arrivalMicroseconds)
    {
        var extended = _highest is long highest
            ? highest + unchecked((short)(sequence - (ushort)highest)) : sequence;
        if (_next is long next && extended < next) return;
        if (_highest is null || extended > _highest) _highest = extended;
        _arrivals.TryAdd(extended, arrivalMicroseconds);
        if (_arrivals.Count > 4096)
        {
            // Bound memory on disconnect or a discontinuous transport sequence.
            _arrivals.Clear();
            _next = extended;
            _arrivals[extended] = arrivalMicroseconds;
        }
    }

    public byte[]? Build(uint senderSsrc, uint mediaSsrc)
    {
        if (_arrivals.Count == 0) return null;
        var first = _next ?? _arrivals.First().Key;
        var last = Math.Min(_arrivals.Last().Key, first + 255);
        if (last < first) return null;
        var firstReceived = _arrivals.First().Value;
        var reference = firstReceived / 64000;
        var previous = reference * 64000;
        var statuses = new List<ushort>();
        var deltas = new List<short>();
        for (var seq = first; seq <= last; seq++)
        {
            if (!_arrivals.TryGetValue(seq, out var arrival)) { statuses.Add(1); continue; }
            var delta = (long)Math.Round((arrival - previous) / 250.0);
            if (delta < short.MinValue || delta > short.MaxValue)
            {
                // A long idle gap must begin a new reference-time block.
                last = seq - 1;
                break;
            }
            statuses.Add(0x4001); // Run-length chunk: received large delta, run=1.
            deltas.Add((short)delta);
            previous += delta * 250;
        }
        if (statuses.Count == 0) return null;
        var length = (20 + statuses.Count * 2 + deltas.Count * 2 + 3) & ~3;
        var packet = new byte[length];
        packet[0] = 0x8f; // V=2, RTPFB format=15 (transport-wide CC).
        packet[1] = 205;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), (ushort)(length / 4 - 1));
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4), senderSsrc);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(8), mediaSsrc);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(12), unchecked((ushort)first));
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(14), (ushort)statuses.Count);
        var reference24 = (uint)(reference & 0xffffff);
        packet[16] = (byte)(reference24 >> 16); packet[17] = (byte)(reference24 >> 8); packet[18] = (byte)reference24;
        packet[19] = _counter++;
        var offset = 20;
        foreach (var status in statuses) { BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(offset), status); offset += 2; }
        foreach (var delta in deltas) { BinaryPrimitives.WriteInt16BigEndian(packet.AsSpan(offset), delta); offset += 2; }
        _next = first + statuses.Count;
        foreach (var seq in _arrivals.Keys.TakeWhile(seq => seq < _next).ToArray()) _arrivals.Remove(seq);
        return packet;
    }

    public static ushort? ReadSequence(ushort profile, byte[]? payload, int extensionId)
    {
        if (payload is null) return null;
        var offset = 0;
        while (offset < payload.Length)
        {
            int id, length;
            var header = payload[offset++];
            if (header == 0) continue;
            if (profile == 0xbede)
            {
                id = header >> 4;
                if (id == 15) break;
                length = (header & 15) + 1;
            }
            else if ((profile & 0xfff0) == 0x1000)
            {
                id = header;
                if (offset >= payload.Length) break;
                length = payload[offset++];
            }
            else break;
            if (offset + length > payload.Length) break;
            if (id == extensionId && length == 2) return BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(offset, 2));
            offset += length;
        }
        return null;
    }
}
