using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;

namespace CRA.ChatService.Tests.Api;

internal sealed class HubConnection(WebSocket socket) : IAsyncDisposable
{
    private readonly Queue<JsonElement> _pending = new();
    private int _invocation;

    internal static async Task<HubConnection> ConnectAsync(TestServer server, string token, string? headerToken = null)
    {
        var client = server.CreateWebSocketClient();
        if (headerToken is not null)
            client.ConfigureRequest = request => request.Headers.Authorization = "Bearer " + headerToken;
        var socket = await client.ConnectAsync(new Uri("wss://localhost/hubs/chat?access_token=" + Uri.EscapeDataString(token)), default)
            .ConfigureAwait(true);
        var connection = new HubConnection(socket);
        await connection.SendAsync(new { protocol = "json", version = 1 }).ConfigureAwait(true);
        var handshake = await connection.ReadAsync().ConfigureAwait(true);
        if (handshake.TryGetProperty("error", out _)) throw new InvalidOperationException("SignalR handshake failed.");
        return connection;
    }

    internal async Task<IReadOnlyList<JsonElement>> InvokeAsync(string method, params object[] arguments)
    {
        var id = (++_invocation).ToString(System.Globalization.CultureInfo.InvariantCulture);
        await SendAsync(new { type = 1, invocationId = id, target = method, arguments }).ConfigureAwait(true);
        var received = new List<JsonElement>();
        while (true)
        {
            var message = await ReadAsync().ConfigureAwait(true);
            received.Add(message);
            if (message.GetProperty("type").GetInt32() == 3 && message.GetProperty("invocationId").GetString() == id)
                return received;
        }
    }

    private async Task SendAsync(object payload)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload) + '\u001e');
        await socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, default).ConfigureAwait(true);
    }

    private async Task<JsonElement> ReadAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (_pending.Count == 0)
        {
            using var payload = new MemoryStream();
            ValueWebSocketReceiveResult result;
            var buffer = new byte[16 * 1024];
            do
            {
                result = await socket.ReceiveAsync(buffer.AsMemory(), timeout.Token).ConfigureAwait(true);
                if (result.MessageType == WebSocketMessageType.Close)
                    throw new InvalidOperationException("SignalR connection closed before invocation completed.");
                payload.Write(buffer.AsSpan(0, result.Count));
            } while (!result.EndOfMessage);

            foreach (var frame in Encoding.UTF8.GetString(payload.GetBuffer().AsSpan(0, checked((int)payload.Length)))
                         .Split('\u001e', StringSplitOptions.RemoveEmptyEntries))
            {
                using var json = JsonDocument.Parse(frame);
                if (json.RootElement.TryGetProperty("type", out var type) && type.GetInt32() == 6) continue;
                _pending.Enqueue(json.RootElement.Clone());
            }
        }
        return _pending.Dequeue();
    }

    public ValueTask DisposeAsync()
    {
        socket.Abort();
        socket.Dispose();
        return ValueTask.CompletedTask;
    }
}
