using System.Net.WebSockets;
using Microsoft.AspNetCore.Connections;
using Aiursoft.AiurObserver.DefaultConsumers;
using Aiursoft.AiurObserver.WebSocket;
using Aiursoft.AiurObserver.WebSocket.Server;
using Aiursoft.CSTools.Tools;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

// ReSharper disable StringLiteralTypo

namespace Aiursoft.AiurObserver.Tests;

[TestClass]
public class WebSocketTests
{
    [TestMethod]
    public async Task TestWebSocket()
    {
        var port = Network.GetAvailablePort();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
        var app = builder.Build();
        app.UseWebSockets();
        app.Use(async (HttpContext context, RequestDelegate _) =>
        {
            var client = await context.AcceptWebSocketClient();
            client
                .Filter(t => t == "ping")
                .Map(_ => "pong")
                .Subscribe(client);

            await client.Listen(context.RequestAborted);
        });

        await app.StartAsync();

        var client = await $"ws://localhost:{port}/".ConnectAsWebSocketServer();

        var count = new MessageCounter<string>();
        client.Subscribe(count);

        var stage = new MessageStageLast<string>();
        client.Subscribe(stage);

        await Task.Factory.StartNew(() => client.Listen());

        await client.Send("ping");
        await client.Send("aaaaa");
        await client.Send("bbbbb");
        await client.Send("ccccc");
        await client.Send("ping");

        await Task.Delay(300);
        Assert.AreEqual(2, count.Count);
        Assert.AreEqual("pong", stage.Stage);

        await client.Close();
    }

    [TestMethod]
    public async Task TestClientDisconnect()
    {
        var port = Network.GetAvailablePort();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
        var app = builder.Build();
        app.UseWebSockets();
        app.Use(async (HttpContext context, RequestDelegate _) =>
        {
            var client = await context.AcceptWebSocketClient();
            client.Subscribe(new MessageCounter<string>());
            await client.Listen(context.RequestAborted);
        });

        await app.StartAsync();

        var client = await $"ws://localhost:{port}/".ConnectAsWebSocketServer();
        await Task.Factory.StartNew(() => client.Listen());

        await client.Send("ping");
        await client.Close(); // Client closes the connection

        await Task.Delay(100); // Give server some time to process

        Assert.IsFalse(client.Connected); // Client should be disconnected
    }

    [TestMethod]
    public async Task TestServerDisconnect()
    {
        var port = Network.GetAvailablePort();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
        var app = builder.Build();
        app.UseWebSockets();
        app.Use(async (HttpContext context, RequestDelegate _) =>
        {
            var client = await context.AcceptWebSocketClient();
            await client.Send("server message"); // Initial message from server
            await Task.Delay(100); // Simulate some processing time
            await client.Close(); // Server closes the connection
        });

        await app.StartAsync();

        var client = await $"ws://localhost:{port}/".ConnectAsWebSocketServer();
        var receivedMessages = new List<string>();
        client.Subscribe(m =>
        {
            receivedMessages.Add(m);
            return Task.CompletedTask;
        });

        await Task.Factory.StartNew(() => client.Listen());

        await Task.Delay(200); // Wait to ensure server closes the connection

        Assert.IsFalse(client.Connected); // Client should be disconnected gracefully
        Assert.Contains("server message", receivedMessages); // Verify message reception before disconnect
    }

    [TestMethod]
    public async Task TestServerReflection()
    {
        var port = Network.GetAvailablePort();
        var builder = WebApplication.CreateBuilder();
        var reflector = new AsyncReflector<string>();
        builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
        var app = builder.Build();
        app.UseWebSockets();
        app.Use(async (HttpContext context, RequestDelegate _) =>
        {
            var ws = await context.AcceptWebSocketClient();
            reflector.Subscribe(ws);
            ws.Subscribe(reflector);
            await ws.Listen(context.RequestAborted);
        });

        await app.StartAsync();

        var client = await $"ws://localhost:{port}/".ConnectAsWebSocketServer();
        var count = new MessageCounter<string>();
        client.Subscribe(count);
        await Task.Factory.StartNew(() => client.Listen());

        var client2 = await $"ws://localhost:{port}/".ConnectAsWebSocketServer();
        var count2 = new MessageCounter<string>();
        client2.Subscribe(count2);
        await Task.Factory.StartNew(() => client2.Listen());

        Parallel.For(0, 10, _ =>
        {
            for (var j = 0; j < 100 * 500; j++)
            {
                var task1 = client.Send("ping");
                var task2 = client2.Send("pong");
                Task.WhenAll(task1, task2).Wait();
            }
        });

        // 10 * 100 * 500 * 2 = 100 * 100 * 100

        await Task.Delay(2000);
        Assert.AreEqual(100 * 100 * 100, count.Count);
        Assert.AreEqual(100 * 100 * 100, count2.Count);

        await client.Close();
        Assert.IsFalse(client.Connected);
    }

    [TestMethod]
    public async Task TestServerSuddenShutdown()
    {
        var port = Network.GetAvailablePort();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
        var app = builder.Build();
        app.UseWebSockets();
        app.Use(async (HttpContext context, RequestDelegate _) =>
        {
            var client = await context.AcceptWebSocketClient();
            await client.Listen(context.RequestAborted);
        });

        await app.StartAsync();

        var client = await $"ws://localhost:{port}/".ConnectAsWebSocketServer();
        await Task.Factory.StartNew(() => client.Listen());

        await client.Send("ping");
        await app.StopAsync();

        await Task.Delay(100); // 等待处理
        Assert.IsFalse(client.Connected); // 客户端应断开连接
    }

    [TestMethod]
    public async Task TestHighConcurrentClients()
    {
        var port = Network.GetAvailablePort();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
        var app = builder.Build();
        app.UseWebSockets();
        var counter = new MessageCounter<string>();
        app.Use(async (HttpContext context, RequestDelegate _) =>
        {
            var client = await context.AcceptWebSocketClient();
            client.Subscribe(counter);
            await client.Listen(context.RequestAborted);
        });

        await app.StartAsync();

        var tasks = new List<Task>();
        for (var i = 0; i < 1000; i++) // 1000 个并发客户端
        {
            tasks.Add(Task.Run(async () =>
            {
                var client = await $"ws://localhost:{port}/".ConnectAsWebSocketServer();
                await Task.Factory.StartNew(() => client.Listen());
                await client.Send("test1");
                await client.Send("test2");
                await client.Close();
            }));
        }

        await Task.WhenAll(tasks);
        await Task.Delay(2000);

        Assert.AreEqual(2000, counter.Count);
    }

    [TestMethod]
    public async Task TestClientMidConnectionDisconnect()
    {
        var port = Network.GetAvailablePort();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
        var app = builder.Build();
        app.UseWebSockets();
        app.Use(async (HttpContext context, RequestDelegate _) =>
        {
            var client = await context.AcceptWebSocketClient();
            var messageCount = new MessageCounter<string>();
            client.Subscribe(messageCount);

            await client.Listen(context.RequestAborted);
            Assert.IsGreaterThan(0, messageCount.Count); // 确认在断开前收到至少一个消息
        });

        await app.StartAsync();

        var client = await $"ws://localhost:{port}/".ConnectAsWebSocketServer();
        await Task.Factory.StartNew(() => client.Listen());

        // 发送几条消息
        await client.Send("message 1");
        await client.Send("message 2");

        // 模拟客户端中途断开
        await client.Close();

        await Task.Delay(100); // 给服务器一些时间来处理断开事件

        Assert.IsFalse(client.Connected); // 验证客户端确实已断开
    }

    [TestMethod]
    public async Task TestLargeMessageReflection()
    {
        var port = Network.GetAvailablePort();
        var builder = WebApplication.CreateBuilder();
        var reflector = new AsyncReflector<string>();
        builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
        var app = builder.Build();
        app.UseWebSockets();
        app.Use(async (HttpContext context, RequestDelegate _) =>
        {
            var ws = await context.AcceptWebSocketClient();
            reflector.Subscribe(ws);
            ws.Subscribe(reflector);
            await ws.Listen(context.RequestAborted);
        });

        await app.StartAsync();

        var client = await $"ws://localhost:{port}/".ConnectAsWebSocketServer();
        var receivedMessage = string.Empty;
        client.Subscribe(message =>
        {
            receivedMessage = message;
            return Task.CompletedTask;
        });

        await Task.Factory.StartNew(() => client.Listen());

        // Generate a random string of length 0xFFFF
        var random = new Random();
        var buffer = new byte[0xFFFF];
        random.NextBytes(buffer);
        var originalMessage = Convert.ToBase64String(buffer); // Use Base64 to ensure it's a valid text message

        await client.Send(originalMessage);

        // Wait for the message to be reflected back
        var timeoutTask = Task.Delay(5000); // 5-second timeout
        while (string.IsNullOrEmpty(receivedMessage) && !timeoutTask.IsCompleted)
        {
            await Task.Delay(100);
        }

        Assert.AreEqual(originalMessage, receivedMessage, "The reflected message should match the original message.");

        await client.Close();
        Assert.IsFalse(client.Connected);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    public async Task FailedSendIsVisibleAndReleasesTheReceiveLoop(int failure)
    {
        Exception expected = failure switch
        {
            0 => new WebSocketException("Connection lost"),
            1 => new TaskCanceledException("Send timed out"),
            _ => new ConnectionAbortedException("Peer disconnected")
        };
        using var transport = new FailedTransport(expected);
        var connection = new ObservableWebSocket(transport);
        var listening = connection.Listen();
        try
        {
            await connection.Send("metrics");
            Assert.Fail("A failed send must not report success.");
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ConnectionAbortedException)
        {
            Assert.AreSame(expected, ex);
        }
        Assert.IsFalse(connection.Connected);
        await listening.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(1, transport.SendAttempts);
        try
        {
            await connection.Send("next metrics");
            Assert.Fail("A disconnected socket must reject subsequent sends.");
        }
        catch (WebSocketException) { }
        Assert.AreEqual(1, transport.SendAttempts);
    }

    [TestMethod]
    public async Task Listen_InvalidMaxMessageSizeThrows()
    {
        using var transport = new FailedTransport(new WebSocketException("unused"));
        var connection = new ObservableWebSocket(transport);
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => connection.Listen(0));
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => connection.Listen(-1));
    }

    [TestMethod]
    public async Task Listen_RejectsOversizedFragmentedTextMessageWithMessageTooBig()
    {
        var port = Network.GetAvailablePort();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
        var app = builder.Build();
        app.UseWebSockets();

        var serverReceived = new List<string>();
        var serverReceivedLock = new object();
        var serverListenDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ObservableWebSocket? serverSocket = null;

        app.Use(async (HttpContext context, RequestDelegate _) =>
        {
            var ws = await context.AcceptWebSocketClient();
            serverSocket = ws;
            ws.Subscribe(msg =>
            {
                lock (serverReceivedLock)
                {
                    serverReceived.Add(msg);
                }

                return Task.CompletedTask;
            });

            await ws.Listen(128, context.RequestAborted);
            serverListenDone.TrySetResult(ws.Connected);
        });

        await app.StartAsync();
        try
        {
            using var client = new ClientWebSocket();
            await client.ConnectAsync(new Uri($"ws://localhost:{port}/"), CancellationToken.None);

            var exactPayload = new string('a', 128);
            await client.SendAsync(
                System.Text.Encoding.UTF8.GetBytes(exactPayload),
                WebSocketMessageType.Text,
                endOfMessage: true,
                CancellationToken.None);

            var chunk = System.Text.Encoding.UTF8.GetBytes(new string('b', 96));
            await client.SendAsync(chunk, WebSocketMessageType.Text, endOfMessage: false, CancellationToken.None);
            await client.SendAsync(chunk, WebSocketMessageType.Text, endOfMessage: false, CancellationToken.None);
            await client.SendAsync(chunk, WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);

            var readBuffer = new byte[256];
            var closeResult = await client.ReceiveAsync(readBuffer, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(WebSocketMessageType.Close, closeResult.MessageType);
            Assert.AreEqual(WebSocketCloseStatus.MessageTooBig, closeResult.CloseStatus);

            var serverStillConnected = await serverListenDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsFalse(serverStillConnected);
            Assert.IsNotNull(serverSocket);
            Assert.IsFalse(serverSocket.Connected);

            lock (serverReceivedLock)
            {
                Assert.HasCount(1, serverReceived);
                Assert.AreEqual(exactPayload, serverReceived[0]);
            }
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [TestMethod]
    public async Task Listen_RejectsOversizedBinaryFragments()
    {
        using var transport = new InfiniteBinaryTransport(chunkSize: 1024);
        var connection = new ObservableWebSocket(transport);
        var broadcasted = 0;
        connection.Subscribe(_ =>
        {
            Interlocked.Increment(ref broadcasted);
            return Task.CompletedTask;
        });

        await connection.Listen(2048).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(0, broadcasted);
        Assert.IsFalse(connection.Connected);
        Assert.AreEqual(WebSocketCloseStatus.MessageTooBig, transport.SentCloseStatus);
        Assert.AreEqual(3, transport.ChunksDelivered);
    }

    [TestMethod]
    public async Task ReflectorBroadcast_IsolatesBrokenSubscriberWithoutKillingSenderOrHealthyPeers()
    {
        var port = Network.GetAvailablePort();
        var builder = WebApplication.CreateBuilder();
        var reflector = new AsyncReflector<string>();
        builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
        var app = builder.Build();
        app.UseWebSockets();

        using var brokenTransport = new FailedTransport(new WebSocketException("Broken peer"));
        var brokenSubscriber = new ObservableWebSocket(brokenTransport);
        reflector.Subscribe(brokenSubscriber);

        app.Use(async (HttpContext context, RequestDelegate _) =>
        {
            var ws = await context.AcceptWebSocketClient();
            var outgoing = reflector.Subscribe(ws);
            var incoming = ws.Subscribe(reflector);
            try
            {
                await ws.Listen(context.RequestAborted);
            }
            finally
            {
                incoming.Unsubscribe();
                outgoing.Unsubscribe();
            }
        });

        await app.StartAsync();
        try
        {
            var sender = await $"ws://localhost:{port}/".ConnectAsWebSocketServer();
            var peer = await $"ws://localhost:{port}/".ConnectAsWebSocketServer();
            var senderMessages = new List<string>();
            var peerMessages = new List<string>();
            var firstDelivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var peerSecondDelivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var senderSecondDelivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            sender.Subscribe(msg =>
            {
                lock (senderMessages)
                {
                    senderMessages.Add(msg);
                    if (msg == "second") senderSecondDelivered.TrySetResult();
                }

                return Task.CompletedTask;
            });
            peer.Subscribe(msg =>
            {
                lock (peerMessages)
                {
                    peerMessages.Add(msg);
                    if (msg == "first") firstDelivered.TrySetResult();
                    if (msg == "second") peerSecondDelivered.TrySetResult();
                }

                return Task.CompletedTask;
            });

            var senderListen = Task.Run(() => sender.Listen());
            var peerListen = Task.Run(() => peer.Listen());

            await sender.Send("first");
            await firstDelivered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.IsFalse(brokenSubscriber.Connected);
            Assert.AreEqual(1, brokenTransport.SendAttempts);
            Assert.IsTrue(sender.Connected);
            Assert.IsTrue(peer.Connected);

            await sender.Send("second");
            await Task.WhenAll(peerSecondDelivered.Task, senderSecondDelivered.Task).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.AreEqual(1, brokenTransport.SendAttempts);
            lock (senderMessages)
            {
                CollectionAssert.AreEquivalent(new[] { "first", "second" }, senderMessages);
            }

            lock (peerMessages)
            {
                CollectionAssert.AreEquivalent(new[] { "first", "second" }, peerMessages);
            }

            await sender.Close();
            await peer.Close();
            await Task.WhenAll(senderListen, peerListen).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [TestMethod]
    public async Task SendUtf8AndLazyReceiveStream_HandleEmptySingleMultiFragmentAndClose()
    {
        var port = Network.GetAvailablePort();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
        var app = builder.Build();
        app.UseWebSockets();

        var serverReceived = new List<string>();
        var serverReceivedLock = new object();
        var expectedCount = 3;
        var allReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ObservableWebSocket? serverSocket = null;

        app.Use(async (HttpContext context, RequestDelegate _) =>
        {
            var ws = await context.AcceptWebSocketClient();
            serverSocket = ws;
            ws.Subscribe(msg =>
            {
                lock (serverReceivedLock)
                {
                    serverReceived.Add(msg);
                    if (serverReceived.Count >= expectedCount)
                    {
                        allReceived.TrySetResult();
                    }
                }

                return Task.CompletedTask;
            });

            await ws.Listen(64 * 1024, context.RequestAborted);
        });

        await app.StartAsync();
        try
        {
            var client = await $"ws://localhost:{port}/".ConnectAsWebSocketServer();
            var clientListen = Task.Run(() => client.Listen());

            var sharedUtf8 = System.Text.Encoding.UTF8.GetBytes("你好 AiurObserver 🚀");
            var largeMultiFragment = new string('x', 12 * 1024);

            await client.Send(string.Empty);
            await client.SendUtf8(sharedUtf8);
            await client.SendUtf8(System.Text.Encoding.UTF8.GetBytes(largeMultiFragment));

            await allReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));

            lock (serverReceivedLock)
            {
                Assert.HasCount(3, serverReceived);
                Assert.AreEqual(string.Empty, serverReceived[0]);
                Assert.AreEqual("你好 AiurObserver 🚀", serverReceived[1]);
                Assert.AreEqual(largeMultiFragment, serverReceived[2]);
            }

            Assert.IsNotNull(serverSocket);
            Assert.IsGreaterThan(0, serverSocket.GetListenerCount());

            await client.Close();
            await clientListen.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(0, client.GetListenerCount());
            await Assert.ThrowsExactlyAsync<WebSocketException>(() => client.SendUtf8(sharedUtf8));
        }
        finally
        {
            await app.StopAsync();
        }
    }

    private sealed class InfiniteBinaryTransport(int chunkSize) : System.Net.WebSockets.WebSocket
    {
        private WebSocketState _state = WebSocketState.Open;
        public int ChunksDelivered { get; private set; }
        public WebSocketCloseStatus? SentCloseStatus { get; private set; }
        public override WebSocketCloseStatus? CloseStatus => SentCloseStatus;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;
        public override void Abort() => _state = WebSocketState.Aborted;
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) =>
            Task.CompletedTask;
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            ChunksDelivered++;
            var count = Math.Min(chunkSize, buffer.Count);
            return Task.FromResult(new WebSocketReceiveResult(count, WebSocketMessageType.Binary, endOfMessage: false));
        }
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
            CloseOutputAsync(closeStatus, statusDescription, cancellationToken);
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            SentCloseStatus = closeStatus;
            _state = WebSocketState.CloseSent;
            return Task.CompletedTask;
        }
        public override void Dispose() => Abort();
    }

    private sealed class FailedTransport(Exception failure) : System.Net.WebSockets.WebSocket
    {
        private readonly TaskCompletionSource<WebSocketReceiveResult> _receive = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private WebSocketState _state = WebSocketState.Open;
        public int SendAttempts { get; private set; }
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;
        public override void Abort()
        {
            _state = WebSocketState.Aborted;
            _receive.TrySetException(new WebSocketException("Connection aborted"));
        }
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            SendAttempts++;
            return Task.FromException(failure);
        }
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) =>
            _receive.Task.WaitAsync(cancellationToken);
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Dispose() => Abort();
    }

}
