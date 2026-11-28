namespace Ant.MobileCamera.Receiver.Models;

public sealed record VideoFrame(byte[] Bgr24, int Width, int Height, int Stride, DateTimeOffset ReceivedAt);

