using System.Net;
using System.Net.NetworkInformation;
using NetControl;
using Xunit;

namespace NetControl.Tests
{
    public class PcDataUsageTests
    {
        private static PC Controllable() => new PC
        {
            Ip = IPAddress.Parse("192.168.1.42"),
            Mac = new PhysicalAddress(new byte[] { 1, 2, 3, 4, 5, 6 })
        };

        [Fact]
        public void RegisterTrafficBytes_AccumulatesTotal()
        {
            var pc = Controllable();
            pc.RegisterTrafficBytes(1000);
            pc.RegisterTrafficBytes(2048);
            Assert.Equal(3048, pc.TotalBytes);
        }

        [Fact]
        public void RegisterTrafficBytes_ReachingCap_AutoBlocksControllableDevice()
        {
            var pc = Controllable();
            pc.DataCapGb = 0.001; // ~1.07 MB budget
            Assert.False(pc.Block);

            pc.RegisterTrafficBytes(2_000_000); // exceed the budget

            Assert.True(pc.IsOverDataCap);
            Assert.True(pc.Block);
        }

        [Fact]
        public void RegisterTrafficBytes_OverCap_DoesNotBlockUncontrollableDevice()
        {
            var pc = new PC
            {
                Ip = IPAddress.Parse("192.168.1.1"),
                Mac = new PhysicalAddress(new byte[] { 9, 9, 9, 9, 9, 9 }),
                IsGateway = true // not controllable
            };
            pc.DataCapGb = 0.001;

            pc.RegisterTrafficBytes(2_000_000);

            Assert.True(pc.IsOverDataCap);
            Assert.False(pc.Block);
        }

        [Fact]
        public void ResetDataUsage_ZeroesTotal()
        {
            var pc = Controllable();
            pc.RegisterTrafficBytes(5000);
            pc.ResetDataUsage();
            Assert.Equal(0, pc.TotalBytes);
        }
    }
}
