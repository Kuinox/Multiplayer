using LiteNetLib;
using Multiplayer.Common.Networking.Packet;

namespace Multiplayer.Common
{
    public class LiteNetConnection(NetPeer peer) : ConnectionBase
    {
        public readonly NetPeer peer = peer;

        // Fit each fragment in one LiteNetLib packet. A bigger one gets split by LiteNetLib again, which halves how
        // much data fits in its 64-packet reliable window (the cap on bytes in flight per round trip).
        protected override int FragmentSize => peer.GetMaxSinglePacketSize(DeliveryMethod.ReliableOrdered);

        /// Settings shared by every NetManager carrying game traffic.
        public static void Configure(NetManager manager)
        {
            // LiteNetLib's default of 5s drops players on flaky Wi-Fi after a short stall.
            manager.DisconnectTimeout = 30_000;
            // Start at a 1024 byte MTU and grow it up to 1432 when the path allows it.
            manager.MtuDiscovery = true;
        }

        protected override void SendRaw(byte[] raw, bool reliable)
        {
            if (peer.ConnectionState == ConnectionState.Connected)
                peer.Send(raw, reliable ? DeliveryMethod.ReliableOrdered : DeliveryMethod.Unreliable);
            else
                ServerLog.Error($"SendRaw() called with invalid connection state ({peer}): {peer.ConnectionState}");
        }

        protected override void OnClose(ServerDisconnectPacket? goodbye)
        {
            if (goodbye.HasValue)
                peer.Disconnect(goodbye.Value.Serialize().data);
            else
                peer.Disconnect();
        }

        public override void OnKeepAliveArrived(bool idMatched)
        {
            // Latency already handled by LiteNetLib. This can be as low as 0ms because LNL spawns its own thread for
            // receiving packets and immediately processes its own internal keep alive packet (called Ping-Pong).
            // This is handled only on the server-side in MpServerNetListener
        }

        public override string ToString()
        {
            return $"NetConnection ({peer}) ({username})";
        }
    }
}
