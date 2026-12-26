using System.Security.Cryptography;
using System.Text;
using NetControl.Usage;
using Xunit;

namespace NetControl.Tests
{
    public class PrivateStoreTests : IDisposable
    {
        private readonly string _dir = Directory.CreateTempSubdirectory("nc-tests-").FullName;
        private string New => Path.Combine(_dir, "new");
        private string Old => Path.Combine(_dir, "NetControl");

        public void Dispose() => Directory.Delete(_dir, true);

        private PrivateStore Store(string identity = "pc-1|user-1") => new(New, identity);

        private void SaveOneOfEverything()
        {
            PrivateStore store = Store();
            var devices = new DeviceSettingsStore(store);
            devices.Set("AABBCCDDEEFF", new DeviceSetting { CustomName = "Kids iPad", DownloadLimitKb = 500 });
            devices.Save();
            new AppSettingsStore(store).MonitorAllDevices = true;
            var usage = new UsageHistoryStore(store);
            usage.Record("AABBCCDDEEFF", "Kids iPad", 100, 5, new DateTime(2026, 12, 24, 9, 0, 0));
            usage.Flush();
        }

        // ── Names ──

        [Fact]
        public void Names_LookLikeAnyOtherGuid_AndGiveNothingAway()
        {
            SaveOneOfEverything();
            string[] names = Directory.GetFileSystemEntries(New, "*", SearchOption.AllDirectories).Select(Path.GetFileName).ToArray();

            Assert.Equal(4, names.Length); // devices, options, one day, key
            Assert.All(names, n => Assert.Matches(@"^\{[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}\}$", n));
        }

        [Fact]
        public void Names_AreStable_ButDifferPerDeviceUserAndPurpose()
        {
            string name = PrivateStore.NameFor("pc-1|user-1", "devices");
            Assert.Equal(name, PrivateStore.NameFor("pc-1|user-1", "devices"));
            Assert.NotEqual(name, PrivateStore.NameFor("pc-2|user-1", "devices"));
            Assert.NotEqual(name, PrivateStore.NameFor("pc-1|user-2", "devices"));
            Assert.NotEqual(name, PrivateStore.NameFor("pc-1|user-1", "options"));
        }

        [Fact]
        public void DefaultFolder_IsAnonymous_AndTheSameEachTime()
        {
            string folder = PrivateStore.DefaultFolder();
            Assert.Equal(folder, PrivateStore.DefaultFolder());
            Assert.Matches(@"^\{[0-9a-f-]{36}\}$", Path.GetFileName(folder));
            Assert.True(Path.IsPathRooted(folder));
        }

        // ── Contents ──

        [Fact]
        public void Files_HaveNoReadableHeader_AndNoTellingText()
        {
            SaveOneOfEverything();
            var starts = new List<string>();
            foreach (string file in Directory.GetFiles(New))
            {
                byte[] raw = File.ReadAllBytes(file);
                starts.Add(Convert.ToHexString(raw, 0, 4));
                // Windows keeps a sealed key's description as UTF-16, so look for both encodings.
                foreach (string text in new[] { Encoding.Latin1.GetString(raw), Encoding.Unicode.GetString(raw), Encoding.Unicode.GetString(raw, 1, raw.Length - 1) })
                    Assert.DoesNotContain(new[] { "netcontrol", "ncs1", "kids", "customname", "aabbccddeeff", "monitor" }, t => text.Contains(t, StringComparison.OrdinalIgnoreCase));
            }
            Assert.Equal(starts.Count, starts.Distinct().Count()); // nothing in common to search for
        }

        [Fact]
        public void Text_RoundTrips_AndMissingIsNull()
        {
            Store().Write("devices", "{\"a\":\"ü\"}");
            Assert.Equal("{\"a\":\"ü\"}", Store().Read("devices"));
            Assert.Null(Store().Read("options"));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(5)]
        [InlineData(500)]
        public void DamagedOrForeignFile_ReadsAsNothing(int length)
        {
            Store().Write("devices", "{}");
            File.WriteAllBytes(Path.Combine(New, PrivateStore.NameFor("pc-1|user-1", "devices")), RandomNumberGenerator.GetBytes(length));
            Assert.Null(Store().Read("devices"));
        }

        [Fact]
        public void PlaintextDroppedInPlace_IsNeverTrusted()
        {
            Store().Write("devices", "{}");
            File.WriteAllText(Path.Combine(New, PrivateStore.NameFor("pc-1|user-1", "devices")), "{\"v\":1,\"d\":{\"evil\":1}}");
            Assert.Null(Store().Read("devices"));
        }

        [Fact]
        public void OneFileCopiedOverAnother_IsRefused()
        {
            Store().Write("devices", "{\"a\":1}");
            Store().Write("options", "{\"b\":2}");
            File.Copy(Path.Combine(New, PrivateStore.NameFor("pc-1|user-1", "devices")), Path.Combine(New, PrivateStore.NameFor("pc-1|user-1", "options")), true);
            Assert.Null(Store().Read("options"));
        }

        [Fact]
        public void SettingsThatCannotBeReadRightNow_AreNotOverwritten()
        {
            SaveOneOfEverything();
            DeviceSettingsStore devices;
            using (new FileStream(Path.Combine(New, PrivateStore.NameFor("pc-1|user-1", "devices")), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                devices = new DeviceSettingsStore(Store());
                devices.Set("112233445566", new DeviceSetting { CustomName = "Laptop" });
                devices.Save();
            }
            devices.Save();

            var again = new DeviceSettingsStore(Store());
            Assert.True(again.TryGet("AABBCCDDEEFF", out DeviceSetting old));
            Assert.Equal(500, old.DownloadLimitKb);
            Assert.True(again.TryGet("112233445566", out _));
        }

        [Fact]
        public void Logs_NeverShowWhereDataIsKept()
        {
            SaveOneOfEverything();
            TextWriter console = Console.Out;
            var log = new StringWriter();
            Console.SetOut(log);
            try
            {
                var locks = Directory.GetFiles(New).Select(f => new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.None)).ToList();
                var devices = new DeviceSettingsStore(Store());
                devices.Save();
                new AppSettingsStore(Store()).MonitorAllDevices = true;
                var usage = new UsageHistoryStore(Store());
                usage.Record("AABBCCDDEEFF", null, 1, 1, new DateTime(2026, 12, 24, 9, 0, 0));
                usage.Flush();
                locks.ForEach(l => l.Dispose());
            }
            finally { Console.SetOut(console); }
            Assert.Contains("saved data", log.ToString());
            Assert.DoesNotContain(_dir, log.ToString());
            Assert.DoesNotContain("{", log.ToString());
        }

        // ── Moving from the old, named folder ──

        /// <summary>Writes a file exactly as versions up to 1.1.0 did.</summary>
        private void WriteOld(string file, string json, byte[] key)
        {
            byte[] nonce = RandomNumberGenerator.GetBytes(12), plain = Encoding.UTF8.GetBytes(json), cipher = new byte[plain.Length], tag = new byte[16];
            using (var gcm = new AesGcm(key, 16)) gcm.Encrypt(nonce, plain, cipher, tag);
            string path = Path.Combine(Old, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllBytes(path, Encoding.ASCII.GetBytes("NCS1").Concat(nonce).Concat(tag).Concat(cipher).ToArray());
        }

        private byte[] WriteOldKey()
        {
            byte[] key = RandomNumberGenerator.GetBytes(32);
            Directory.CreateDirectory(Old);
            File.WriteAllBytes(Path.Combine(Old, "devices.key"),
                OperatingSystem.IsWindows() ? Dpapi.Protect(key) : key);
            return key;
        }

        private const string OldDevices = "{\"AABBCCDDEEFF\":{\"CustomName\":\"Kids iPad\",\"DownloadLimitKb\":500}}";
        private static string OldDay(int bytes)
        {
            string hours = string.Join(",", Enumerable.Range(0, 24).Select(h => h == 9 ? bytes : 0));
            return $"{{\"Devices\":{{\"AABBCCDDEEFF\":{{\"Name\":\"Kids iPad\",\"Down\":[{hours}],\"Up\":[{hours}]}}}}}}";
        }

        private long Used() => new UsageHistoryStore(Store()).Query(new DateOnly(2026, 12, 24), new DateOnly(2026, 12, 25)).Devices.Sum(d => d.TotalDown);

        [Fact]
        public void OldFolder_IsMovedCompletely_AndDisappears()
        {
            byte[] key = WriteOldKey();
            WriteOld("devices.json", OldDevices, key);
            WriteOld("app.dat", "{\"MonitorAllDevices\":true,\"CheckForUpdates\":false}", key);
            WriteOld("usage/2026-12-24.dat", OldDay(100), key);
            WriteOld("usage/2026-12-25.dat", OldDay(7), key);
            File.WriteAllText(Path.Combine(Old, "devices.json.tmp"), "left over");

            OldStorage.MoveInto(Store(), Old);

            Assert.False(Directory.Exists(Old));
            Assert.True(new DeviceSettingsStore(Store()).TryGet("AABBCCDDEEFF", out DeviceSetting s));
            Assert.Equal(("Kids iPad", 500), (s.CustomName, s.DownloadLimitKb));
            Assert.True(new AppSettingsStore(Store()).MonitorAllDevices);
            Assert.False(new AppSettingsStore(Store()).CheckForUpdates);
            Assert.Equal(107, Used());
            OldStorage.MoveInto(Store(), Old); // nothing left to do
            Assert.Equal(107, Used());
        }

        [Fact]
        public void OldPlaintextSettings_AreMovedAndEncrypted()
        {
            Directory.CreateDirectory(Old);
            File.WriteAllText(Path.Combine(Old, "devices.json"), OldDevices);
            OldStorage.MoveInto(Store(), Old);
            Assert.False(Directory.Exists(Old));
            Assert.True(new DeviceSettingsStore(Store()).TryGet("AABBCCDDEEFF", out _));
        }

        [Fact]
        public void InterruptedMove_FinishesNextTime_WithoutCountingTwice()
        {
            byte[] key = WriteOldKey();
            WriteOld("usage/2026-12-24.dat", OldDay(100), key);
            Store().Write(UsageHistoryStore.LabelOf(new DateOnly(2026, 12, 24)), OldDay(100)); // copied, but not yet deleted
            OldStorage.MoveInto(Store(), Old);
            Assert.Equal(100, Used());
            Assert.False(Directory.Exists(Old));
        }

        [Fact]
        public void OldFilesThatCannotBeReadNow_StayForNextTime()
        {
            byte[] key = WriteOldKey();
            WriteOld("devices.json", OldDevices, key);
            using (new FileStream(Path.Combine(Old, "devices.json"), FileMode.Open, FileAccess.Read, FileShare.None))
                OldStorage.MoveInto(Store(), Old);
            Assert.False(new DeviceSettingsStore(Store()).TryGet("AABBCCDDEEFF", out _));

            OldStorage.MoveInto(Store(), Old);
            Assert.True(new DeviceSettingsStore(Store()).TryGet("AABBCCDDEEFF", out _));
            Assert.False(Directory.Exists(Old));
        }

        [Fact]
        public void OldFilesWithAnUnusableKey_AreKept()
        {
            WriteOld("devices.json", OldDevices, RandomNumberGenerator.GetBytes(32));
            File.WriteAllBytes(Path.Combine(Old, "devices.key"), new byte[] { 1, 2, 3 });
            OldStorage.MoveInto(Store(), Old);
            Assert.True(File.Exists(Path.Combine(Old, "devices.json")));
            Assert.True(File.Exists(Path.Combine(Old, "devices.key")));
        }

        [Fact]
        public void SomeoneElsesFileInTheOldFolder_IsNotDeleted()
        {
            byte[] key = WriteOldKey();
            WriteOld("devices.json", OldDevices, key);
            File.WriteAllText(Path.Combine(Old, "my notes.txt"), "mine");
            OldStorage.MoveInto(Store(), Old);
            Assert.Equal(new[] { "my notes.txt" }, Directory.GetFileSystemEntries(Old).Select(Path.GetFileName));
        }
    }
}
