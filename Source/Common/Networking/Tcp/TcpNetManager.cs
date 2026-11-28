using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using LiteNetLib;
using Multiplayer.Common.Networking.Packet;

namespace Multiplayer.Common;

public class ServerTcpConnection : TcpConnection
{
    public readonly IPEndPoint remote;
    internal MpDisconnectReason? disconnectedWith;

    internal ServerTcpConnection(Socket socket)
    {
        remote = (IPEndPoint)socket.RemoteEndPoint;
        Run(socket);
    }

    protected override void OnDisconnected(DisconnectReason reason, byte[]? goodbye)
    {
        disconnectedWith = reason is DisconnectReason.DisconnectPeerCalled or DisconnectReason.RemoteConnectionClose
            ? MpDisconnectReason.ClientLeft
            : MpDisconnectReason.NetFailed;

        if (disconnectedWith != MpDisconnectReason.ClientLeft)
            ServerLog.Log($"Peer {this} disconnected unexpectedly: {reason}");
    }

    /// Turns the connection down before it becomes a player
    internal void Reject(MpDisconnectReason reason) => OnClose(new ServerDisconnectPacket { reason = reason, data = [] });

    public override string ToString() => $"TcpConnection ({remote}) ({username})";
}

/// Accepts Multiplayer TCP connections (see TcpConnection) on the same ports as the LiteNet server.
public class TcpNetManager : INetManager
{
    private readonly MultiplayerServer server;
    private readonly List<TcpListener> listeners = [];
    private readonly ConcurrentQueue<Socket> handshaken = new();
    private readonly List<ServerTcpConnection> connections = [];
    private volatile bool running = true;

    private TcpNetManager(MultiplayerServer server) => this.server = server;

    public int FirstPort => ((IPEndPoint)listeners[0].LocalEndpoint).Port;

    /// Listens on every endpoint it can bind. Null if none could be bound.
    public static TcpNetManager? Create(MultiplayerServer server, IEnumerable<IPEndPoint> endpoints)
    {
        var man = new TcpNetManager(server);
        foreach (var endpoint in endpoints)
        {
            try
            {
                var listener = new TcpListener(endpoint);
                if (endpoint.AddressFamily == AddressFamily.InterNetworkV6)
                    listener.Server.SetSocketOption(SocketOptionLevel.IPv6, SocketOptionName.IPv6Only, true);
                listener.Start();
                man.listeners.Add(listener);
                new Thread(() => man.AcceptLoop(listener)) { IsBackground = true, Name = $"MP TCP accept {endpoint}" }.Start();
                ServerLog.Detail($"Listening for TCP at {endpoint}");
            }
            catch (Exception e)
            {
                ServerLog.Error($"Failed to listen for TCP at {endpoint}: {e.Message}");
            }
        }

        if (man.listeners.Count == 0) return null;
        return man;
    }

    private void AcceptLoop(TcpListener listener)
    {
        while (running)
        {
            Socket socket;
            try
            {
                socket = listener.AcceptSocket();
            }
            catch (Exception)
            {
                if (!running) return;
                Thread.Sleep(100);
                continue;
            }

            ThreadPool.QueueUserWorkItem(_ => Handshake(socket));
        }
    }

    private void Handshake(Socket socket)
    {
        try
        {
            socket.ReceiveTimeout = TcpConnection.HandshakeTimeoutMs;
            var magic = new byte[TcpConnection.Magic.Length];
            if (!TcpConnection.ReceiveExact(socket, magic, magic.Length) || !magic.SequenceEqual(TcpConnection.Magic))
            {
                socket.Close();
                return;
            }

            socket.ReceiveTimeout = 0;
            socket.Send(TcpConnection.Magic);
            handshaken.Enqueue(socket);
        }
        catch (Exception)
        {
            try { socket.Close(); } catch { }
        }
    }

    public void Tick()
    {
        while (handshaken.TryDequeue(out var socket))
            Accept(socket);

        foreach (var conn in connections.ToArray())
        {
            conn.Poll();
            if (conn.disconnectedWith is { } reason)
            {
                connections.Remove(conn);
                server.playerManager.SetDisconnected(conn, reason);
            }
        }
    }

    private void Accept(Socket socket)
    {
        var conn = new ServerTcpConnection(socket);

        if (server.playerManager.OnPreConnect(conn.remote.Address) is { } rejectReason)
        {
            // Not a player yet: send the reason and drop it
            conn.Reject(rejectReason);
            return;
        }

        conn.ChangeState(ConnectionStateEnum.ServerJoining);
        connections.Add(conn);
        server.playerManager.OnConnected(conn);
    }

    public void Stop()
    {
        running = false;
        foreach (var listener in listeners)
            try { listener.Stop(); } catch { }
        listeners.Clear();

        foreach (var conn in connections)
            conn.Close(MpDisconnectReason.ServerClosed);
        connections.Clear();
    }

    public string GetDiagnosticsName() => $"Server (TCP) {string.Join(", ", listeners.Select(l => l.LocalEndpoint))}";

    public string GetDiagnosticsInfo()
    {
        var text = new StringBuilder();
        foreach (var conn in connections.ToArray())
            text.AppendLine($"{conn.remote} {conn.username}: {conn.StatsString()}");
        return text.ToString();
    }
}
