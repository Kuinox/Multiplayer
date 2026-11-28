using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using LiteNetLib;
using Multiplayer.Common.Networking.Packet;

namespace Multiplayer.Common;

// The Multiplayer TCP transport. TCP's kernel congestion control and retransmission use the whole link, where
// LiteNetLib caps the data in flight to a 64-packet window per round trip, and a connection rides out a stalling
// Wi-Fi link instead of dropping after a few seconds.
//
// Each frame is [int32 payload length][byte type][payload]. A connection starts with the client sending Magic and
// the server answering Magic. Each side pings every PingIntervalMs and drops the connection after TimeoutMs
// without receiving anything.
//
// Socket IO runs on two background threads per connection, so pings, pongs and timeouts don't depend on the game
// or server thread. Received packets and the disconnect wait in a queue until Poll() hands them to ConnectionBase
// on the owning thread, like LiteNetLib's PollEvents.
public abstract class TcpConnection : ConnectionBase
{
    public static readonly byte[] Magic = System.Text.Encoding.ASCII.GetBytes("RWMPTCP1");

    public const int TimeoutMs = 30_000;
    public const int HandshakeTimeoutMs = 5_000;
    private const int PingIntervalMs = 1_000;
    private const int MaxFramePayload = 1 << 20;
    // Unreliable packets (keep alives) aren't queued behind this many bytes: they'd be stale
    private const int UnreliableDropQueueBytes = 256 * 1024;

    private enum FrameType : byte
    {
        Reliable = 0,
        Unreliable = 1,
        Ping = 2,
        Pong = 3,
        Disconnect = 4,
    }

    // Big fragments: TCP splits them as it sees fit, and fewer frames cost less. Still small enough for steady
    // download progress.
    protected override int FragmentSize => 16 * 1024;
    protected override int FragmentReceiveLimit => 64 * 1024;

    private Socket? socket;
    private readonly object sendLock = new();
    private readonly Queue<byte[]> sendQueue = new();
    private int queuedBytes;
    private bool closing;
    private bool sendThreadDone;

    private readonly ConcurrentQueue<Event> events = new();
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private long lastReceiveMs;
    private int failed; // 0/1, the first failure wins

    public long BytesSent, BytesReceived;
    public bool IsConnected { get; private set; }

    private readonly struct Event(byte[]? data, bool reliable, bool disconnect, DisconnectReason reason, byte[]? goodbye)
    {
        public readonly byte[]? data = data;
        public readonly bool reliable = reliable;
        public readonly bool disconnect = disconnect;
        public readonly DisconnectReason reason = reason;
        public readonly byte[]? goodbye = goodbye; // the peer's goodbye packet, null if none
    }

    /// Starts the IO threads on a socket that completed the handshake.
    protected void Run(Socket connected)
    {
        socket = connected;
        socket.NoDelay = true;
        TryUseBbr(socket);
        lastReceiveMs = clock.ElapsedMilliseconds;
        IsConnected = true;

        new Thread(ReceiveLoop) { IsBackground = true, Name = "MP TCP receive" }.Start();
        new Thread(SendLoop) { IsBackground = true, Name = "MP TCP send" }.Start();
    }

    /// Runs the queued events on the calling thread: packets and the disconnect (OnDisconnected).
    public void Poll()
    {
        while (events.TryDequeue(out var ev))
        {
            if (ev.disconnect)
            {
                OnDisconnected(ev.reason, ev.goodbye);
                continue;
            }

            if (State == ConnectionStateEnum.Disconnected) continue;
            HandleReceiveRaw(new ByteReader(ev.data!), ev.reliable);
        }
    }

    /// The connection ended: lost, timed out, closed by the peer (goodbye is its packet, if it sent one) or
    /// closed here (reason DisconnectPeerCalled).
    protected abstract void OnDisconnected(DisconnectReason reason, byte[]? goodbye);

    protected override void SendRaw(byte[] raw, bool reliable)
    {
        Enqueue(reliable ? FrameType.Reliable : FrameType.Unreliable, raw);
    }

    protected override void OnClose(ServerDisconnectPacket? goodbye)
    {
        Enqueue(FrameType.Disconnect, goodbye?.Serialize().data ?? []);
        lock (sendLock)
        {
            closing = true;
            Monitor.PulseAll(sendLock);
        }

        Fail(DisconnectReason.DisconnectPeerCalled, null, closeSocket: false);
    }

    private void Enqueue(FrameType type, byte[] payload)
    {
        var frame = new byte[5 + payload.Length];
        WriteInt(frame, 0, payload.Length);
        frame[4] = (byte)type;
        Buffer.BlockCopy(payload, 0, frame, 5, payload.Length);

        lock (sendLock)
        {
            if (closing || sendThreadDone) return;
            if (type == FrameType.Unreliable && queuedBytes > UnreliableDropQueueBytes) return;

            sendQueue.Enqueue(frame);
            queuedBytes += frame.Length;
            Monitor.PulseAll(sendLock);
        }
    }

    private void SendLoop()
    {
        var batch = new List<byte[]>();
        long lastPingMs = 0;

        try
        {
            while (true)
            {
                bool closeAfter;
                lock (sendLock)
                {
                    if (sendQueue.Count == 0 && !closing)
                        Monitor.Wait(sendLock, PingIntervalMs / 4);

                    while (sendQueue.Count > 0)
                    {
                        var f = sendQueue.Dequeue();
                        queuedBytes -= f.Length;
                        batch.Add(f);
                    }

                    closeAfter = closing;
                }

                var now = clock.ElapsedMilliseconds;
                if (now - Interlocked.Read(ref lastReceiveMs) > TimeoutMs)
                {
                    Fail(DisconnectReason.Timeout, null, closeSocket: true);
                    return;
                }

                if (!closeAfter && now - lastPingMs >= PingIntervalMs)
                {
                    lastPingMs = now;
                    var ping = new byte[5 + 8];
                    WriteInt(ping, 0, 8);
                    ping[4] = (byte)FrameType.Ping;
                    BitConverter.GetBytes(now).CopyTo(ping, 5);
                    batch.Add(ping);
                }

                foreach (var f in batch)
                {
                    SendAll(f);
                    Interlocked.Add(ref BytesSent, f.Length);
                }
                batch.Clear();

                if (closeAfter)
                {
                    // Let the goodbye reach the peer before closing
                    try { socket!.Shutdown(SocketShutdown.Send); } catch { }
                    Thread.Sleep(200);
                    CloseSocket();
                    return;
                }

                if (Volatile.Read(ref failed) != 0) return;
            }
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException or IOException)
        {
            Fail(DisconnectReason.ConnectionFailed, null, closeSocket: true);
        }
        finally
        {
            lock (sendLock)
            {
                sendThreadDone = true;
                sendQueue.Clear();
                queuedBytes = 0;
            }
        }
    }

    private void SendAll(byte[] data)
    {
        int sent = 0;
        while (sent < data.Length)
        {
            int n = socket!.Send(data, sent, data.Length - sent, SocketFlags.None);
            if (n <= 0) throw new IOException("Socket send returned 0");
            sent += n;
        }
    }

    private void ReceiveLoop()
    {
        var header = new byte[5];
        try
        {
            while (true)
            {
                if (!ReceiveExact(socket!, header, 5))
                {
                    // The peer closed the connection without a goodbye
                    Fail(DisconnectReason.RemoteConnectionClose, null, closeSocket: true);
                    return;
                }

                int len = ReadInt(header, 0);
                var type = (FrameType)header[4];
                if (len < 0 || len > MaxFramePayload)
                    throw new IOException($"Bad frame length {len}");

                var payload = new byte[len];
                if (len > 0 && !ReceiveExact(socket!, payload, len))
                {
                    Fail(DisconnectReason.RemoteConnectionClose, null, closeSocket: true);
                    return;
                }

                Interlocked.Exchange(ref lastReceiveMs, clock.ElapsedMilliseconds);
                Interlocked.Add(ref BytesReceived, 5 + len);

                switch (type)
                {
                    case FrameType.Reliable:
                    case FrameType.Unreliable:
                        events.Enqueue(new Event(payload, type == FrameType.Reliable, false, default, null));
                        break;
                    case FrameType.Ping:
                        Enqueue(FrameType.Pong, payload);
                        break;
                    case FrameType.Pong when len == 8:
                        var rtt = clock.ElapsedMilliseconds - BitConverter.ToInt64(payload, 0);
                        Latency = (int)Math.Max(0, rtt / 2);
                        break;
                    case FrameType.Disconnect:
                        Fail(DisconnectReason.RemoteConnectionClose, payload, closeSocket: true);
                        return;
                }
            }
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException or IOException)
        {
            Fail(DisconnectReason.ConnectionFailed, null, closeSocket: true);
        }
    }

    private void Fail(DisconnectReason reason, byte[]? goodbye, bool closeSocket)
    {
        if (Interlocked.Exchange(ref failed, 1) != 0) return;

        IsConnected = false;
        events.Enqueue(new Event(null, false, true, reason, goodbye));

        if (closeSocket)
        {
            lock (sendLock)
            {
                closing = true;
                Monitor.PulseAll(sendLock);
            }
            CloseSocket();
        }
    }

    private void CloseSocket()
    {
        try { socket?.Close(); } catch { }
    }

    // Linux's default congestion control (CUBIC) reads every lost packet as congestion and halves its rate: on a
    // Wi-Fi link with 1% loss it falls behind LiteNetLib. BBR paces from the measured bandwidth instead: a 10 MB
    // world over 80ms RTT and 1% loss took 1.8s with it, 20-30s with CUBIC, 27s over LiteNetLib. It only changes
    // how this end sends, so both ends ask for it. Best effort: without the tcp_bbr module the default stays.
    private const int IPPROTO_TCP = 6, TCP_CONGESTION = 13;
    private static bool bbrUnavailable;

    [System.Runtime.InteropServices.DllImport("libc.so.6", SetLastError = true)]
    private static extern int setsockopt(int fd, int level, int optname, byte[] optval, int optlen);

    public static void TryUseBbr(Socket s)
    {
        if (bbrUnavailable || !System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(
                System.Runtime.InteropServices.OSPlatform.Linux))
            return;

        var name = System.Text.Encoding.ASCII.GetBytes("bbr");
        try
        {
            // Socket.Handle is the file descriptor on Linux, under Mono (the game) and .NET (the standalone server)
            if (setsockopt((int)s.Handle, IPPROTO_TCP, TCP_CONGESTION, name, name.Length) != 0)
                bbrUnavailable = true;
        }
        catch (Exception)
        {
            bbrUnavailable = true;
        }
    }

    public static bool ReceiveExact(Socket s, byte[] buf, int count)
    {
        int read = 0;
        while (read < count)
        {
            int n = s.Receive(buf, read, count - read, SocketFlags.None);
            if (n <= 0) return false;
            read += n;
        }
        return true;
    }

    private static void WriteInt(byte[] buf, int offset, int value)
    {
        buf[offset] = (byte)value;
        buf[offset + 1] = (byte)(value >> 8);
        buf[offset + 2] = (byte)(value >> 16);
        buf[offset + 3] = (byte)(value >> 24);
    }

    private static int ReadInt(byte[] buf, int offset) =>
        buf[offset] | buf[offset + 1] << 8 | buf[offset + 2] << 16 | buf[offset + 3] << 24;

    public string StatsString()
    {
        return $"TCP  Sent: {Interlocked.Read(ref BytesSent)}B  Recv: {Interlocked.Read(ref BytesReceived)}B  RTT: {Latency * 2}ms";
    }
}
