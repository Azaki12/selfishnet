using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using NetControl;
using NetControl.Throttling;
using Xunit;

namespace NetControl.Tests
{
    public class RelayStateBuilderTests
    {
        private static readonly byte[] LocalMac = { 0xAA, 0xBB, 0xCC, 0x00, 0x00, 0x01 };
        private static readonly byte[] RouterMac = { 0x99, 0x88, 0x77, 0x66, 0x55, 0x44 };

        private static uint ToUint(byte[] ip) =>
            (uint)((ip[0] << 24) | (ip[1] << 16) | (ip[2] << 8) | ip[3]);

        [Fact]
        public void BuildRelayState_IncludesOnlyRedirectedControllableDevices()
        {
            var redirectedMac = new byte[] { 0x11, 0x22, 0x33, 0x44, 0x55, 0x66 };
            var redirected = new PC
            {
                Ip = IPAddress.Parse("192.168.1.23"),
                Mac = new PhysicalAddress(redirectedMac)
            };
            redirected.Redirect = true; // controllable (not local, not gateway)

            var plain = new PC
            {
                Ip = IPAddress.Parse("192.168.1.24"),
                Mac = new PhysicalAddress(new byte[] { 0x77, 0x77, 0x77, 0x77, 0x77, 0x77 })
            };

            var local = new PC { Ip = IPAddress.Parse("192.168.1.10"), IsLocalPc = true };
            var gateway = new PC { Ip = IPAddress.Parse("192.168.1.1"), IsGateway = true };

            var devices = new List<PC> { local, gateway, redirected, plain };

            RelayState state = CArp.BuildRelayState(LocalMac, RouterMac, devices);

            uint redirectedKey = ToUint(new byte[] { 192, 168, 1, 23 });
            Assert.Single(state.ManagedIps);
            Assert.Contains(redirectedKey, state.ManagedIps);
            Assert.True(state.DeviceMacByIp.ContainsKey(redirectedKey));
            Assert.Equal(redirectedMac, state.DeviceMacByIp[redirectedKey]);
            Assert.Equal(LocalMac, state.LocalMac);
            Assert.Equal(RouterMac, state.RouterMac);
        }
    }
}
