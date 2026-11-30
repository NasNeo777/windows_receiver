namespace Ant.MobileCamera.Receiver.Protocol;

internal static class ProtocolConstants
{
    public const string Version = "1.0";
    public const int DiscoveryPort = 45888;
    public const string DiscoveryMulticastAddress = "224.0.0.167";
    public const int ControlPort = 45889;
}

internal static class CommandTypes
{
    public const string Capabilities = "device.getCapabilities";
    public const string SwitchCamera = "camera.switch";
    public const string SetMacro = "camera.setMacro";
    public const string SetResolution = "camera.setResolution";
    public const string SetOrientation = "camera.setOrientation";
    public const string Capture = "camera.capture";
    public const string SetFlash = "camera.setFlash";
    public const string RefocusAndLock = "camera.refocusAndLock";
    public const string StartStream = "stream.start";
    public const string StopStream = "stream.stop";
    public const string StreamStats = "stream.stats";
    public const string Ping = "ping";
}

/// <summary>
/// Message types the phone pushes to the receiver without being asked. They
/// travel over the same control socket as the command results.
/// </summary>
internal static class EventTypes
{
    public const string Notify = "event.notify";
    public const string Ack = "event.ack";
}

internal static class EventNames
{
    /// <summary>The phone asks the computer to save the current frame.</summary>
    public const string SaveFrame = "frame.save";
}

