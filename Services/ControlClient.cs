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

public sealed class ControlClient : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource<CommandResponse>> _pending = new();
    private readonly CancellationTokenSource _stopping = new();
    private ClientWebSocket? _socket;
    private Task? _receiveTask;

    public bool IsConnected => _socket?.State == WebSocketState.Open;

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
            await socket.SendAsync(bytes, WebSocketMessageType.Text, true, cancellationToken);
            return await completion.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
        }
        finally
        {
            _pending.TryRemove(requestId, out _);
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
            var requestId = root.GetProperty("requestId").GetString();
            if (requestId is null || !_pending.TryGetValue(requestId, out var completion)) return;
            var success = root.GetProperty("success").GetBoolean();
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

