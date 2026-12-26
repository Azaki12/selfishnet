using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using System.Threading.Tasks;
using NetControl;
using NetControl.Usage;
using Xunit;

namespace NetControl.Tests
{
    public class UsageHistoryStoreTests : IDisposable
    {
        private const string Phone = "AABBCCDDEEFF";
        private const string Laptop = "112233445566";

        private readonly string _dir = Path.Combine(Path.GetTempPath(), "nc-tests-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            try { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); } catch { }
        }

        private const string Identity = "test-pc|test-user";
        private UsageHistoryStore NewStore() => new UsageHistoryStore(new PrivateStore(_dir, Identity));
        private string DayFile(string day) => Path.Combine(_dir, PrivateStore.NameFor(Identity, "usage " + day));
        private static DateTime At(int month, int day, int hour) => new DateTime(2026, month, day, hour, 15, 0);
        private static DateOnly Day(int month, int day) => new DateOnly(2026, month, day);

        [Fact]
        public void SingleDay_IsReportedPerHour_AfterReload()
        {
            var store = NewStore();
            store.Record(Phone, "Phone", 1000, 100, At(12, 20, 9));
            store.Record(Phone, "Phone", 500, 50, At(12, 20, 9));
            store.Record(Phone, "Phone", 7, 3, At(12, 20, 23));
            store.Flush();

            UsageReport report = NewStore().Query(Day(12, 20), Day(12, 20));

            Assert.Equal(24, report.Buckets.Count);
            UsageSeries phone = Assert.Single(report.Devices);
            Assert.Equal(1500, phone.Down[9]);
            Assert.Equal(150, phone.Up[9]);
            Assert.Equal(7, phone.Down[23]);
            Assert.Equal(1507, phone.TotalDown);
            Assert.Equal(153, phone.TotalUp);
        }

        [Fact]
        public void SeveralDays_AreReportedPerDay_AndExcludeOtherDates()
        {
            var store = NewStore();
            store.Record(Phone, "Phone", 1, 0, At(12, 9, 1));
            store.Record(Phone, "Phone", 10, 0, At(12, 10, 1));
            store.Record(Laptop, "Laptop", 20, 5, At(12, 12, 23));
            store.Record(Phone, "Phone", 1, 0, At(12, 13, 0));

            UsageReport report = store.Query(Day(12, 10), Day(12, 12));

            Assert.Equal(3, report.Buckets.Count);
            Assert.Equal(10, report.Devices.Single(d => d.Mac == Phone).Down[0]);
            Assert.Equal(20, report.Devices.Single(d => d.Mac == Laptop).Down[2]);
            Assert.Equal(10, report.Devices.Single(d => d.Mac == Phone).TotalDown);
        }

        [Fact]
        public void LongRange_IsReportedPerMonth_ClippedToTheRange()
        {
            var store = NewStore();
            store.Record(Phone, "Phone", 5, 0, At(6, 14, 1));
            store.Record(Phone, "Phone", 10, 0, At(6, 15, 1));
            store.Record(Phone, "Phone", 20, 0, At(12, 1, 1));

            UsageReport report = store.Query(Day(6, 15), Day(12, 10));

            Assert.Equal(7, report.Buckets.Count);
            Assert.Equal(Day(6, 15), report.Buckets[0].From);
            Assert.Equal(Day(6, 30), report.Buckets[0].To);
            Assert.Equal(Day(12, 10), report.Buckets[6].To);
            Assert.Equal(10, report.Devices[0].Down[0]);
            Assert.Equal(20, report.Devices[0].Down[6]);
        }

        [Fact]
        public void ReversedDates_AreSwapped()
        {
            var store = NewStore();
            store.Record(Phone, "Phone", 10, 0, At(12, 10, 1));
            Assert.Equal(10, store.Query(Day(12, 11), Day(12, 9)).Devices[0].TotalDown);
        }

        [Fact]
        public void TwoInstancesOpenTogether_KeepBothTotals()
        {
            // Both stores are constructed on the empty folder, before the day file exists,
            // so neither learns of the other's file from its startup scan. (test-app P1b)
            var a = NewStore();
            var b = NewStore();
            a.Record(Phone, "a", 100, 0, At(12, 24, 9));
            a.Flush();
            b.Record(Phone, "b", 7, 0, At(12, 24, 9));
            b.Flush();
            Assert.Equal(107, NewStore().Query(Day(12, 24), Day(12, 24)).Devices[0].TotalDown);
        }

        [Fact]
        public void UsageAfterRestart_AddsToTheSameDay()
        {
            var first = NewStore();
            first.Record(Phone, "Phone", 100, 0, At(12, 20, 9));
            first.Flush();

            var second = NewStore();
            second.Record(Phone, "Phone", 11, 0, At(12, 20, 9));
            second.Flush();

            Assert.Equal(111, NewStore().Query(Day(12, 20), Day(12, 20)).Devices[0].TotalDown);
        }

        [Fact]
        public void Files_AreEncrypted()
        {
            var store = NewStore();
            store.Record(Phone, "TopSecretPhone", 100, 0, At(12, 20, 9));
            store.Flush();

            string raw = Encoding.UTF8.GetString(File.ReadAllBytes(DayFile("2026-12-20")));
            Assert.DoesNotContain("TopSecretPhone", raw);
            Assert.DoesNotContain(Phone, raw);
            Assert.DoesNotContain("Down", raw);
        }

        [Fact]
        public void DamagedOrPlaintextDay_CountsAsEmpty_AndOtherDaysSurvive()
        {
            var store = NewStore();
            store.Record(Phone, "Phone", 100, 0, At(12, 20, 9));
            store.Record(Phone, "Phone", 100, 0, At(12, 21, 9));
            store.Record(Phone, "Phone", 100, 0, At(12, 22, 9));
            store.Flush();
            byte[] bytes = File.ReadAllBytes(DayFile("2026-12-20"));
            bytes[^1] ^= 0xFF;
            File.WriteAllBytes(DayFile("2026-12-20"), bytes);
            File.WriteAllText(DayFile("2026-12-21"), "{\"Devices\":{\"AABBCCDDEEFF\":{\"Name\":\"x\"}}}");

            Assert.Equal(100, NewStore().Query(Day(12, 20), Day(12, 22)).Devices[0].TotalDown);
        }

        [Fact]
        public void TemporarilyLockedFile_LosesNothing()
        {
            var first = NewStore();
            first.Record(Phone, "Phone", 100, 0, At(12, 20, 9));
            first.Flush();

            var store = NewStore();
            store.Record(Phone, "Phone", 11, 0, At(12, 20, 9));
            using (new FileStream(DayFile("2026-12-20"), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                store.Flush();
            }
            store.Flush();

            Assert.Equal(111, NewStore().Query(Day(12, 20), Day(12, 20)).Devices[0].TotalDown);
        }

        [Fact]
        public void TemporarilyLockedKey_DoesNotDestroyHistory()
        {
            var first = NewStore();
            first.Record(Phone, "Phone", 100, 0, At(12, 20, 9));
            first.Flush();

            var store = NewStore();
            store.Record(Phone, "Phone", 11, 0, At(12, 21, 9));
            using (new FileStream(Path.Combine(_dir, PrivateStore.NameFor(Identity, "key")), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                store.Flush();
            }
            store.Flush();

            Assert.Equal(111, NewStore().Query(Day(12, 20), Day(12, 21)).Devices[0].TotalDown);
        }

        [Fact]
        public void Prune_DropsOnlyDaysOlderThanAYear()
        {
            var store = NewStore();
            store.Record(Phone, "Phone", 1, 0, new DateTime(2025, 12, 23, 1, 0, 0));
            store.Record(Phone, "Phone", 2, 0, new DateTime(2025, 12, 24, 1, 0, 0));
            store.Flush();

            store.Prune(Day(12, 24));

            Assert.False(File.Exists(DayFile("2025-12-23")));
            Assert.Equal(new DateOnly(2025, 12, 24), store.FirstDay);
            Assert.Equal(new DateOnly(2025, 12, 24), NewStore().FirstDay);
        }

        [Fact]
        public void NewestName_IsUsed()
        {
            var store = NewStore();
            store.Record(Phone, "Old name", 1, 0, At(12, 19, 1));
            store.Record(Phone, "New name", 1, 0, At(12, 20, 1));
            store.Flush();
            Assert.Equal("New name", NewStore().Query(Day(12, 1), Day(12, 24)).Devices[0].Name);
        }

        [Fact]
        public void Gateway_UnknownMac_AndZeroTraffic_AreNotRecorded()
        {
            var store = NewStore();
            var mac = new PhysicalAddress(new byte[] { 1, 2, 3, 4, 5, 6 });
            store.Record(new PC { Ip = IPAddress.Parse("10.0.0.1"), Mac = mac, IsGateway = true }, 5, 5, At(12, 20, 1));
            store.Record(new PC { Ip = IPAddress.Parse("10.0.0.2") }, 5, 5, At(12, 20, 1));
            store.Record(new PC { Ip = IPAddress.Parse("10.0.0.3"), Mac = mac }, 0, 0, At(12, 20, 1));
            Assert.Empty(store.Query(Day(12, 20), Day(12, 20)).Devices);
            Assert.Null(store.FirstDay);

            store.Record(new PC { Ip = IPAddress.Parse("10.0.0.3"), Mac = mac, CustomName = "TV" }, 5, 0, At(12, 20, 1));
            UsageSeries tv = Assert.Single(store.Query(Day(12, 20), Day(12, 20)).Devices);
            Assert.Equal("010203040506", tv.Mac);
            Assert.Equal("TV", tv.Name);
        }

        [Fact]
        public void UnidentifiedDevice_KeepsTheNameItHadBefore()
        {
            var mac = new PhysicalAddress(new byte[] { 1, 2, 3, 4, 5, 6 });
            var ip = IPAddress.Parse("10.0.0.3");
            var store = NewStore();
            store.Record(new PC { Ip = ip, Mac = mac, Hostname = "kids-ipad" }, 5, 0, At(12, 19, 1));
            store.Record(new PC { Ip = ip, Mac = mac }, 5, 0, At(12, 20, 1)); // just seen after a restart
            Assert.Equal("kids-ipad", store.Query(Day(12, 19), Day(12, 20)).Devices[0].Name);
            Assert.Null(store.Query(Day(12, 20), Day(12, 20)).Devices[0].Name);
        }

        [Fact]
        public void NonGregorianLocale_UsesTheSameFiles()
        {
            CultureInfo before = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = new CultureInfo("ar-SA");
                var store = NewStore();
                store.Record(Phone, "Phone", 100, 0, At(12, 20, 9));
                store.Flush();
                Assert.True(File.Exists(DayFile("2026-12-20")));
                Assert.Equal(100, NewStore().Query(Day(12, 20), Day(12, 20)).Devices[0].TotalDown);
            }
            finally { CultureInfo.CurrentCulture = before; }
        }

        [Fact]
        public void RecordingWhileSavingAndReading_LosesNothing()
        {
            var store = NewStore();
            Parallel.For(0, 2000, i =>
            {
                store.Record(Phone, "Phone", 1, 1, At(12, 20, i % 24));
                if (i % 100 == 0) store.Flush();
                if (i % 150 == 0) store.Query(Day(12, 20), Day(12, 20));
            });
            store.Flush();
            UsageSeries phone = NewStore().Query(Day(12, 20), Day(12, 20)).Devices[0];
            Assert.Equal(2000, phone.TotalDown);
            Assert.Equal(2000, phone.TotalUp);
        }
    }

    public class UsageRangeTests
    {
        private static readonly DateOnly Today = new DateOnly(2026, 12, 24);

        [Fact]
        public void Presets_EndToday()
        {
            Assert.Equal(new UsageRange(Today, Today), UsageRange.For(UsagePreset.Today, Today, null));
            Assert.Equal(new UsageRange(new DateOnly(2026, 12, 18), Today), UsageRange.For(UsagePreset.Last7Days, Today, null));
            Assert.Equal(new UsageRange(new DateOnly(2026, 11, 25), Today), UsageRange.For(UsagePreset.Last30Days, Today, null));
            Assert.Equal(new UsageRange(new DateOnly(2026, 12, 1), Today), UsageRange.For(UsagePreset.ThisMonth, Today, null));
        }

        [Fact]
        public void All_StartsAtTheFirstRecordedDay()
        {
            Assert.Equal(new UsageRange(new DateOnly(2026, 3, 2), Today),
                UsageRange.For(UsagePreset.All, Today, new DateOnly(2026, 3, 2)));
            Assert.Equal(new UsageRange(Today, Today), UsageRange.For(UsagePreset.All, Today, null));
        }

        [Theory]
        [InlineData("2026-12-24", "2026-12-24", "Thu 24 Dec 2026")]
        [InlineData("2026-12-18", "2026-12-24", "18 – 24 Dec 2026")]
        [InlineData("2026-11-25", "2026-12-24", "25 Nov – 24 Dec 2026")]
        [InlineData("2025-12-30", "2026-01-02", "30 Dec 2025 – 2 Jan 2026")]
        public void Caption_IsShort(string from, string to, string expected)
        {
            var range = new UsageRange(DateOnly.ParseExact(from, "yyyy-MM-dd"), DateOnly.ParseExact(to, "yyyy-MM-dd"));
            Assert.Equal(expected, range.Caption);
        }
    }

    public class UsageChartScaleTests
    {
        [Theory]
        [InlineData(long.MaxValue)]
        [InlineData(8_000_000_000_000_000_000L)]
        [InlineData(1L)]
        public void NiceCeiling_IsNeverBelowItsInput(long bytes)
        {
            Assert.True(UsageChart.NiceCeiling(bytes) >= bytes, $"ceiling {UsageChart.NiceCeiling(bytes)} < {bytes}");
        }

        [Theory]
        [InlineData(0L, 1024L)]
        [InlineData(1500L, 2048L)]
        [InlineData(3L * 1024 * 1024 * 1024, 5L * 1024 * 1024 * 1024)]
        [InlineData(12L * 1024 * 1024 * 1024, 20L * 1024 * 1024 * 1024)]
        [InlineData(700L * 1024 * 1024, 1024L * 1024 * 1024)]
        public void NiceCeiling_RoundsUpToACleanAmount(long bytes, long expected)
        {
            Assert.Equal(expected, UsageChart.NiceCeiling(bytes));
        }
    }
}
