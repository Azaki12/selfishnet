using System;
using System.IO;
using System.Net.NetworkInformation;
using NetControl;
using Xunit;

namespace NetControl.Tests
{
    public class DeviceSettingsStoreTests
    {
        private static string TempPath() =>
            Path.Combine(Path.GetTempPath(), "nc-tests-" + Guid.NewGuid().ToString("N"), "devices.json");

        [Fact]
        public void SetSaveLoad_RoundTripsPerMac()
        {
            string path = TempPath();
            try
            {
                var store = new DeviceSettingsStore(path);
                store.Set("AABBCCDDEEFF", new DeviceSetting
                {
                    CustomName = "Kids iPad",
                    DownloadLimitKb = 500,
                    UploadLimitKb = 128,
                    Redirect = true,
                    Block = false
                });
                store.Save();

                var reloaded = new DeviceSettingsStore(path);
                Assert.True(reloaded.TryGet("AABBCCDDEEFF", out DeviceSetting s));
                Assert.Equal("Kids iPad", s.CustomName);
                Assert.Equal(500, s.DownloadLimitKb);
                Assert.Equal(128, s.UploadLimitKb);
                Assert.True(s.Redirect);
                Assert.False(s.Block);
            }
            finally
            {
                TryCleanup(path);
            }
        }

        [Fact]
        public void NormalizeMac_ProducesUppercaseHexNoSeparators()
        {
            var mac = new PhysicalAddress(new byte[] { 0x74, 0xD8, 0x3E, 0x6E, 0x1B, 0xC6 });
            Assert.Equal("74D83E6E1BC6", DeviceSettingsStore.NormalizeMac(mac));
            Assert.Null(DeviceSettingsStore.NormalizeMac(null));
        }

        [Fact]
        public void Load_MissingFile_IsEmptyAndDoesNotThrow()
        {
            var store = new DeviceSettingsStore(TempPath()); // file does not exist
            Assert.False(store.TryGet("AABBCCDDEEFF", out _));
        }

        private static void TryCleanup(string path)
        {
            try
            {
                var dir = Path.GetDirectoryName(path);
                if (dir != null && Directory.Exists(dir)) Directory.Delete(dir, true);
            }
            catch { }
        }
    }
}
