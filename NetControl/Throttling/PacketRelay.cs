using System;

namespace NetControl.Throttling
{
    /// <summary>
    /// Pure, side-effect-free helpers for the userland forwarding path: parsing a raw
    /// Ethernet/IPv4 frame and rewriting its layer-2 addresses for re-injection.
    /// All offsets match the Ethernet II + IPv4 layout used elsewhere in the engine
    /// (dst MAC 0-5, src MAC 6-11, EtherType 12-13, IPv4 src 26-29, IPv4 dst 30-33).
    /// </summary>
    public static class PacketRelay
    {
        // Minimum length to safely read through the IPv4 destination address field.
        private const int MinIpv4FrameLength = 34;

        /// <summary>
        /// Attempts to read the source and destination IPv4 addresses (as big-endian
        /// uints) from a captured frame. Returns false — meaning "ignore this frame" —
        /// when the frame is too short, is not IPv4 (EtherType != 0x0800), or originates
        /// from <paramref name="localMac"/> (our own re-injected frame; loop guard).
        /// </summary>
        public static bool TryParse(byte[] frame, byte[] localMac, out uint srcIp, out uint dstIp)
        {
            srcIp = 0;
            dstIp = 0;

            if (frame == null || frame.Length < MinIpv4FrameLength) return false;

            // EtherType must be IPv4 (0x0800).
            if (frame[12] != 0x08 || frame[13] != 0x00) return false;

            // Loop guard: never re-forward a frame we ourselves sent.
            if (localMac != null && localMac.Length == 6 && MacEquals(frame, 6, localMac)) return false;

            srcIp = (uint)((frame[26] << 24) | (frame[27] << 16) | (frame[28] << 8) | frame[29]);
            dstIp = (uint)((frame[30] << 24) | (frame[31] << 16) | (frame[32] << 8) | frame[33]);
            return true;
        }

        /// <summary>
        /// Returns a copy of the frame with the destination MAC set to
        /// <paramref name="nextHopMac"/> and the source MAC set to <paramref name="localMac"/>.
        /// The IP payload (bytes 12 onward) is left byte-for-byte unchanged, so IP/TCP/UDP
        /// checksums remain valid.
        /// </summary>
        public static byte[] RewriteForward(byte[] frame, byte[] localMac, byte[] nextHopMac)
        {
            var copy = (byte[])frame.Clone();
            Array.Copy(nextHopMac, 0, copy, 0, 6);
            Array.Copy(localMac, 0, copy, 6, 6);
            return copy;
        }

        private static bool MacEquals(byte[] frame, int offset, byte[] mac)
        {
            for (int i = 0; i < 6; i++)
            {
                if (frame[offset + i] != mac[i]) return false;
            }
            return true;
        }
    }
}
