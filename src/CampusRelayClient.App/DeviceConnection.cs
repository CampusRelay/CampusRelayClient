using System.IO;
using System.Net.WebSockets;
using System.Text;

namespace CampusRelayClient.App;

/// <summary>教室设备的 WebSocket 连接：自动重连、周期心跳与在线状态。</summary>
public sealed class DeviceConnection : IAsyncDisposable
{
    private readonly Uri _uri;
    private readonly string _deviceSecret;
    private readonly TimeSpan _heartbeatInterval;
    private readonly TimeSpan _maxReconnectDelay;
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
    private readonly CancellationTokenSource _cts = new();
    private ClientWebSocket? _socket;
    private Task? _loop;
    private bool _disposed;

    public bool IsOnline { get; private set; }
    public event Action<bool>? OnlineChanged;
    public event Action<string>? TextReceived;

    public DeviceConnection(Uri uri, string deviceSecret, TimeSpan? heartbeatInterval = null, TimeSpan? maxReconnectDelay = null)
    {
        _uri = uri;
        _deviceSecret = deviceSecret;
        _heartbeatInterval = heartbeatInterval ?? TimeSpan.FromSeconds(25);
        _maxReconnectDelay = maxReconnectDelay ?? TimeSpan.FromSeconds(30);
    }

    public void Start()
    {
        if (_loop is not null) return;
        _loop = Task.Run(() => RunAsync(_cts.Token));
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var retryDelay = TimeSpan.FromSeconds(1);
        while (!ct.IsCancellationRequested)
        {
            using var socket = new ClientWebSocket();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            try
            {
                socket.Options.SetRequestHeader("Authorization", "Bearer " + _deviceSecret);
                using var connectAttempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connectAttempt.CancelAfter(ConnectTimeout);
                await socket.ConnectAsync(_uri, connectAttempt.Token);
                _socket = socket;
                SetOnline(true);
                retryDelay = TimeSpan.FromSeconds(1);
                var receive = ReceiveLoopAsync(socket, linked.Token);
                var heartbeat = HeartbeatLoopAsync(socket, linked.Token);
                await Task.WhenAny(receive, heartbeat);
                linked.Cancel();
                try { await Task.WhenAll(receive, heartbeat); }
                catch (OperationCanceledException) { }
                catch (WebSocketException) { }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception) { /* 重连由下面的退避延迟统一处理 */ }
            finally
            {
                _socket = null;
                SetOnline(false);
            }

            if (ct.IsCancellationRequested) break;
            try { await Task.Delay(retryDelay, ct); }
            catch (OperationCanceledException) { break; }
            retryDelay = TimeSpan.FromSeconds(Math.Min(retryDelay.TotalSeconds * 2, _maxReconnectDelay.TotalSeconds));
        }
    }

    private async Task HeartbeatLoopAsync(ClientWebSocket socket, CancellationToken ct)
    {
        var ping = Encoding.UTF8.GetBytes("ping");
        while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
        {
            await Task.Delay(_heartbeatInterval, ct);
            if (socket.State != WebSocketState.Open) return;
            await socket.SendAsync(new ArraySegment<byte>(ping), WebSocketMessageType.Text, true, ct);
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[8192];
        var message = new MemoryStream();
        while (socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "closing", ct);
                return;
            }
            if (result.MessageType != WebSocketMessageType.Text) continue;
            message.Write(buffer, 0, result.Count);
            if (!result.EndOfMessage) continue;
            var payload = Encoding.UTF8.GetString(message.ToArray());
            message.SetLength(0);
            TextReceived?.Invoke(payload);
        }
    }

    private void SetOnline(bool value)
    {
        if (IsOnline == value) return;
        IsOnline = value;
        OnlineChanged?.Invoke(value);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        if (_socket is { State: WebSocketState.Open } socket)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "closing", timeout.Token);
            }
            catch (Exception) { }
        }
        _cts.Cancel();
        if (_loop is not null)
        {
            try { await _loop; } catch (Exception) { }
        }
        _cts.Dispose();
    }
}