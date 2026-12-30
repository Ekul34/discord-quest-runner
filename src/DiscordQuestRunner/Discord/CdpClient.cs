using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;

namespace DiscordQuestRunner.Discord;

/// <summary>Minimal Chrome DevTools Protocol client for the Discord window.</summary>
internal sealed class CdpClient : IAsyncDisposable
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(3) };

    private readonly ClientWebSocket _socket = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = [];
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private int _nextId;

    private CdpClient()
    {
    }

    public bool IsConnected => _socket.State == WebSocketState.Open;

    /// <summary>Returns null when Discord is not reachable on the port.</summary>
    public static async Task<CdpClient?> TryConnectAsync(int port, CancellationToken ct)
    {
        Target[]? targets;
        try
        {
            targets = await Http.GetFromJsonAsync<Target[]>($"http://127.0.0.1:{port}/json/list", ct);
        }
        catch (Exception e) when (e is HttpRequestException or JsonException || (e is TaskCanceledException && !ct.IsCancellationRequested))
        {
            return null;
        }

        var target = targets?.FirstOrDefault(t => t is { Type: "page", WebSocketDebuggerUrl: not null } && IsDiscordApp(t.Url));
        if (target is null)
        {
            return null;
        }

        var client = new CdpClient();
        try
        {
            await client._socket.ConnectAsync(new Uri(target.WebSocketDebuggerUrl!), ct);
        }
        catch (WebSocketException)
        {
            await client.DisposeAsync();
            return null;
        }

        _ = Task.Run(client.ReceiveLoopAsync, CancellationToken.None);
        return client;
    }

    public async Task<T?> EvaluateAsync<T>(string expression, CancellationToken ct, bool awaitPromise = false)
    {
        var reply = await SendAsync("Runtime.evaluate", new { expression, returnByValue = true, awaitPromise }, ct);
        if (reply.TryGetProperty("exceptionDetails", out var details))
        {
            var message = details.TryGetProperty("exception", out var ex) && ex.TryGetProperty("description", out var description)
                ? description.GetString()
                : details.GetProperty("text").GetString();
            throw new CdpException(message?.Split('\n')[0] ?? "Script error");
        }

        return reply.GetProperty("result").TryGetProperty("value", out var value)
            ? value.Deserialize<T>(JsonSerializerOptions.Web)
            : default;
    }

    public async Task PressEscapeAsync(CancellationToken ct)
    {
        foreach (var type in (string[])["keyDown", "keyUp"])
        {
            await SendAsync("Input.dispatchKeyEvent", new { type, key = "Escape", code = "Escape", windowsVirtualKeyCode = 27 }, ct);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _socket.Abort();
        _socket.Dispose();
        FailPending();
        await ValueTask.CompletedTask;
    }

    // Discord opens on its old address, discordapp.com, until someone has signed in.
    private static bool IsDiscordApp(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && (uri.Host is "discord.com" or "discordapp.com" || uri.Host.EndsWith(".discord.com", StringComparison.Ordinal));

    private async Task<JsonElement> SendAsync(string method, object parameters, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _nextId);
        var reply = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = reply;
        try
        {
            var payload = JsonSerializer.SerializeToUtf8Bytes(new { id, method, @params = parameters });
            await _sendLock.WaitAsync(ct);
            try
            {
                await _socket.SendAsync(payload, WebSocketMessageType.Text, true, ct);
            }
            finally
            {
                _sendLock.Release();
            }

            return await reply.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
        }
        catch (Exception e) when (e is WebSocketException or ObjectDisposedException or InvalidOperationException or TimeoutException)
        {
            throw new CdpDisconnectedException(e);
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    private async Task ReceiveLoopAsync()
    {
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        try
        {
            while (IsConnected)
            {
                message.SetLength(0);
                ValueWebSocketReceiveResult result;
                do
                {
                    result = await _socket.ReceiveAsync(buffer.AsMemory(), CancellationToken.None);
                    message.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                HandleMessage(message.ToArray());
            }
        }
        catch (Exception e) when (e is WebSocketException or ObjectDisposedException or OperationCanceledException)
        {
            // Discord was closed; callers are told through their pending requests below.
        }
        finally
        {
            FailPending();
        }
    }

    private void HandleMessage(byte[] json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (!root.TryGetProperty("id", out var id) || !_pending.TryGetValue(id.GetInt32(), out var reply))
        {
            return;
        }

        if (root.TryGetProperty("error", out var error))
        {
            reply.TrySetException(new CdpException(error.GetProperty("message").GetString() ?? "Unknown error"));
        }
        else
        {
            reply.TrySetResult(root.GetProperty("result").Clone());
        }
    }

    private void FailPending()
    {
        foreach (var reply in _pending.Values)
        {
            reply.TrySetException(new CdpDisconnectedException());
        }
    }

    private sealed record Target(string Type, string Url, string? WebSocketDebuggerUrl);
}

internal class CdpException(string message, Exception? inner = null) : Exception(message, inner);

internal sealed class CdpDisconnectedException(Exception? inner = null) : CdpException("Lost the connection to Discord.", inner);
