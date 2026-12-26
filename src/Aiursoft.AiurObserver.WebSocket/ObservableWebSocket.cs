using System.Net.WebSockets;
using System.Text;
using Microsoft.AspNetCore.Connections;

namespace Aiursoft.AiurObserver.WebSocket;

public class ObservableWebSocket : AsyncObservable<string>, IConsumer<string>
{
    public const int DefaultMaxMessageSize = 4 * 1024 * 1024;
    private const int ReceiveChunkSize = 4 * 1024;
    private const int MaxRetainedBufferCapacity = 64 * 1024;

    private volatile bool _dropped;
    private readonly System.Net.WebSockets.WebSocket _ws;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    
    public bool Connected => !_dropped && _ws.State == WebSocketState.Open;
    
    public ObservableWebSocket(System.Net.WebSockets.WebSocket ws)
    {
        if (ws.State != WebSocketState.Open)
        {
            throw new WebSocketException("WebSocket is not open! Please first `Accept` or `Connect` the WebSocket.");
        }
        _ws = ws;
    }
    
    /// <summary>Sends one message; transport failures abort the connection and propagate to the caller.</summary>
    public async Task Send(string message, CancellationToken token = default)
    {
        await _sendLock.WaitAsync(token);
        try
        {
            if (!Connected)
            {
                throw new WebSocketException("WebSocket is not connected!");
            }

            var buffer = new ArraySegment<byte>(Encoding.UTF8.GetBytes(message));
            await _ws.SendAsync(buffer, WebSocketMessageType.Text, true, token);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ConnectionAbortedException)
        {
            DropConnection();
            throw;
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private void DropConnection()
    {
        _dropped = true;
        RemoveAllListeners();
        _ws.Abort();
    }

    // ReSharper disable once UnusedMember.Global
    public Task Listen(CancellationToken token = default) => Listen(DefaultMaxMessageSize, token);

    // ReSharper disable once UnusedMember.Global
    public async Task Listen(int maxMessageSize, CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxMessageSize);

        var receiveBuffer = new byte[ReceiveChunkSize];
        var receiveSegment = new ArraySegment<byte>(receiveBuffer);
        var messageStream = new MemoryStream();
        var closedCleanly = false;

        try
        {
            while (true)
            {
                messageStream.SetLength(0);
                long totalFrameBytes = 0;
                WebSocketReceiveResult message;

                do
                {
                    message = await _ws.ReceiveAsync(receiveSegment, token);

                    switch (message.MessageType)
                    {
                        case WebSocketMessageType.Text:
                            totalFrameBytes += message.Count;
                            if (totalFrameBytes > maxMessageSize)
                            {
                                await CloseForOversizedMessageAsync(token);
                                closedCleanly = true;
                                return;
                            }

                            if (message.Count > 0)
                            {
                                messageStream.Write(receiveBuffer, 0, message.Count);
                            }

                            break;
                        case WebSocketMessageType.Close:
                            if (_ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                            {
                                await _ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Closed by client.", token);
                            }

                            closedCleanly = true;
                            _dropped = true;
                            return;
                        case WebSocketMessageType.Binary:
                            totalFrameBytes += message.Count;
                            if (totalFrameBytes > maxMessageSize)
                            {
                                await CloseForOversizedMessageAsync(token);
                                closedCleanly = true;
                                return;
                            }

                            break;
                        default:
                            throw new ArgumentOutOfRangeException();
                    }

                } while (!message.EndOfMessage);

                if (message.MessageType == WebSocketMessageType.Text)
                {
                    var messageString = Encoding.UTF8.GetString(messageStream.GetBuffer(), 0, (int)messageStream.Length);
                    await BroadcastAsync(messageString);
                }

                if (messageStream.Capacity > MaxRetainedBufferCapacity)
                {
                    messageStream.Dispose();
                    messageStream = new MemoryStream();
                }

                if (_ws.State != WebSocketState.Open)
                {
                    _dropped = true;
                    return;
                }
            }
        }
        catch (WebSocketException)
        {
            // Ignore. This happens when the client closes the connection.
        }
        catch (TaskCanceledException)
        {
            // Ignore. This happens when the client closes the connection.
        }
        catch (ConnectionAbortedException)
        {
            // Ignore. This happens when the client closes the connection.
        }
        catch (OperationCanceledException)
        {
            // Ignore. This happens when the client closes the connection.
        }
        finally
        {
            messageStream.Dispose();
            if (closedCleanly)
            {
                _dropped = true;
                RemoveAllListeners();
            }
            else
            {
                DropConnection();
            }
        }
    }

    private async Task CloseForOversizedMessageAsync(CancellationToken token)
    {
        _dropped = true;
        if (_ws.State != WebSocketState.Open)
        {
            return;
        }

        try
        {
            var closeToken = token.IsCancellationRequested ? CancellationToken.None : token;
            await _ws.CloseOutputAsync(
                WebSocketCloseStatus.MessageTooBig,
                "Message exceeds maximum allowed size.",
                closeToken);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ConnectionAbortedException or ObjectDisposedException)
        {
            // Best-effort close frame when the peer has already disconnected.
        }
    }

    // ReSharper disable once UnusedMember.Global
    public Task Close(CancellationToken token = default)
    {
        _dropped = true;
        lock (ObserversEditLock)
        {
            Observers.Clear();
        }

        if (_ws.State == WebSocketState.Open)
        {
            if (!token.IsCancellationRequested) 
            {
                return _ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Close the connection.", token);
            }
            else
            {
                return _ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Close the connection.", CancellationToken.None);
            }
        }

        return Task.CompletedTask;
    }

    public async Task Consume(string message)
    {
        if (!Connected)
        {
            return;
        }

        try
        {
            await Send(message);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ConnectionAbortedException)
        {
            // Send() has already aborted and dropped this broken connection; isolate sibling subscribers.
        }
    }
}
