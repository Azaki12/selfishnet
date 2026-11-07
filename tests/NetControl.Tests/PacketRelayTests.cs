using System;
using System.Linq;
using NetControl.Throttling;
using Xunit;

namespace NetControl.Tests
{
    public class PacketRelayTests
    {
        private static readonly byte[] LocalMac = { 0xAA, 0xBB, 0xCC, 0x00, 0x00, 0x01 };
        private static readonly byte[] DeviceMac = { 0x11, 0x22, 0x33, 0x44, 0x55, 0x66 };
        private static readonly byte[] RouterMac = { 0x99, 0x88, 0x77, 0x66, 0x55, 0x44 };

        /// <summary>Builds a 60-byte Ethernet II + IPv4 frame with the given L2 MACs and L3 IPs.</summary>
        private static byte[] BuildFrame(byte[] dstMac, byte[] srcMac, byte etherHi, byte etherLo,
            byte[] srcIp, byte[] dstIp)
        {
            var f = new byte[60];
            Array.Copy(dstMac, 0, f, 0, 6);
            Array.Copy(srcMac, 0, f, 6, 6);
            f[12] = etherHi; f[13] = etherLo;
            Array.Copy(srcIp, 0, f, 26, 4);
            Array.Copy(dstIp, 0, f, 30, 4);
            // Mark some payload bytes so we can assert they are preserved.
            f[34] = 0xDE; f[35] = 0xAD; f[36] = 0xBE; f[37] = 0xEF;
            return f;
        }

        private static uint ToUint(byte a, byte b, byte c, byte d) =>
            (uint)((a << 24) | (b << 16) | (c << 8) | d);

        [Fact]
        public void TryParse_Ipv4Frame_ReturnsIpsBigEndian()
        {
            var frame = BuildFrame(LocalMac, DeviceMac, 0x08, 0x00,
                new byte[] { 192, 168, 1, 10 }, new byte[] { 8, 8, 8, 8 });

            bool ok = PacketRelay.TryParse(frame, LocalMac, out uint srcIp, out uint dstIp);

            Assert.True(ok);
            Assert.Equal(ToUint(192, 168, 1, 10), srcIp);
            Assert.Equal(ToUint(8, 8, 8, 8), dstIp);
        }

        [Fact]
        public void TryParse_OwnMacSource_ReturnsFalse()
        {
            var frame = BuildFrame(RouterMac, LocalMac, 0x08, 0x00,
                new byte[] { 192, 168, 1, 10 }, new byte[] { 8, 8, 8, 8 });

            Assert.False(PacketRelay.TryParse(frame, LocalMac, out _, out _));
        }

        [Fact]
        public void TryParse_NonIpv4_ReturnsFalse()
        {
            var frame = BuildFrame(LocalMac, DeviceMac, 0x08, 0x06, // ARP
                new byte[] { 192, 168, 1, 10 }, new byte[] { 8, 8, 8, 8 });

            Assert.False(PacketRelay.TryParse(frame, LocalMac, out _, out _));
        }

        [Fact]
        public void TryParse_RuntFrame_ReturnsFalse()
        {
            var frame = new byte[20];
            Assert.False(PacketRelay.TryParse(frame, LocalMac, out _, out _));
        }

        [Fact]
        public void RewriteForward_SetsMacsPreservesPayload()
        {
            var frame = BuildFrame(LocalMac, DeviceMac, 0x08, 0x00,
                new byte[] { 192, 168, 1, 10 }, new byte[] { 8, 8, 8, 8 });

            var outFrame = PacketRelay.RewriteForward(frame, LocalMac, RouterMac);

            Assert.Equal(RouterMac, outFrame.Take(6).ToArray());       // dst MAC rewritten
            Assert.Equal(LocalMac, outFrame.Skip(6).Take(6).ToArray()); // src MAC = us
            // IP payload (bytes 12..end) unchanged.
            Assert.Equal(frame.Skip(12).ToArray(), outFrame.Skip(12).ToArray());
        }
    }
}
