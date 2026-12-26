using System;
using System.IO;
using System.Net.NetworkInformation;
using System.Text;
using NetControl;
using Xunit;

namespace NetControl.Tests
{
    public class DeviceSettingsStoreTests
    {
        private static string TempPath() =>
            Path.Combine(Path.GetTempPath(), "nc-tests-" + Guid.NewGuid().ToString("N"));

        private static DeviceSettingsStore Open(string dir) => new(new PrivateStore(dir, "test"));

        [Fact]
        public void SetSaveLoad_RoundTripsPerMac()
        {
            string path = TempPath();
            try
            {
                var store = Open(path);
                store.Set("AABBCCDDEEFF", new DeviceSetting
                {
                    CustomName = "Kids iPad",
                    DownloadLimitKb = 500,
                    UploadLimitKb = 128,
                    Redirect = true,
                    Block = false
                });
                store.Save();

                var reloaded = Open(path);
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
            var store = Open(TempPath()); // file does not exist
            Assert.False(store.TryGet("AABBCCDDEEFF", out _));
        }

        [Fact]
        public void SavedFile_IsEncrypted_NoPlaintextOnDisk()
        {
            string path = TempPath();
            try
            {
                var store = Open(path);
                store.Set("AABBCCDDEEFF", new DeviceSetting { CustomName = "TopSecretDeviceName" });
                store.Save();

                // The on-disk bytes must not reveal the custom name or JSON field names.
                byte[] raw = Directory.GetFiles(path).SelectMany(File.ReadAllBytes).ToArray();
                string asText = Encoding.UTF8.GetString(raw);
                Assert.DoesNotContain("TopSecretDeviceName", asText);
                Assert.DoesNotContain("CustomName", asText);

                // ...yet it still round-trips through a fresh store instance.
                var reloaded = Open(path);
                Assert.True(reloaded.TryGet("AABBCCDDEEFF", out DeviceSetting s));
                Assert.Equal("TopSecretDeviceName", s.CustomName);
            }
            finally { TryCleanup(path); }
        }

        private static void TryCleanup(string path)
        {
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, true);
            }
            catch { }
        }
    }
}
