using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using NetControl.Throttling;
using Xunit;

namespace NetControl.Tests
{
    public class ForwardingShaperTests
    {
        private static readonly byte[] LocalMac = { 0xAA, 0xBB, 0xCC, 0x00, 0x00, 0x01 };
        private static readonly byte[] DeviceMac = { 0x11, 0x22, 0x33, 0x44, 0x55, 0x66 };
        private static readonly byte[] RouterMac = { 0x99, 0x88, 0x77, 0x66, 0x55, 0x44 };

        private static readonly byte[] DeviceIpBytes = { 192, 168, 1, 50 };
        private static readonly IPAddress DeviceIp = new IPAddress(DeviceIpBytes);
        private static readonly byte[] InternetIpBytes = { 8, 8, 8, 8 };

        private static uint ToUint(byte[] ip) =>
            (uint)((ip[0] << 24) | (ip[1] << 16) | (ip[2] << 8) | ip[3]);

        private static RelayState ManagedState(bool includeDeviceMac = true)
        {
            var state = new RelayState
            {
                LocalMac = LocalMac,
                RouterMac = RouterMac,
                ManagedIps = new HashSet<uint> { ToUint(DeviceIpBytes) },
                DeviceMacByIp = new Dictionary<uint, byte[]>()
            };
            if (includeDeviceMac) state.DeviceMacByIp[ToUint(DeviceIpBytes)] = DeviceMac;
            return state;
        }

        private static byte[] BuildFrame(byte[] dstMac, byte[] srcMac, byte[] srcIp, byte[] dstIp, int length = 1500)
        {
            var f = new byte[length];
            Array.Copy(dstMac, 0, f, 0, 6);
            Array.Copy(srcMac, 0, f, 6, 6);
            f[12] = 0x08; f[13] = 0x00; // IPv4
            Array.Copy(srcIp, 0, f, 26, 4);
            Array.Copy(dstIp, 0, f, 30, 4);
            return f;
        }

        // Internet -> device (download): dst MAC is us (poisoned), src is the router.
        private static byte[] DownloadFrame(int length = 1500) =>
            BuildFrame(LocalMac, RouterMac, InternetIpBytes, DeviceIpBytes, length);

        // Device -> internet (upload): dst MAC is us (poisoned), src is the device.
        private static byte[] UploadFrame(int length = 1500) =>
            BuildFrame(LocalMac, DeviceMac, DeviceIpBytes, InternetIpBytes, length);

        [Fact]
        public void TryProcess_DownloadUnderCap_ForwardsToDeviceMac()
        {
            var throttler = new TokenBucketThrottler("t");
            throttler.SetLimit(DeviceIp, downKbps: 100000, upKbps: 0);
            var shaper = new ForwardingShaper(null, throttler);

            bool ok = shaper.TryProcess(DownloadFrame(), ManagedState(), out byte[] outFrame);

            Assert.True(ok);
            Assert.Equal(DeviceMac, outFrame.Take(6).ToArray());
            Assert.Equal(LocalMac, outFrame.Skip(6).Take(6).ToArray());
        }

        [Fact]
        public void TryProcess_UploadFrame_ForwardsToRouterMac()
        {
            var shaper = new ForwardingShaper(null, new TokenBucketThrottler("t"));

            bool ok = shaper.TryProcess(UploadFrame(), ManagedState(), out byte[] outFrame);

            Assert.True(ok);
            Assert.Equal(RouterMac, outFrame.Take(6).ToArray());
            Assert.Equal(LocalMac, outFrame.Skip(6).Take(6).ToArray());
        }

        [Fact]
        public void TryProcess_NoCap_StillForwards()
        {
            // Managed (redirected) device with NO limit set must still be forwarded, not blocked.
            var shaper = new ForwardingShaper(null, new TokenBucketThrottler("t"));

            bool ok = shaper.TryProcess(DownloadFrame(), ManagedState(), out byte[] outFrame);

            Assert.True(ok);
            Assert.NotNull(outFrame);
        }

        [Fact]
        public void TryProcess_OverCap_Drops()
        {
            var throttler = new TokenBucketThrottler("t");
            throttler.SetLimit(DeviceIp, downKbps: 1, upKbps: 0); // ~1 KB/s, tiny burst
            var shaper = new ForwardingShaper(null, throttler);
            var state = ManagedState();

            bool eventuallyDropped = false;
            for (int i = 0; i < 100; i++)
            {
                if (!shaper.TryProcess(DownloadFrame(), state, out _))
                {
                    eventuallyDropped = true;
                    break;
                }
            }
            Assert.True(eventuallyDropped, "Frames should be dropped once the tiny cap is exceeded.");
        }

        [Fact]
        public void TryProcess_UnknownNextHopMac_DoesNotForward()
        {
            var shaper = new ForwardingShaper(null, new TokenBucketThrottler("t"));
            var state = ManagedState(includeDeviceMac: false); // download target MAC unknown

            bool ok = shaper.TryProcess(DownloadFrame(), state, out byte[] outFrame);

            Assert.False(ok);
            Assert.Null(outFrame);
        }

        [Fact]
        public void TryProcess_UnmanagedIp_Ignored()
        {
            var shaper = new ForwardingShaper(null, new TokenBucketThrottler("t"));
            // Frame between two addresses, neither of which is managed.
            var frame = BuildFrame(LocalMac, RouterMac, InternetIpBytes, new byte[] { 1, 1, 1, 1 });

            Assert.False(shaper.TryProcess(frame, ManagedState(), out _));
        }
    }
}
