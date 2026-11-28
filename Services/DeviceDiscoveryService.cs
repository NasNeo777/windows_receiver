using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Ant.MobileCamera.Receiver.Models;
using Ant.MobileCamera.Receiver.Protocol;

namespace Ant.MobileCamera.Receiver.Services;

public sealed class DeviceDiscoveryService : IAsyncDisposable
{
    private readonly CancellationTokenSource _stopping = new();
    private UdpClient? _client;
    private Task? _runTask;

    public event EventHandler<DiscoveredDevice>? DeviceSeen;

    public void Start()
    {
        if (_runTask is not null) return;
        _client = new UdpClient(new IPEndPoint(IPAddress.Any, 0)) { EnableBroadcast = true };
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
        await _client!.SendAsync(
            request,
            new IPEndPoint(IPAddress.Broadcast, ProtocolConstants.DiscoveryPort),
            cancellationToken);
    }

    private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var datagram = await _client!.ReceiveAsync(cancellationToken);
                TryPublish(datagram);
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

