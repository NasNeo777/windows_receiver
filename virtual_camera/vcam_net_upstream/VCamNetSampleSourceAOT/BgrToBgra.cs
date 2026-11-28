using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace VCamNetSampleSourceAOT;

/// <summary>
/// Converts a BGR24 frame into the BGRA layout that Media Foundation expects
/// for RGB32 samples.
///
/// The conversion runs for every single frame, so at 4K a plain per pixel loop
/// was heavy enough to make the picture stutter. The work is done four pixels
/// at a time with a byte shuffle, which is roughly four times less work per
/// pixel and lets the CPU pipeline the loads and stores.
/// </summary>
internal static class BgrToBgra
{
    // Picks the three colour bytes of four pixels and leaves the fourth byte
    // of every group empty, so the alpha channel can be merged in afterwards.
    private static readonly byte[] ShuffleMaskBytes =
    {
        0, 1, 2, 0x80,
        3, 4, 5, 0x80,
        6, 7, 8, 0x80,
        9, 10, 11, 0x80,
    };

    // Carries the opaque alpha value for the byte the shuffle left empty.
    private static readonly byte[] AlphaBytes =
    {
        0, 0, 0, 255,
        0, 0, 0, 255,
        0, 0, 0, 255,
        0, 0, 0, 255,
    };

    private static readonly Vector128<byte> ShuffleMask =
        Vector128.LoadUnsafe(ref MemoryMarshal.GetArrayDataReference(ShuffleMaskBytes));

    private static readonly Vector128<byte> AlphaMask =
        Vector128.LoadUnsafe(ref MemoryMarshal.GetArrayDataReference(AlphaBytes));

    /// <summary>
    /// Converts <paramref name="width"/> x <paramref name="height"/> pixels from
    /// the BGR24 <paramref name="source"/> into the BGRA <paramref name="target"/>.
    /// Both buffers are treated as row based, so a stride larger than the row
    /// size is handled.
    /// </summary>
    public static void Convert(
        byte[] source,
        int sourceStride,
        byte[] target,
        int targetStride,
        int width,
        int height)
    {
        if (width <= 0 || height <= 0) return;

        ref var sourceRef = ref MemoryMarshal.GetArrayDataReference(source);
        ref var targetRef = ref MemoryMarshal.GetArrayDataReference(target);

        if (Ssse3.IsSupported)
        {
            ConvertVectorized(ref sourceRef, ref targetRef, sourceStride, targetStride, width, height);
            return;
        }

        ConvertScalar(ref sourceRef, ref targetRef, sourceStride, targetStride, width, height);
    }

    private static void ConvertVectorized(
        ref byte sourceRef,
        ref byte targetRef,
        int sourceStride,
        int targetStride,
        int width,
        int height)
    {
        for (var y = 0; y < height; y++)
        {
            var sourceRow = y * sourceStride;
            var targetRow = y * targetStride;
            var x = 0;

            for (; x + 4 <= width; x += 4)
            {
                // The load is intentionally unaligned: four pixels are twelve
                // bytes, so the group does not line up with a vector.
                var packed = Vector128.LoadUnsafe(ref sourceRef, (nuint)(sourceRow + x * 3));
                var shuffled = Ssse3.Shuffle(packed, ShuffleMask);
                var converted = (shuffled | AlphaMask).AsByte();
                converted.StoreUnsafe(ref targetRef, (nuint)(targetRow + x * 4));
            }

            for (; x < width; x++)
            {
                var sourceIndex = sourceRow + x * 3;
                var targetIndex = targetRow + x * 4;
                WritePixel(ref targetRef, targetIndex, ref sourceRef, sourceIndex);
            }
        }
    }

    private static void ConvertScalar(
        ref byte sourceRef,
        ref byte targetRef,
        int sourceStride,
        int targetStride,
        int width,
        int height)
    {
        for (var y = 0; y < height; y++)
        {
            var sourceRow = y * sourceStride;
            var targetRow = y * targetStride;
            for (var x = 0; x < width; x++)
            {
                WritePixel(ref targetRef, targetRow + x * 4, ref sourceRef, sourceRow + x * 3);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WritePixel(ref byte targetRef, int targetIndex, ref byte sourceRef, int sourceIndex)
    {
        Unsafe.Add(ref targetRef, targetIndex) = Unsafe.Add(ref sourceRef, sourceIndex);
        Unsafe.Add(ref targetRef, targetIndex + 1) = Unsafe.Add(ref sourceRef, sourceIndex + 1);
        Unsafe.Add(ref targetRef, targetIndex + 2) = Unsafe.Add(ref sourceRef, sourceIndex + 2);
        Unsafe.Add(ref targetRef, targetIndex + 3) = 255;
    }
}
