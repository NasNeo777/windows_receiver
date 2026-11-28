namespace Ant.MobileCamera.Receiver.Protocol;

internal static class ProtocolConstants
{
    public const string Version = "1.0";
    public const int DiscoveryPort = 45888;
}

internal static class CommandTypes
{
    public const string Capabilities = "device.getCapabilities";
    public const string SwitchCamera = "camera.switch";
    public const string SetResolution = "camera.setResolution";
    public const string SetOrientation = "camera.setOrientation";
    public const string Capture = "camera.capture";
    public const string SetFlash = "camera.setFlash";
    public const string StartStream = "stream.start";
    public const string StopStream = "stream.stop";
    public const string Ping = "ping";
}

