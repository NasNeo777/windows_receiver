namespace Ant.MobileCamera.Frames;

/// <summary>Shared bounds for actual sensor frames, including rotated 4032×2268 formats.</summary>
internal static class VideoFrameLimits
{
    public const int MaximumDimension = 4096;
    public const long MaximumPixels = 4096L * 3072;
    public const long MaximumBgrBytes = MaximumPixels * 3;

    public static bool IsSupported(int width, int height) =>
        width > 0 && height > 0 && width <= MaximumDimension && height <= MaximumDimension &&
        (long)width * height <= MaximumPixels;
}
