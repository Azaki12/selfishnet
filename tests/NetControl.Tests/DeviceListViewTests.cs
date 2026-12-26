using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using NetControl;
using Xunit;

namespace NetControl.Tests
{
    public class DeviceListViewTests
    {
        private static PC Device(string name, string ip, string mac) => new PC
        {
            CustomName = name,
            Ip = ip == null ? null : IPAddress.Parse(ip),
            Mac = mac == null ? null : PhysicalAddress.Parse(mac)
        };

        private readonly PC _tv = Device("TV", "192.168.1.20", "74D83E6E1BC6");
        private readonly PC _phone = Device("phone", "192.168.1.3", "AABBCCDDEEFF");
        private readonly PC _laptop = Device("Laptop", "192.168.1.100", "001122334455");

        private string[] Sorted(DeviceSortKey key, bool descending) =>
            DeviceListView.Arrange(new[] { _tv, _phone, _laptop }, "", key, descending).Select(p => p.CustomName).ToArray();

        [Theory]
        [InlineData("74:D8")]
        [InlineData("74-d8-3e")]
        [InlineData("74d83e6e1bc6")]
        [InlineData("74d8.3e6e")]
        [InlineData("1BC6")]
        [InlineData("  d8:3E ")]
        public void Filter_MatchesPartOfMac_InAnyNotation(string query)
        {
            Assert.Equal(new[] { _tv }, DeviceListView.Arrange(new[] { _tv, _phone, _laptop }, query, DeviceSortKey.None, false));
        }

        [Theory]
        [InlineData("LAPT", "Laptop")]
        [InlineData("1.100", "Laptop")]
        [InlineData("192.168.1.3", "phone")]
        public void Filter_MatchesNameAndIp(string query, string expected)
        {
            PC only = Assert.Single(DeviceListView.Arrange(new[] { _tv, _phone, _laptop }, query, DeviceSortKey.None, false));
            Assert.Equal(expected, only.CustomName);
        }

        [Fact]
        public void Filter_DottedNumbers_AreAnIp_NotAMac()
        {
            // "11.22" without its dot appears inside the laptop's MAC, but it reads as an address.
            Assert.Empty(DeviceListView.Arrange(new[] { _laptop }, "11.22", DeviceSortKey.None, false));
        }

        [Fact]
        public void Filter_Empty_ShowsAll_AndNoMatch_ShowsNone()
        {
            Assert.Equal(3, DeviceListView.Arrange(new[] { _tv, _phone, _laptop }, "   ", DeviceSortKey.None, false).Count);
            Assert.Empty(DeviceListView.Arrange(new[] { _tv, _phone, _laptop }, "zzz", DeviceSortKey.None, false));
        }

        [Fact]
        public void Sort_ByEveryColumn()
        {
            _tv.DownloadSpeedKbps = 5; _phone.DownloadSpeedKbps = 50; _laptop.DownloadSpeedKbps = 1;
            _tv.UploadSpeedKbps = 9; _phone.UploadSpeedKbps = 2; _laptop.UploadSpeedKbps = 4;
            _tv.TotalBytes = 100; _phone.TotalBytes = 300; _laptop.TotalBytes = 200;
            _tv.Redirect = true; _laptop.Block = true;

            Assert.Equal(new[] { "TV", "phone", "Laptop" }, Sorted(DeviceSortKey.None, false));
            Assert.Equal(new[] { "Laptop", "phone", "TV" }, Sorted(DeviceSortKey.Name, false));
            Assert.Equal(new[] { "TV", "phone", "Laptop" }, Sorted(DeviceSortKey.Name, true));
            Assert.Equal(new[] { "phone", "TV", "Laptop" }, Sorted(DeviceSortKey.Ip, false));
            Assert.Equal(new[] { "Laptop", "TV", "phone" }, Sorted(DeviceSortKey.Mac, false));
            Assert.Equal(new[] { "phone", "TV", "Laptop" }, Sorted(DeviceSortKey.Download, true));
            Assert.Equal(new[] { "TV", "Laptop", "phone" }, Sorted(DeviceSortKey.Upload, true));
            Assert.Equal(new[] { "phone", "Laptop", "TV" }, Sorted(DeviceSortKey.DataUsed, true));
            Assert.Equal(new[] { "TV", "phone", "Laptop" }, Sorted(DeviceSortKey.Limit, true));
            Assert.Equal(new[] { "Laptop", "phone", "TV" }, Sorted(DeviceSortKey.Block, true));
        }

        [Fact]
        public void Sort_UnknownAddresses_StayLast_InBothDirections()
        {
            PC unknown = Device("unknown", null, null);
            var all = new[] { unknown, _tv, _phone };
            Assert.Same(unknown, DeviceListView.Arrange(all, "", DeviceSortKey.Ip, false).Last());
            Assert.Same(unknown, DeviceListView.Arrange(all, "", DeviceSortKey.Ip, true).Last());
            Assert.Same(unknown, DeviceListView.Arrange(all, "", DeviceSortKey.Mac, false).Last());
            Assert.Same(unknown, DeviceListView.Arrange(all, "", DeviceSortKey.Mac, true).Last());
        }

        [Fact]
        public void Sync_ReachesTheWantedOrder_WithoutTouchingRowsThatStay()
        {
            var shown = new ObservableCollection<string> { "a", "b", "c", "d" };
            int changes = 0;
            shown.CollectionChanged += (s, e) => changes++;

            DeviceListView.Sync(shown, new[] { "a", "b", "c", "d" }, holdOrder: false);
            Assert.Equal(0, changes);

            DeviceListView.Sync(shown, new[] { "d", "a", "x", "c" }, holdOrder: false);
            Assert.Equal(new[] { "d", "a", "x", "c" }, shown);
        }

        [Fact]
        public void Sync_HoldingOrder_OnlyRemovesAndAppends()
        {
            var shown = new ObservableCollection<string> { "a", "b", "c" };
            DeviceListView.Sync(shown, new[] { "new", "c", "a" }, holdOrder: true);
            Assert.Equal(new[] { "a", "c", "new" }, shown);
        }

        [Fact]
        public void AppSettings_RememberMonitorAll_Encrypted()
        {
            string dir = Path.Combine(Path.GetTempPath(), "nc-tests-" + Guid.NewGuid().ToString("N"));
            try
            {
                Assert.False(new AppSettingsStore(new PrivateStore(dir, "test")).MonitorAllDevices);
                new AppSettingsStore(new PrivateStore(dir, "test")).MonitorAllDevices = true;
                Assert.True(new AppSettingsStore(new PrivateStore(dir, "test")).MonitorAllDevices);

                string raw = Encoding.UTF8.GetString(Directory.GetFiles(dir).SelectMany(File.ReadAllBytes).ToArray());
                Assert.DoesNotContain("MonitorAll", raw);
            }
            finally { Directory.Delete(dir, true); }
        }
    }
}
