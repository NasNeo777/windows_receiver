using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Ant.MobileCamera.Receiver.Models;
using Ant.MobileCamera.Receiver.Protocol;

namespace Ant.MobileCamera.Receiver.Services;

public sealed class DeviceDiscoveryService : IAsyncDisposable
{
    // Windows reports an ICMP "port unreachable" received by an unconnected
    // UDP socket as WSAECONNRESET. Discovery broadcasts can legitimately hit
    // adapters/subnets with no listener, so that signal must not kill receive.
    private const int SioUdpConnReset = -1744830452;
    private readonly CancellationTokenSource _stopping = new();
    private UdpClient? _client;
    private Task? _runTask;

    public event EventHandler<DiscoveredDevice>? DeviceSeen;

    public void Start()
    {
        if (_runTask is not null) return;
        _client = new UdpClient(new IPEndPoint(IPAddress.Any, 0)) { EnableBroadcast = true };
        if (OperatingSystem.IsWindows())
        {
            try
            {
                _client.Client.IOControl(
                    (IOControlCode)SioUdpConnReset,
                    [0, 0, 0, 0],
                    new byte[4]);
            }
            catch (SocketException)
            {
                // The receive loop below also handles ConnectionReset, so an
                // unsupported IOControl call does not make discovery unusable.
            }
        }
        _runTask = RunAsync(_stopping.Token);
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        var receiveTask = ReceiveLoopAsync(cancellationToken);
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
            do
            {
                await BroadcastAsync(cancellationToken);
            }
            while (await timer.WaitForNextTickAsync(cancellationToken));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            await receiveTask;
        }
    }

    private async Task BroadcastAsync(CancellationToken cancellationToken)
    {
        var request = JsonSerializer.SerializeToUtf8Bytes(new
        {
            type = "ant.discovery.request",
            protocolVersion = ProtocolConstants.Version,
            requestId = Guid.NewGuid().ToString("N")
        });

        // Limited broadcast alone is unreliable on Windows when VPN, VMware,
        // Ethernet and Wi-Fi adapters coexist. Send to every active IPv4
        // subnet's directed broadcast as well, so the packet leaves through
        // the adapter that can actually reach the phone.
        var broadcasts = GetBroadcastAddresses();
        broadcasts.Add(IPAddress.Broadcast);
        foreach (var address in broadcasts)
        {
            try
            {
                await _client!.SendAsync(
                    request,
                    new IPEndPoint(address, ProtocolConstants.DiscoveryPort),
                    cancellationToken);
            }
            catch (SocketException)
            {
                // One unavailable adapter must not stop discovery on the rest.
            }
        }
    }

    private static HashSet<IPAddress> GetBroadcastAddresses()
    {
        var result = new HashSet<IPAddress>();
        foreach (var adapter in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up ||
                adapter.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback)
                continue;

            foreach (var unicast in adapter.GetIPProperties().UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork ||
                    unicast.IPv4Mask is null ||
                    IPAddress.IsLoopback(unicast.Address))
                    continue;

                var addressBytes = unicast.Address.GetAddressBytes();
                var maskBytes = unicast.IPv4Mask.GetAddressBytes();
                var broadcastBytes = new byte[4];
                for (var index = 0; index < broadcastBytes.Length; index++)
                    broadcastBytes[index] = (byte)(addressBytes[index] | ~maskBytes[index]);
                result.Add(new IPAddress(broadcastBytes));
            }
        }
        return result;
    }

    private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    var datagram = await _client!.ReceiveAsync(cancellationToken);
                    TryPublish(datagram);
                }
                catch (SocketException error) when (
                    OperatingSystem.IsWindows() &&
                    error.SocketErrorCode == SocketError.ConnectionReset)
                {
                    // A different broadcast target rejected UDP. Keep waiting
                    // for valid phone replies on the same socket.
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private void TryPublish(UdpReceiveResult datagram)
    {
        try
        {
            using var json = JsonDocument.Parse(datagram.Buffer);
            var root = json.RootElement;
            if (root.GetProperty("type").GetString() != "ant.discovery.response" ||
                root.GetProperty("protocolVersion").GetString() != ProtocolConstants.Version)
                return;

            var source = root.GetProperty("device");
            var capabilities = source.GetProperty("capabilities")
                .EnumerateArray()
                .Select(item => item.GetString() ?? string.Empty)
                .Where(value => value.Length > 0)
                .ToArray();
            DeviceSeen?.Invoke(this, new DiscoveredDevice
            {
                Id = source.GetProperty("id").GetString()!,
                Name = source.GetProperty("name").GetString()!,
                Platform = source.GetProperty("platform").GetString()!,
                Address = datagram.RemoteEndPoint.Address.ToString(),
                ControlPort = source.GetProperty("controlPort").GetInt32(),
                Capabilities = capabilities,
                LastSeen = DateTimeOffset.UtcNow,
                IsOnline = true
            });
        }
        catch (JsonException)
        {
            // Ignore unrelated broadcasts and malformed responses.
        }
        catch (KeyNotFoundException)
        {
            // Ignore incomplete responses.
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        _client?.Dispose();
        if (_runTask is not null)
        {
            try { await _runTask; }
            catch (ObjectDisposedException) { }
        }
        _stopping.Dispose();
    }
}

