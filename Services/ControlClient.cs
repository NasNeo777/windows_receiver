using System.Collections.Concurrent;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Ant.MobileCamera.Receiver.Protocol;

namespace Ant.MobileCamera.Receiver.Services;

public sealed record CommandResponse(
    bool Success,
    JsonElement Payload,
    string? ErrorCode,
    string? ErrorMessage);

/// <summary>
/// An event the phone pushed to the receiver over the control socket, for
/// example a request to save the current frame on the computer.
/// </summary>
public sealed record ControlEvent(string Name, JsonElement Payload, int? RequestId);

public sealed class ControlClient : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource<CommandResponse>> _pending = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private ClientWebSocket? _socket;
    private Task? _receiveTask;

    public bool IsConnected => _socket?.State == WebSocketState.Open;

    /// <summary>Raised when the phone pushes an event to the receiver.</summary>
    public event EventHandler<ControlEvent>? EventReceived;

    /// <summary>
    /// Answers an event the phone pushed. The phone has no way to learn the
    /// outcome otherwise, so a save request can report whether a file was
    /// actually written.
    /// </summary>
    public Task SendEventAckAsync(
        string name,
        bool success,
        string? message = null,
        int? requestId = null,
        CancellationToken cancellationToken = default)
    {
        var socket = _socket;
        if (socket?.State != WebSocketState.Open) return Task.CompletedTask;

        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            type = EventTypes.Ack,
            protocolVersion = ProtocolConstants.Version,
            @event = name,
            requestId,
            success,
            message
        });
        return SendRawAsync(socket, bytes, cancellationToken);
    }

    public async Task ConnectAsync(string address, int port, CancellationToken cancellationToken = default)
    {
        await DisconnectAsync();
        _socket = new ClientWebSocket();
        await _socket.ConnectAsync(new Uri($"ws://{address}:{port}/control"), cancellationToken);
        _receiveTask = ReceiveLoopAsync(_socket, _stopping.Token);
    }

    public async Task<CommandResponse> SendAsync(
        string type,
        object? payload = null,
        CancellationToken cancellationToken = default)
    {
        var socket = _socket;
        if (socket?.State != WebSocketState.Open) throw new InvalidOperationException("尚未连接手机。 ");

        var requestId = Guid.NewGuid().ToString("N");
        var completion = new TaskCompletionSource<CommandResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pending.TryAdd(requestId, completion)) throw new InvalidOperationException("无法创建请求。 ");

        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new
            {
                type,
                protocolVersion = ProtocolConstants.Version,
                requestId,
                sentAt = DateTimeOffset.UtcNow,
                payload = payload ?? new { }
            });
            await SendRawAsync(socket, bytes, cancellationToken);
            return await completion.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
        }
        finally
        {
            _pending.TryRemove(requestId, out _);
        }
    }

    /// <summary>
    /// Sends one text frame. A WebSocket allows only one send at a time, so
    /// every sender goes through the same gate.
    /// </summary>
    private async Task SendRawAsync(ClientWebSocket socket, byte[] bytes, CancellationToken cancellationToken)
    {
        await _sendGate.WaitAsync(cancellationToken);
        try
        {
            await socket.SendAsync(bytes, WebSocketMessageType.Text, true, cancellationToken);
        }
        finally
        {
            _sendGate.Release();
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        try
        {
            while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
            {
                using var message = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(buffer, cancellationToken);
                    if (result.MessageType == WebSocketMessageType.Close) return;
                    message.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);
                PublishResponse(message.ToArray());
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (WebSocketException error)
        {
            FailPending(error);
        }
        finally
        {
            FailPending(new IOException("手机控制连接已断开。"));
        }
    }

    private void PublishResponse(byte[] bytes)
    {
        try
        {
            using var json = JsonDocument.Parse(bytes);
            var root = json.RootElement;
            var type = root.TryGetProperty("type", out var typeElement)
                ? typeElement.GetString()
                : null;

            // The phone pushes events over the same socket. They carry no
            // requestId, because the receiver did not ask for them.
            if (type == EventTypes.Notify)
            {
                var name = root.TryGetProperty("event", out var eventElement)
                    ? eventElement.GetString()
                    : null;
                if (string.IsNullOrWhiteSpace(name)) return;
                var eventPayload = root.TryGetProperty("payload", out var eventPayloadElement)
                    ? eventPayloadElement.Clone()
                    : default;
                int? eventRequestId = null;
                if (root.TryGetProperty("requestId", out var idValue) &&
                    idValue.ValueKind == JsonValueKind.Number &&
                    idValue.TryGetInt32(out var parsedId))
                {
                    eventRequestId = parsedId;
                }
                EventReceived?.Invoke(this, new ControlEvent(name, eventPayload, eventRequestId));
                return;
            }

            var requestId = root.TryGetProperty("requestId", out var idElement) &&
                            idElement.ValueKind == JsonValueKind.String
                ? idElement.GetString()
                : null;
            if (requestId is null || !_pending.TryGetValue(requestId, out var completion)) return;
            var success = root.TryGetProperty("success", out var successElement) &&
                          successElement.GetBoolean();
            var payload = root.TryGetProperty("payload", out var payloadElement)
                ? payloadElement.Clone()
                : default;
            string? errorCode = null;
            string? errorMessage = null;
            if (root.TryGetProperty("error", out var error))
            {
                errorCode = error.TryGetProperty("code", out var code) ? code.GetString() : null;
                errorMessage = error.TryGetProperty("message", out var message) ? message.GetString() : null;
            }
            completion.TrySetResult(new CommandResponse(success, payload, errorCode, errorMessage));
        }
        catch (JsonException)
        {
            // A malformed response cannot be correlated safely; request timeout handles it.
        }
        catch (InvalidOperationException)
        {
            // A message with an unexpected shape is ignored rather than
            // breaking the receive loop.
        }
    }

    private void FailPending(Exception error)
    {
        foreach (var item in _pending.Values) item.TrySetException(error);
    }

    public async Task DisconnectAsync()
    {
        var socket = _socket;
        _socket = null;
        if (socket is null) return;
        try
        {
            if (socket.State == WebSocketState.Open)
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "disconnect", CancellationToken.None);
        }
        catch (WebSocketException)
        {
        }
        socket.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync();
        await _stopping.CancelAsync();
        if (_receiveTask is not null)
        {
            try { await _receiveTask; }
            catch (Exception) when (_stopping.IsCancellationRequested) { }
        }
        _stopping.Dispose();
    }
}

