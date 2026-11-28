using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using LiteNetLib;
using Multiplayer.Client.Util;
using Multiplayer.Common;
using Multiplayer.Common.Networking.Packet;

namespace Multiplayer.Client.Networking
{
    /// Client end of the Multiplayer TCP transport (see TcpConnection). Connects in the background; if the server
    /// can't be reached over TCP (an older build, or only the UDP port forwarded) it hands over to LiteNet.
    public class ClientTcpConnection : TcpConnection, ITickableConnection
    {
        private const int ConnectTimeoutMs = 3_000;

        private readonly string address;
        private readonly int port;
        private readonly string username;

        private Socket handshaken;
        private volatile bool attemptFailed;
        private volatile bool abandoned;
        private bool started;

        private ClientTcpConnection(string address, int port, string username)
        {
            this.address = address;
            this.port = port;
            this.username = username;
        }

        public static ClientTcpConnection Connect(string address, int port, string username)
        {
            var conn = new ClientTcpConnection(address, port, username);
            new Thread(conn.ConnectThread) { IsBackground = true, Name = "MP TCP connect" }.Start();
            return conn;
        }

        private void ConnectThread()
        {
            Socket socket = null;
            try
            {
                foreach (var ip in Resolve())
                {
                    socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                    var result = socket.BeginConnect(new IPEndPoint(ip, port), null, null);
                    if (result.AsyncWaitHandle.WaitOne(ConnectTimeoutMs) && socket.Connected)
                    {
                        socket.EndConnect(result);
                        break;
                    }

                    socket.Close();
                    socket = null;
                }

                if (socket == null) throw new SocketException((int)SocketError.TimedOut);

                socket.NoDelay = true;
                socket.Send(Magic);
                socket.ReceiveTimeout = HandshakeTimeoutMs;
                var reply = new byte[Magic.Length];
                if (!ReceiveExact(socket, reply, reply.Length) || !reply.SequenceEqual(Magic))
                    throw new SocketException((int)SocketError.ProtocolNotSupported);
                socket.ReceiveTimeout = 0;

                if (abandoned)
                {
                    socket.Close();
                    return;
                }

                handshaken = socket;
            }
            catch (Exception e)
            {
                try { socket?.Close(); } catch { }
                MpLog.Log($"TCP connection to {address}:{port} failed ({e.Message}), falling back to LiteNet");
                attemptFailed = true;
            }
        }

        private IPAddress[] Resolve()
        {
            if (IPAddress.TryParse(address, out var ip)) return [ip];
            var all = Dns.GetHostAddresses(address);
            // IPv4 first: an IPv6 address that resolves but doesn't route would cost the whole connect timeout
            return all.Where(a => a.AddressFamily == AddressFamily.InterNetwork)
                .Concat(all.Where(a => a.AddressFamily == AddressFamily.InterNetworkV6 && MpUtil.SupportsIPv6()))
                .ToArray();
        }

        public void Tick()
        {
            if (!started && handshaken != null)
            {
                started = true;
                Run(handshaken);
                ChangeState(new ClientJoiningState(this, username));
                MpLog.Log("Net client connected (TCP)");
            }
            else if (!started && attemptFailed)
            {
                started = true;
                if (Multiplayer.session?.client == this)
                {
                    var liteNet = ClientLiteNetConnection.Connect(address, port, username);
                    Multiplayer.session.client = liteNet;
                }
                return;
            }

            Poll();
        }

        protected override void OnDisconnected(DisconnectReason reason, byte[] goodbye)
        {
            // Closed here: the session is already being torn down
            if (reason == DisconnectReason.DisconnectPeerCalled) return;
            if (State == ConnectionStateEnum.Disconnected) return;

            MpDisconnectReason mpReason;
            ByteReader reader;
            if (goodbye is { Length: > 0 })
            {
                reader = new ByteReader(goodbye);
                mpReason = reader.ReadEnum<MpDisconnectReason>();
            }
            else
            {
                mpReason = reason == DisconnectReason.RemoteConnectionClose ? MpDisconnectReason.Generic : MpDisconnectReason.NetFailed;
                reader = new ByteReader(ByteWriter.GetBytes(reason));
            }

            MpLog.Log($"Net client disconnected (TCP) {reason}");
            ConnectionStatusListeners.TryNotifyAll_Disconnected(SessionDisconnectInfo.From(mpReason, reader));
            Multiplayer.StopMultiplayer();
        }

        protected override void OnClose(ServerDisconnectPacket? goodbye)
        {
            abandoned = true;
            if (IsConnected)
                base.OnClose(goodbye);
            else
                try { handshaken?.Close(); } catch { }
        }

        public override string ToString() => $"ClientTcpConnection ({address}:{port})";
    }
}
