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

        [Fact]
        public void SavedFile_IsEncrypted_NoPlaintextOnDisk()
        {
            string path = TempPath();
            try
            {
                var store = new DeviceSettingsStore(path);
                store.Set("AABBCCDDEEFF", new DeviceSetting { CustomName = "TopSecretDeviceName" });
                store.Save();

                // The on-disk bytes must not reveal the custom name or JSON field names.
                byte[] raw = File.ReadAllBytes(path);
                string asText = Encoding.UTF8.GetString(raw);
                Assert.DoesNotContain("TopSecretDeviceName", asText);
                Assert.DoesNotContain("CustomName", asText);

                // ...yet it still round-trips through a fresh store instance.
                var reloaded = new DeviceSettingsStore(path);
                Assert.True(reloaded.TryGet("AABBCCDDEEFF", out DeviceSetting s));
                Assert.Equal("TopSecretDeviceName", s.CustomName);
            }
            finally { TryCleanup(path); }
        }

        [Fact]
        public void LegacyPlaintextFile_IsLoadedThenReEncryptedOnDisk()
        {
            string path = TempPath();
            try
            {
                var dir = Path.GetDirectoryName(path);
                Directory.CreateDirectory(dir);
                // Simulate the old plaintext JSON format (no encryption header).
                File.WriteAllText(path,
                    "{\"AABBCCDDEEFF\":{\"CustomName\":\"LegacyBox\",\"DownloadLimitKb\":10," +
                    "\"UploadLimitKb\":0,\"Redirect\":true,\"Block\":false,\"TotalBytes\":0,\"DataCapGb\":0}}");

                // Constructing the store must read the legacy data and migrate it.
                var store = new DeviceSettingsStore(path);
                Assert.True(store.TryGet("AABBCCDDEEFF", out DeviceSetting s));
                Assert.Equal("LegacyBox", s.CustomName);
                Assert.Equal(10, s.DownloadLimitKb);
                Assert.True(s.Redirect);

                // After load the plaintext must be gone from disk.
                string onDisk = Encoding.UTF8.GetString(File.ReadAllBytes(path));
                Assert.DoesNotContain("LegacyBox", onDisk);
            }
            finally { TryCleanup(path); }
        }

        [Fact]
        public void CorruptEncryptedFile_LoadsEmpty_DoesNotThrow()
        {
            string path = TempPath();
            try
            {
                var dir = Path.GetDirectoryName(path);
                Directory.CreateDirectory(dir);
                // Valid "NCS1" magic header followed by garbage that cannot be decrypted.
                File.WriteAllBytes(path, new byte[] { 0x4E, 0x43, 0x53, 0x31, 1, 2, 3, 4, 5, 6, 7, 8, 9 });

                var store = new DeviceSettingsStore(path);
                Assert.False(store.TryGet("AABBCCDDEEFF", out _));
            }
            finally { TryCleanup(path); }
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
