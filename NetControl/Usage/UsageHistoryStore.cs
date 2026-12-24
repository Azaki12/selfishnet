using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace NetControl.Usage
{
    /// <summary>
    /// Hourly traffic per device (keyed by MAC), kept for a year. Each day is its own encrypted
    /// file, so saving rewrites only today's and a damaged file costs a single day.
    /// Thread-safe. <see cref="Record(string, string, long, long, DateTime)"/> never waits for the
    /// disk, because the capture loop that calls it also forwards packets.
    ///
    /// Every <see cref="Flush"/> re-reads the day's file and merges the pending counts into it,
    /// rather than caching a running total in memory. So if another copy of the app (or a new day
    /// crossing midnight) wrote the file after this one loaded, both sets of counts survive instead
    /// of one overwriting the other.
    /// </summary>
    public class UsageHistoryStore
    {
        public const int KeepDays = 365;
        private const int MaxDailyBuckets = 92;
        private const string DayFormat = "yyyy-MM-dd";

        public class DeviceDay
        {
            public string Name { get; set; }
            public long[] Down { get; set; } = new long[24];
            public long[] Up { get; set; } = new long[24];
        }

        private class DayFile
        {
            public Dictionary<string, DeviceDay> Devices { get; set; } = new();
        }

        private readonly string _dir;
        private readonly string _keyPath;

        private readonly object _diskLock = new();           // file IO + _known
        private readonly SortedSet<DateOnly> _known = new();  // days that have a file on disk

        private readonly object _pendingLock = new();         // _pending only
        private Dictionary<DateOnly, DayFile> _pending = new(); // recorded, not yet written

        public UsageHistoryStore(string dataDir)
        {
            _dir = Path.Combine(dataDir, "usage");
            _keyPath = Path.Combine(dataDir, "devices.key");
            try
            {
                if (!Directory.Exists(_dir)) return;
                foreach (string file in Directory.EnumerateFiles(_dir, "*.dat"))
                {
                    if (DateOnly.TryParseExact(Path.GetFileNameWithoutExtension(file), DayFormat,
                            CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly day))
                        _known.Add(day);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[USAGE] Failed to list '{_dir}': {ex.Message}");
            }
        }

        private string PathOf(DateOnly day) => Path.Combine(_dir, UsageRange.Format(day, DayFormat) + ".dat");

        /// <summary>The earliest day with any usage, or null when nothing was recorded yet.</summary>
        public DateOnly? FirstDay
        {
            get
            {
                lock (_diskLock)
                lock (_pendingLock)
                {
                    IEnumerable<DateOnly> all = _known
                        .Concat(_pending.Where(kv => kv.Value.Devices.Count > 0).Select(kv => kv.Key));
                    return all.Any() ? all.Min() : null;
                }
            }
        }

        /// <summary>
        /// Records traffic measured for a device. The gateway is skipped, because its traffic is
        /// the other side of what the devices themselves already account for.
        /// </summary>
        public void Record(PC pc, long down, long up, DateTime when)
        {
            if (pc.IsGateway || (down <= 0 && up <= 0)) return;
            string mac = DeviceSettingsStore.NormalizeMac(pc.Mac);
            if (mac != null) Record(mac, pc.IsIdentified ? pc.DeviceLabel : null, down, up, when);
        }

        /// <param name="name">Name to remember, or null to keep the one already known.</param>
        public void Record(string mac, string name, long down, long up, DateTime when)
        {
            var day = DateOnly.FromDateTime(when);
            lock (_pendingLock)
            {
                if (!_pending.TryGetValue(day, out DayFile file)) _pending[day] = file = new DayFile();
                DeviceDay device = DeviceIn(file, mac);
                device.Name = name ?? device.Name;
                device.Down[when.Hour] += Math.Max(0, down);
                device.Up[when.Hour] += Math.Max(0, up);
            }
        }

        private static DeviceDay DeviceIn(DayFile file, string mac)
        {
            if (!file.Devices.TryGetValue(mac, out DeviceDay device)) file.Devices[mac] = device = new DeviceDay();
            return device;
        }

        /// <summary>Adds <paramref name="source"/> (the newer counts) onto <paramref name="target"/>.</summary>
        private static void Merge(DayFile target, DayFile source)
        {
            foreach ((string mac, DeviceDay from) in source.Devices)
            {
                DeviceDay into = DeviceIn(target, mac);
                into.Name = from.Name ?? into.Name;
                for (int h = 0; h < 24; h++)
                {
                    into.Down[h] += from.Down[h];
                    into.Up[h] += from.Up[h];
                }
            }
        }

        private static DayFile Clone(DayFile file)
        {
            var copy = new DayFile();
            foreach ((string mac, DeviceDay d) in file.Devices)
                copy.Devices[mac] = new DeviceDay { Name = d.Name, Down = (long[])d.Down.Clone(), Up = (long[])d.Up.Clone() };
            return copy;
        }

        /// <summary>Saves everything recorded so far. What cannot be saved now is kept for the next call.</summary>
        public void Flush()
        {
            Dictionary<DateOnly, DayFile> deltas;
            lock (_pendingLock)
            {
                if (_pending.Count == 0) return;
                deltas = _pending;
                _pending = new Dictionary<DateOnly, DayFile>();
            }

            foreach ((DateOnly day, DayFile delta) in deltas)
            {
                lock (_diskLock)
                {
                    try
                    {
                        // Read-modify-write: fold our new counts into whatever is on disk right now,
                        // so a file another instance wrote since we loaded is extended, not replaced.
                        DayFile file = ReadDiskDay(day);
                        Merge(file, delta);
                        SecureFile.WriteAllText(PathOf(day), _keyPath, JsonSerializer.Serialize(file));
                        _known.Add(day);
                    }
                    catch (Exception ex)
                    {
                        // Disk or key temporarily unavailable: keep the counts for the next flush
                        // instead of dropping them (and without overwriting the file with less data).
                        Console.WriteLine($"[USAGE] Deferring save of {PathOf(day)}: {ex.Message}");
                        lock (_pendingLock)
                        {
                            if (_pending.TryGetValue(day, out DayFile newer)) Merge(delta, newer);
                            _pending[day] = delta;
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Returns a day's usage from disk. Missing, damaged or foreign files count as empty; a file
        /// that merely cannot be read right now (locked, no permission) throws, so the caller can
        /// retry rather than treat it as "no data". Caller holds <see cref="_diskLock"/>.
        /// </summary>
        private DayFile ReadDiskDay(DateOnly day)
        {
            if (!_known.Contains(day) && !File.Exists(PathOf(day))) return new DayFile();
            try
            {
                string json = SecureFile.ReadAllText(PathOf(day), _keyPath, out bool plaintext);
                if (json == null || plaintext) return new DayFile(); // absent, undecryptable or legacy
                return JsonSerializer.Deserialize<DayFile>(json) ?? new DayFile();
            }
            catch (JsonException ex)
            {
                Console.WriteLine($"[USAGE] Ignoring damaged {PathOf(day)}: {ex.Message}");
                return new DayFile();
            }
        }

        /// <summary>
        /// Usage between two days (inclusive): per hour for one day, per month for long ranges,
        /// otherwise per day. Includes records that are not saved yet.
        /// </summary>
        public UsageReport Query(DateOnly from, DateOnly to)
        {
            if (from > to) (from, to) = (to, from);
            if (from < to.AddDays(-KeepDays)) from = to.AddDays(-KeepDays);

            List<UsageBucket> buckets = BucketsFor(from, to);

            // Snapshot the not-yet-saved records for this range, so a concurrent Record can't mutate
            // the arrays while we read them.
            var pending = new Dictionary<DateOnly, DayFile>();
            lock (_pendingLock)
            {
                for (DateOnly day = from; day <= to; day = day.AddDays(1))
                    if (_pending.TryGetValue(day, out DayFile pf)) pending[day] = Clone(pf);
            }

            var devices = new Dictionary<string, UsageSeries>();
            lock (_diskLock)
            {
                int bucket = 0;
                for (DateOnly day = from; day <= to; day = day.AddDays(1))
                {
                    if (from != to && day > buckets[bucket].To) bucket++;

                    DayFile effective;
                    try { effective = ReadDiskDay(day); }
                    catch { effective = new DayFile(); } // transient read error: fall back to pending only
                    if (pending.TryGetValue(day, out DayFile pf)) Merge(effective, pf);

                    foreach ((string mac, DeviceDay usage) in effective.Devices)
                    {
                        if (!devices.TryGetValue(mac, out UsageSeries series))
                        {
                            devices[mac] = series = new UsageSeries
                            {
                                Mac = mac,
                                Down = new long[buckets.Count],
                                Up = new long[buckets.Count]
                            };
                        }
                        series.Name = usage.Name ?? series.Name; // days run forward, so the newest wins
                        for (int h = 0; h < 24; h++)
                        {
                            int i = from == to ? h : bucket;
                            series.Down[i] += usage.Down[h];
                            series.Up[i] += usage.Up[h];
                            series.TotalDown += usage.Down[h];
                            series.TotalUp += usage.Up[h];
                        }
                    }
                }
            }
            return new UsageReport { Range = new UsageRange(from, to), Buckets = buckets, Devices = devices.Values.ToList() };
        }

        private static List<UsageBucket> BucketsFor(DateOnly from, DateOnly to)
        {
            if (from == to) return Enumerable.Range(0, 24).Select(h => new UsageBucket(from, from, h)).ToList();

            bool daily = to.DayNumber - from.DayNumber < MaxDailyBuckets;
            var buckets = new List<UsageBucket>();
            for (DateOnly start = from; start <= to;)
            {
                DateOnly end = daily ? start : new DateOnly(start.Year, start.Month, DateTime.DaysInMonth(start.Year, start.Month));
                if (end > to) end = to;
                buckets.Add(new UsageBucket(start, end, null));
                start = end.AddDays(1);
            }
            return buckets;
        }

        /// <summary>Deletes days older than <see cref="KeepDays"/>.</summary>
        public void Prune(DateOnly today)
        {
            DateOnly oldest = today.AddDays(-KeepDays);
            lock (_diskLock)
            {
                foreach (DateOnly day in _known.Where(d => d < oldest).ToArray())
                {
                    try
                    {
                        File.Delete(PathOf(day));
                        _known.Remove(day);
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[USAGE] Failed to delete {PathOf(day)}: {ex.Message}");
                    }
                }
            }
        }
    }
}
