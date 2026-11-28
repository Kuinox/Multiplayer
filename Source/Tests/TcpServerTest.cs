using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using LiteNetLib;
using Multiplayer.Common;

namespace Tests;

[NonParallelizable]
public class TcpServerTest
{
    private readonly List<Action> teardownActions = new();

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        ServerLog.detailEnabled = true;
        ServerLog.verboseEnabled = true;
        ServerLog.error = Assert.Fail;
    }

    [TearDown]
    public void TearDown()
    {
        foreach (var action in teardownActions)
            action();
        teardownActions.Clear();
    }

    private class TestTcpClient : TcpConnection
    {
        public DisconnectReason? disconnected;

        public void Start(int port)
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            socket.Connect(new IPEndPoint(IPAddress.Loopback, port));
            socket.Send(Magic);
            var reply = new byte[Magic.Length];
            Assert.That(ReceiveExact(socket, reply, reply.Length), Is.True);
            Assert.That(reply, Is.EqualTo(Magic));
            Run(socket);
        }

        protected override void OnDisconnected(DisconnectReason reason, byte[]? goodbye) => disconnected = reason;
    }

    // The whole join, world download included, over TCP. A 5 MB world spans hundreds of fragments.
    [Test]
    public void JoinOverTcp()
    {
        var server = MakeServer(out var port);
        server.worldData.savedGame = new byte[5_000_000];
        new Random(1).NextBytes(server.worldData.savedGame);

        var client = new TestTcpClient { username = "test1" };
        // Handlers register once per process: another test may have done it already
        try { MpConnectionState.SetImplementation(ConnectionStateEnum.ClientJoining, typeof(TestJoiningState)); }
        catch (Exception e) when (e.Message.Contains("already has a handler")) { }
        client.Start(port);
        client.ChangeState(ConnectionStateEnum.ClientJoining);

        var timeoutWatch = Stopwatch.StartNew();
        while (true)
        {
            client.Poll();

            if (server.InitDataState == InitDataState.Complete && server.playerManager.Players.Count == 0)
                break; // Joined, downloaded the world and left

            if (timeoutWatch.ElapsedMilliseconds > 10000)
                Assert.Fail($"Timeout, client state {client.State}, players {server.playerManager.Players.Count}");

            Thread.Sleep(10);
        }

        Assert.That(client.BytesReceived, Is.GreaterThan(5_000_000));
    }

    // Run on a slowed link to compare: see the commit adding it. Prints the time of a 10 MB world download.
    [Test, Explicit]
    public void BenchWorldDownload([Values("tcp", "litenet")] string transport)
    {
        // The test client ignores some in-game packets (time control...) that a slow join can receive
        ServerLog.error = s => Console.WriteLine($"Error: {s}");
        var server = MakeServer(out var tcpPort, out var liteNetPort);
        server.worldData.savedGame = new byte[10_000_000];
        new Random(1).NextBytes(server.worldData.savedGame);

        // TestNetListener registers the handlers itself
        if (transport == "tcp")
            try { MpConnectionState.SetImplementation(ConnectionStateEnum.ClientJoining, typeof(TestJoiningState)); }
            catch (Exception e) when (e.Message.Contains("already has a handler")) { }

        var watch = Stopwatch.StartNew();
        Action poll;
        if (transport == "tcp")
        {
            var client = new TestTcpClient { username = "test1" };
            client.Start(tcpPort);
            client.ChangeState(ConnectionStateEnum.ClientJoining);
            poll = client.Poll;
        }
        else
        {
            var listener = new TestNetListener(typeof(TestJoiningState));
            var man = new NetManager(listener);
            LiteNetConnection.Configure(man);
            man.Start();
            man.Connect("127.0.0.1", liteNetPort, "");
            teardownActions.Add(() => man.Stop());
            poll = () => man.PollEvents();
        }

        while (!(server.InitDataState == InitDataState.Complete && server.playerManager.Players.Count == 0))
        {
            poll();
            if (watch.ElapsedMilliseconds > 300_000) Assert.Fail("Timeout");
            Thread.Sleep(5);
        }

        Console.WriteLine($"BENCH {transport}: {watch.ElapsedMilliseconds} ms");
    }

    [Test]
    public void WrongMagicIsDropped()
    {
        var server = MakeServer(out var port);

        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Connect(new IPEndPoint(IPAddress.Loopback, port));
        socket.Send("GET / HTTP/1.1\r\n\r\n"u8.ToArray());
        socket.ReceiveTimeout = 7000;
        var buf = new byte[16];
        // Closed with unread data, so it's a reset rather than a clean close
        try { Assert.That(socket.Receive(buf), Is.EqualTo(0), "the server should close the socket"); }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionReset) { }
        Assert.That(server.playerManager.Players, Is.Empty);
    }

    private MultiplayerServer MakeServer(out int port) => MakeServer(out port, out _);

    private MultiplayerServer MakeServer(out int port, out int liteNetPort)
    {
        var server = MultiplayerServer.instance = new MultiplayerServer(new ServerSettings
        {
            gameName = "Test",
            direct = true,
            directAddress = "127.0.0.1:0",
            lan = false,
            autoJoinPoint = 0
        })
        {
            running = true
        };

        server.worldData.savedGame = Array.Empty<byte>();

        Assert.That(server.settings.TryParseEndpoints(out var endpoints), Is.Null);
        Assert.That(LiteNetManager.Create(server, endpoints, out var liteNet), Is.True);
        server.netManagers.Add(liteNet);
        liteNetPort = liteNet.netManagers[0].manager.LocalPort;
        var tcp = TcpNetManager.Create(server, endpoints);
        Assert.That(tcp, Is.Not.Null);
        server.netManagers.Add(tcp!);
        port = tcp!.FirstPort;

        var serverThread = new Thread(server.Run) { IsBackground = true };
        server.serverThread = serverThread;
        serverThread.Start();

        teardownActions.Add(() =>
        {
            server.running = false;
            serverThread.Join(timeout: TimeSpan.FromSeconds(2));
            tcp.Stop();
            liteNet.Stop();
        });

        return server;
    }
}
