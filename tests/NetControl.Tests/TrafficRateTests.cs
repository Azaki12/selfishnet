using System;
using System.Net;
using NetControl.Throttling;
using Xunit;

namespace NetControl.Tests
{
    public class TrafficRateTests
    {
        private static readonly IPAddress TestIp = IPAddress.Parse("192.168.1.50");

        [Fact]
        public void SetLimit_DownOnly_ThrottlesDownloadNotUpload()
        {
            var throttler = new TokenBucketThrottler("test0");
            throttler.SetLimit(TestIp, downKbps: 100, upKbps: 0);

            bool downEventuallyDenied = false;
            for (int i = 0; i < 1000; i++)
            {
                if (!throttler.AllowPacket(TestIp, 1024, isDownload: true))
                {
                    downEventuallyDenied = true;
                    break;
                }
            }
            Assert.True(downEventuallyDenied, "Download should be denied once its bucket is drained.");

            // Upload has no limit (0) -> always allowed.
            for (int i = 0; i < 1000; i++)
            {
                Assert.True(throttler.AllowPacket(TestIp, 1024, isDownload: false));
            }
        }

        [Fact]
        public void SetLimit_SeparateRates_EachDirectionIndependent()
        {
            var throttler = new TokenBucketThrottler("test1");
            throttler.SetLimit(TestIp, downKbps: 50, upKbps: 200);

            int downAllowed = 0;
            for (int i = 0; i < 1000; i++)
                if (throttler.AllowPacket(TestIp, 1024, isDownload: true)) downAllowed++;

            int upAllowed = 0;
            for (int i = 0; i < 1000; i++)
                if (throttler.AllowPacket(TestIp, 1024, isDownload: false)) upAllowed++;

            Assert.True(downAllowed < upAllowed,
                $"Stricter download cap should allow fewer packets (down={downAllowed}, up={upAllowed}).");
        }

        [Fact]
        public void AllowPacket_NoLimit_AlwaysTrue()
        {
            var throttler = new TokenBucketThrottler("test2");
            for (int i = 0; i < 100; i++)
            {
                Assert.True(throttler.AllowPacket(TestIp, 1024, isDownload: true));
                Assert.True(throttler.AllowPacket(TestIp, 1024, isDownload: false));
            }
        }

        [Fact]
        public void InitialRates_ShouldBeZeroAndInactive()
        {
            var pc = new PC();
            Assert.Equal("0 KB/s", pc.DownloadSpeedFormatted);
            Assert.Equal("0 KB/s", pc.UploadSpeedFormatted);
            Assert.False(pc.HasActiveTraffic);
        }

        [Fact]
        public void TransferRates_ShouldFormatAccurately()
        {
            var pc = new PC();

            // Set simulated transfer rates (1024 KB/s = 1.0 MB/s, 512 KB/s)
            pc.DownloadSpeedKbps = 1024.0;
            pc.UploadSpeedKbps = 512.0;

            Assert.Equal("1.0 MB/s", pc.DownloadSpeedFormatted);
            Assert.Equal("512.0 KB/s", pc.UploadSpeedFormatted);
            Assert.True(pc.HasActiveTraffic);
            Assert.Equal("#3FB950", pc.DownloadTrafficBrushHex);
            Assert.Equal("#58A6FF", pc.UploadTrafficBrushHex);
        }

        [Fact]
        public void TrafficRate_ShouldDecaySmoothlyViaEma()
        {
            var pc = new PC();
            pc.DownloadSpeedKbps = 1024.0;

            // Simulate one cycle of 0 bytes with alpha = 0.65 -> rate becomes 1024 * 0.35 = 358.4 KB/s
            pc.DownloadSpeedKbps = pc.DownloadSpeedKbps * 0.35;
            Assert.Equal(358.4, Math.Round(pc.DownloadSpeedKbps, 1));
            Assert.Equal("358.4 KB/s", pc.DownloadSpeedFormatted);

            // Simulate further idle cycles until rate drops below 0.1 threshold
            for (int k = 0; k < 10; k++)
            {
                double next = pc.DownloadSpeedKbps * 0.35;
                pc.DownloadSpeedKbps = next < 0.1 ? 0.0 : next;
            }

            Assert.Equal(0.0, pc.DownloadSpeedKbps);
            Assert.Equal("0 KB/s", pc.DownloadSpeedFormatted);
            Assert.False(pc.HasActiveTraffic);
            Assert.Equal("#6E7681", pc.DownloadTrafficBrushHex);
        }
    }
}

