using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Ant.MobileCamera.Receiver.Models;
using Ant.MobileCamera.Receiver.Protocol;

namespace Ant.MobileCamera.Receiver.Services;

public sealed record DiscoverySubnetOption(string Cidr, string AdapterName, string LocalAddress);

public sealed class DeviceDiscoveryService : IAsyncDisposable
{
    // Windows reports an ICMP "port unreachable" received by an unconnected
    // UDP socket as WSAECONNRESET. Discovery broadcasts can legitimately hit
    // adapters/subnets with no listener, so that signal must not kill receive.
    private const int SioUdpConnReset = -1744830452;
    private readonly CancellationTokenSource _stopping = new();
    private readonly HttpClient _healthClient = CreateHealthClient();
    private readonly List<IPAddress> _subnetTargets = [];
    private readonly HashSet<IPAddress> _tailscaleTargets = [];
    private readonly HashSet<IPAddress> _additionalTargets = [];
    private readonly ConcurrentDictionary<IPAddress, byte> _udpDiscoveredAddresses = new();
    private HashSet<string>? _selectedSubnets;
    private UdpClient? _client;
    private Task? _runTask;
    private int _nextSubnetTarget;
    private DateTimeOffset _nextControlProbe = DateTimeOffset.MinValue;
    private DateTimeOffset _nextSubnetRefresh = DateTimeOffset.MinValue;
    private DateTimeOffset _nextTailscaleRefresh = DateTimeOffset.MinValue;
    private readonly object _scanDelayGate = new();
    private CancellationTokenSource? _scanDelayInterrupt;
    private int _rescanRequested;

    public event EventHandler<DiscoveredDevice>? DeviceSeen;
    public event EventHandler<Exception>? DiscoveryFailed;
    public event EventHandler<string>? DiscoveryActivity;

    public bool SetAdditionalTargets(string value, out string? error)
    {
        if (!TryParseAdditionalTargets(value, out var targets, out error)) return false;
        lock (_additionalTargets)
        {
            _additionalTargets.Clear();
            _additionalTargets.UnionWith(targets);
        }
        return true;
    }

    public void SetSelectedSubnets(string value)
    {
        var selected = value.Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        _selectedSubnets = selected.Contains("*")
            ? null
            : new HashSet<string>(selected.Where(item => item != "(none)"), StringComparer.OrdinalIgnoreCase);
        _nextSubnetRefresh = DateTimeOffset.MinValue;
    }

    public void Rescan()
    {
        _nextControlProbe = DateTimeOffset.MinValue;
        _nextSubnetRefresh = DateTimeOffset.MinValue;
        _nextTailscaleRefresh = DateTimeOffset.MinValue;
        _nextSubnetTarget = 0;
        Interlocked.Exchange(ref _rescanRequested, 1);
        lock (_scanDelayGate) _scanDelayInterrupt?.Cancel();
        DiscoveryActivity?.Invoke(this, "正在重新扫描…");
    }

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
        _runTask = RunObservedAsync(_stopping.Token);
    }

    private async Task RunObservedAsync(CancellationToken cancellationToken)
    {
        try
        {
            await RunAsync(cancellationToken);
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            DiscoveryFailed?.Invoke(this, error);
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        var receiveTask = ReceiveLoopAsync(cancellationToken);
        try
        {
            do
            {
                Interlocked.Exchange(ref _rescanRequested, 0);
                await BroadcastAsync(cancellationToken);
                if (Interlocked.Exchange(ref _rescanRequested, 0) != 0) continue;

                using var delayInterrupt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                lock (_scanDelayGate) _scanDelayInterrupt = delayInterrupt;
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), delayInterrupt.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // The user requested an immediate rescan.
                }
                finally
                {
                    lock (_scanDelayGate)
                    {
                        if (ReferenceEquals(_scanDelayInterrupt, delayInterrupt)) _scanDelayInterrupt = null;
                    }
                }
            }
            while (!cancellationToken.IsCancellationRequested);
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
        var broadcasts = GetBroadcastAddresses(_selectedSubnets);
        if (_selectedSubnets is null) broadcasts.Add(IPAddress.Broadcast);
        await RefreshTailscaleTargetsAsync(cancellationToken);
        broadcasts.UnionWith(_tailscaleTargets);
        IPAddress[] additionalTargets;
        lock (_additionalTargets) additionalTargets = _additionalTargets.ToArray();
        broadcasts.UnionWith(additionalTargets);
        RefreshSubnetTargets();
        var subnetTargets = TakeNextSubnetTargets(128).ToArray();
        foreach (var address in subnetTargets)
            broadcasts.Add(address);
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

        // LocalSend-style discovery: send the same announcement from every
        // active interface. Unlike a limited broadcast, multicast does not
        // depend on guessing the adapter's subnet and works on VPNs/virtual
        // switches that support group traffic. Replies return to the per-
        // interface socket and are published through the normal parser.
        await AnnounceMulticastOnAllInterfacesAsync(request, cancellationToken);

        // UDP is commonly filtered by iOS VPN paths and routed overlays even
        // when the phone's TCP service is reachable. Probe the lightweight
        // health endpoint as a fallback so a usable device still appears.
        if (DateTimeOffset.UtcNow >= _nextControlProbe)
        {
            _nextControlProbe = DateTimeOffset.UtcNow.AddSeconds(10);
            await ProbeControlEndpointsAsync(_tailscaleTargets, TimeSpan.FromSeconds(8), cancellationToken, attempts: 2);
            await ProbeControlEndpointsAsync(additionalTargets, TimeSpan.FromSeconds(5), cancellationToken, attempts: 2);
            await ProbeControlEndpointsAsync(subnetTargets.Take(32), TimeSpan.FromMilliseconds(350), cancellationToken);
        }
    }

    private async Task AnnounceMulticastOnAllInterfacesAsync(
        byte[] request,
        CancellationToken cancellationToken)
    {
        var localAddresses = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
            .Where(adapter => adapter.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up &&
                              adapter.NetworkInterfaceType != System.Net.NetworkInformation.NetworkInterfaceType.Loopback)
            .SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
            .Select(unicast => unicast.Address)
            .Where(address => address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address))
            .Distinct()
            .ToArray();

        await Parallel.ForEachAsync(
            localAddresses,
            new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = 8 },
            async (localAddress, token) =>
            {
                try
                {
                    using var socket = new UdpClient(new IPEndPoint(localAddress, 0));
                    socket.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 1);
                    await socket.SendAsync(
                        request,
                        new IPEndPoint(IPAddress.Parse(ProtocolConstants.DiscoveryMulticastAddress), ProtocolConstants.DiscoveryPort),
                        token);

                    using var responseTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    responseTimeout.CancelAfter(TimeSpan.FromMilliseconds(450));
                    while (!responseTimeout.IsCancellationRequested)
                    {
                        try { TryPublish(await socket.ReceiveAsync(responseTimeout.Token)); }
                        catch (OperationCanceledException) when (!token.IsCancellationRequested) { break; }
                    }
                }
                catch (SocketException)
                {
                    // Some tunnel adapters deliberately reject multicast.
                }
            });
    }

    private async Task ProbeControlEndpointsAsync(
        IEnumerable<IPAddress> addresses,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        int attempts = 1)
    {
        var candidates = addresses
            .Where(address => !_udpDiscoveredAddresses.ContainsKey(address))
            .Distinct()
            .ToArray();
        if (candidates.Length > 0)
            DiscoveryActivity?.Invoke(this, $"正在验证 {candidates.Length} 个内网地址…");
        await Parallel.ForEachAsync(
            candidates,
            new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = 16 },
            async (address, token) =>
            {
                for (var attempt = 1; attempt <= attempts; attempt++)
                {
                    try
                    {
                        using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                        requestTimeout.CancelAfter(timeout);
                        var uri = new UriBuilder(Uri.UriSchemeHttp, address.ToString(), ProtocolConstants.ControlPort, "health").Uri;
                        using var response = await _healthClient.GetAsync(uri, requestTimeout.Token);
                        if (!response.IsSuccessStatusCode) return;
                        await using var stream = await response.Content.ReadAsStreamAsync(requestTimeout.Token);
                        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: requestTimeout.Token);
                        var root = json.RootElement;
                        if (!root.TryGetProperty("status", out var status) || status.GetString() != "ok" ||
                            !root.TryGetProperty("protocolVersion", out var version) || version.GetString() != ProtocolConstants.Version)
                            return;

                        DiscoveryActivity?.Invoke(this, $"已验证 Ant Camera：{address}");
                        DeviceSeen?.Invoke(this, new DiscoveredDevice
                        {
                            Id = $"endpoint:{address}",
                            Name = $"内网手机 {address}",
                            Platform = "Android / iOS",
                            Address = address.ToString(),
                            ControlPort = ProtocolConstants.ControlPort,
                            Capabilities = ["control", "webrtc-vp8"],
                            LastSeen = DateTimeOffset.UtcNow,
                            IsOnline = true,
                        });
                        return;
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                        if (attempt == attempts && attempts > 1)
                            DiscoveryActivity?.Invoke(this, $"内网地址响应超时：{address}");
                    }
                    catch (Exception error) when (error is HttpRequestException or JsonException or IOException)
                    {
                        if (attempt == attempts && attempts > 1)
                            DiscoveryActivity?.Invoke(this, $"内网地址不可用：{address}");
                    }
                }
            });
    }

    private static HttpClient CreateHealthClient()
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        };
        return new HttpClient(handler, disposeHandler: true);
    }

    /// <summary>
    /// Some VPNs, virtual adapters and phone hotspots expose a normal IPv4
    /// subnet but do not carry directed broadcasts. Probe those local subnets
    /// with bounded, round-robin unicast discovery as a protocol-independent
    /// fallback. At most one /24-sized slice is considered per local address,
    /// so a /8 or /10 adapter can never trigger an enormous network scan.
    /// </summary>
    private void RefreshSubnetTargets()
    {
        if (DateTimeOffset.UtcNow < _nextSubnetRefresh) return;
        _nextSubnetRefresh = DateTimeOffset.UtcNow.AddSeconds(30);

        var targets = GetLocalSubnetUnicastTargets(_selectedSubnets);
        _subnetTargets.Clear();
        _subnetTargets.AddRange(targets);
        if (_nextSubnetTarget >= _subnetTargets.Count) _nextSubnetTarget = 0;
    }

    private IEnumerable<IPAddress> TakeNextSubnetTargets(int maximum)
    {
        var count = Math.Min(maximum, _subnetTargets.Count);
        for (var index = 0; index < count; index++)
        {
            if (_nextSubnetTarget >= _subnetTargets.Count) _nextSubnetTarget = 0;
            yield return _subnetTargets[_nextSubnetTarget++];
        }
    }

    internal static HashSet<IPAddress> GetLocalSubnetUnicastTargets(IReadOnlySet<string>? selectedSubnets = null)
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
                    IPAddress.IsLoopback(unicast.Address) ||
                    !IsPrivateOrSharedIpv4(unicast.Address))
                    continue;

                var local = unicast.Address.GetAddressBytes();
                var mask = unicast.IPv4Mask.GetAddressBytes();
                var prefixLength = mask.Sum(value => System.Numerics.BitOperations.PopCount(value));

                // Scan the real subnet when it is /24 or smaller. For a broad
                // corporate/VPN range, only scan the local /24 slice.
                var scanPrefix = Math.Max(prefixLength, 24);
                var hostBits = 32 - scanPrefix;
                var hostCount = 1 << hostBits;
                var localValue = ToUInt32(local);
                var scanMask = scanPrefix == 0 ? 0u : uint.MaxValue << hostBits;
                var network = localValue & scanMask;
                var cidr = $"{FromUInt32(network)}/{scanPrefix}";
                if (!IsSelectedSubnet(selectedSubnets, cidr, unicast.Address)) continue;
                var broadcast = network | ~scanMask;
                for (uint offset = 1; offset + 1 < hostCount; offset++)
                {
                    var candidate = network + offset;
                    if (candidate == localValue || candidate == broadcast) continue;
                    result.Add(FromUInt32(candidate));
                }
            }
        }
        return result;
    }

    public static IReadOnlyList<DiscoverySubnetOption> GetLocalPrivateSubnetOptions()
    {
        var result = new Dictionary<string, DiscoverySubnetOption>(StringComparer.OrdinalIgnoreCase);
        foreach (var adapter in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up ||
                adapter.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback)
                continue;
            foreach (var unicast in adapter.GetIPProperties().UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork ||
                    unicast.IPv4Mask is null || !IsPrivateOrSharedIpv4(unicast.Address))
                    continue;
                var prefix = unicast.IPv4Mask.GetAddressBytes().Sum(value => System.Numerics.BitOperations.PopCount(value));
                var scanPrefix = Math.Max(prefix, 24);
                var hostBits = 32 - scanPrefix;
                var network = ToUInt32(unicast.Address.GetAddressBytes()) & (uint.MaxValue << hostBits);
                var cidr = $"{FromUInt32(network)}/{scanPrefix}";
                result.TryAdd(cidr, new DiscoverySubnetOption(cidr, adapter.Name, unicast.Address.ToString()));
            }
        }
        return result.Values.OrderBy(option => option.Cidr, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static bool IsPrivateOrSharedIpv4(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return bytes[0] == 10 ||
               (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) ||
               (bytes[0] == 192 && bytes[1] == 168) ||
               (bytes[0] == 100 && bytes[1] is >= 64 and <= 127) ||
               (bytes[0] == 169 && bytes[1] == 254);
    }

    internal static bool IsSelectedSubnet(
        IReadOnlySet<string>? selectedSubnets,
        string scanCidr,
        IPAddress localAddress)
    {
        if (selectedSubnets is null || selectedSubnets.Contains(scanCidr)) return true;
        var localValue = ToUInt32(localAddress.GetAddressBytes());
        foreach (var selected in selectedSubnets)
        {
            var parts = selected.Split('/', 2);
            if (parts.Length != 2 ||
                !IPAddress.TryParse(parts[0], out var selectedAddress) ||
                selectedAddress.AddressFamily != AddressFamily.InterNetwork ||
                !int.TryParse(parts[1], out var prefix) || prefix is < 0 or > 32)
                continue;
            var hostBits = 32 - prefix;
            var mask = hostBits == 32 ? 0u : uint.MaxValue << hostBits;
            if ((localValue & mask) == (ToUInt32(selectedAddress.GetAddressBytes()) & mask)) return true;
        }
        return false;
    }

    private static uint ToUInt32(byte[] bytes) =>
        ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];

    private static IPAddress FromUInt32(uint value) => new(
    [
        (byte)(value >> 24),
        (byte)(value >> 16),
        (byte)(value >> 8),
        (byte)value,
    ]);

    /// <summary>
    /// Tailscale is a routed network and deliberately does not forward IPv4
    /// broadcasts. Ask the local Tailscale client for online peers and send the
    /// existing discovery packet to each peer as unicast instead. The phone can
    /// therefore keep using the same discovery listener and response format.
    /// </summary>
    private async Task RefreshTailscaleTargetsAsync(CancellationToken cancellationToken)
    {
        if (DateTimeOffset.UtcNow < _nextTailscaleRefresh) return;
        _nextTailscaleRefresh = DateTimeOffset.UtcNow.AddSeconds(10);

        var executable = FindTailscaleExecutable();
        if (executable is null)
        {
            _tailscaleTargets.Clear();
            return;
        }

        try
        {
            var startInfo = new ProcessStartInfo(executable)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            startInfo.ArgumentList.Add("status");
            startInfo.ArgumentList.Add("--json");

            using var process = Process.Start(startInfo);
            if (process is null) return;

            var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                return;
            }

            var output = await outputTask;
            _ = await errorTask;
            if (process.ExitCode != 0) return;

            var targets = ParseOnlineTailscaleIpv4Peers(output);
            _tailscaleTargets.Clear();
            _tailscaleTargets.UnionWith(targets);
            PublishTailscaleMobileCandidates(output);
            DiscoveryActivity?.Invoke(this, targets.Count > 0
                ? $"已读取 {targets.Count} 个 Tailscale 在线地址"
                : "Tailscale 当前没有在线地址");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error) when (
            error is InvalidOperationException or IOException or JsonException or System.ComponentModel.Win32Exception)
        {
            // Tailscale is optional. Local-network discovery must continue even
            // when its client is missing, signed out, upgrading, or unavailable.
            _tailscaleTargets.Clear();
        }
    }

    internal static HashSet<IPAddress> ParseOnlineTailscaleIpv4Peers(string json)
    {
        var result = new HashSet<IPAddress>();
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("Peer", out var peers) ||
            peers.ValueKind != JsonValueKind.Object)
            return result;

        foreach (var peer in peers.EnumerateObject())
        {
            var value = peer.Value;
            if (!value.TryGetProperty("Online", out var online) ||
                online.ValueKind != JsonValueKind.True ||
                !value.TryGetProperty("TailscaleIPs", out var addresses) ||
                addresses.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var item in addresses.EnumerateArray())
            {
                if (item.GetString() is { } text &&
                    IPAddress.TryParse(text, out var address) &&
                    address.AddressFamily == AddressFamily.InterNetwork)
                    result.Add(address);
            }
        }
        return result;
    }

    private void PublishTailscaleMobileCandidates(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("Peer", out var peers) || peers.ValueKind != JsonValueKind.Object)
            return;
        foreach (var peer in peers.EnumerateObject())
        {
            var value = peer.Value;
            if (!value.TryGetProperty("Online", out var online) || online.ValueKind != JsonValueKind.True)
                continue;
            var platform = value.TryGetProperty("OS", out var os) ? os.GetString() ?? "mobile" : "mobile";
            if (platform != "iOS" && !platform.Equals("android", StringComparison.OrdinalIgnoreCase))
                continue;
            var name = value.TryGetProperty("HostName", out var hostName) ? hostName.GetString() : null;
            if (!value.TryGetProperty("TailscaleIPs", out var addresses) || addresses.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var item in addresses.EnumerateArray())
            {
                if (item.GetString() is not { } text || !IPAddress.TryParse(text, out var address) ||
                    address.AddressFamily != AddressFamily.InterNetwork)
                    continue;
                DeviceSeen?.Invoke(this, new DiscoveredDevice
                {
                    Id = $"vpn-candidate:{address}",
                    Name = string.IsNullOrWhiteSpace(name) ? $"VPN 手机 {address}" : name,
                    Platform = $"{platform} · VPN 候选",
                    Address = address.ToString(),
                    ControlPort = ProtocolConstants.ControlPort,
                    Capabilities = ["candidate"],
                    LastSeen = DateTimeOffset.UtcNow,
                    IsOnline = true,
                });
            }
        }
    }

    internal static bool TryParseAdditionalTargets(
        string value,
        out HashSet<IPAddress> targets,
        out string? error)
    {
        targets = [];
        error = null;
        var entries = value.Split([',', ';', '\r', '\n', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var entry in entries)
        {
            var parts = entry.Split('/', 2);
            if (!IPAddress.TryParse(parts[0], out var address) || address.AddressFamily != AddressFamily.InterNetwork)
            {
                error = $"无效的 IPv4 地址：{entry}";
                return false;
            }
            if (parts.Length == 1)
            {
                targets.Add(address);
                continue;
            }
            if (!int.TryParse(parts[1], out var prefix) || prefix is < 24 or > 32)
            {
                error = $"扫描网段仅支持 /24 到 /32：{entry}";
                return false;
            }

            var addressValue = ToUInt32(address.GetAddressBytes());
            var hostBits = 32 - prefix;
            var mask = hostBits == 0 ? uint.MaxValue : uint.MaxValue << hostBits;
            var network = addressValue & mask;
            var count = 1u << hostBits;
            for (uint offset = 0; offset < count; offset++)
            {
                if (count > 2 && (offset == 0 || offset == count - 1)) continue;
                targets.Add(FromUInt32(network + offset));
            }
        }
        return true;
    }

    private static string? FindTailscaleExecutable()
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string[] candidates =
        [
            Path.Combine(programFiles, "Tailscale", "tailscale.exe"),
            Path.Combine(localAppData, "Tailscale", "tailscale.exe"),
        ];
        return candidates.FirstOrDefault(File.Exists) ?? "tailscale";
    }

    private static HashSet<IPAddress> GetBroadcastAddresses(IReadOnlySet<string>? selectedSubnets)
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
                var prefix = maskBytes.Sum(value => System.Numerics.BitOperations.PopCount(value));
                var scanPrefix = Math.Max(prefix, 24);
                var scanHostBits = 32 - scanPrefix;
                var scanNetwork = ToUInt32(addressBytes) & (uint.MaxValue << scanHostBits);
                var cidr = $"{FromUInt32(scanNetwork)}/{scanPrefix}";
                if (!IsSelectedSubnet(selectedSubnets, cidr, unicast.Address)) continue;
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
            _udpDiscoveredAddresses.TryAdd(datagram.RemoteEndPoint.Address, 0);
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
        lock (_scanDelayGate) _scanDelayInterrupt?.Cancel();
        _client?.Dispose();
        _healthClient.Dispose();
        if (_runTask is not null)
        {
            try { await _runTask; }
            catch (ObjectDisposedException) { }
        }
        _stopping.Dispose();
    }
}

