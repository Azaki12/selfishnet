using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net;

namespace NetControl
{
    public enum DeviceSortKey { None, Name, Ip, Mac, Download, Upload, DataUsed, Limit, Block }

    /// <summary>Sorting and filtering for device lists, kept free of UI so it can be tested.</summary>
    public static class DeviceListView
    {
        /// <summary>Returns the devices matching <paramref name="query"/> in the requested order.</summary>
        public static List<PC> Arrange(IEnumerable<PC> devices, string query, DeviceSortKey key, bool descending)
        {
            IEnumerable<PC> matching = devices.Where(pc =>
                Matches(query, DeviceSettingsStore.NormalizeMac(pc.Mac), pc.DeviceLabel, pc.Ip?.ToString()));
            if (key == DeviceSortKey.None) return matching.ToList();

            // Rows without the address being sorted on stay at the bottom in either direction.
            IOrderedEnumerable<PC> grouped = matching.OrderBy(pc =>
                (key == DeviceSortKey.Ip && pc.Ip == null) || (key == DeviceSortKey.Mac && pc.Mac == null));

            IOrderedEnumerable<PC> sorted = key switch
            {
                DeviceSortKey.Name => Then(grouped, pc => pc.DeviceLabel, descending, StringComparer.CurrentCultureIgnoreCase),
                DeviceSortKey.Ip => Then(grouped, pc => IpNumber(pc.Ip), descending),
                DeviceSortKey.Mac => Then(grouped, pc => DeviceSettingsStore.NormalizeMac(pc.Mac), descending, StringComparer.Ordinal),
                DeviceSortKey.Download => Then(grouped, pc => pc.DownloadSpeedKbps, descending),
                DeviceSortKey.Upload => Then(grouped, pc => pc.UploadSpeedKbps, descending),
                DeviceSortKey.DataUsed => Then(grouped, pc => pc.TotalBytes, descending),
                DeviceSortKey.Limit => Then(grouped, pc => pc.Redirect, descending),
                _ => Then(grouped, pc => pc.Block, descending)
            };
            return sorted.ThenBy(pc => IpNumber(pc.Ip)).ToList();
        }

        private static IOrderedEnumerable<PC> Then<TKey>(IOrderedEnumerable<PC> source, Func<PC, TKey> key,
            bool descending, IComparer<TKey> comparer = null) =>
            descending ? source.ThenByDescending(key, comparer) : source.ThenBy(key, comparer);

        private static uint IpNumber(IPAddress ip)
        {
            byte[] b = ip?.GetAddressBytes();
            return b?.Length == 4 ? (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]) : uint.MaxValue;
        }

        /// <summary>
        /// True when the query is part of the name, the IP or the MAC. A MAC may be typed in any
        /// notation (74:D8, 74-d8, 74d8.3e6e); <paramref name="macKey"/> is the bare uppercase form.
        /// </summary>
        public static bool Matches(string query, string macKey, string name, string ip)
        {
            query = query?.Trim();
            if (string.IsNullOrEmpty(query)) return true;
            if (name?.Contains(query, StringComparison.OrdinalIgnoreCase) == true) return true;
            if (ip?.Contains(query, StringComparison.OrdinalIgnoreCase) == true) return true;
            if (macKey == null || LooksLikeIp(query)) return false;

            string hex = query.Replace(":", "").Replace("-", "").Replace(".", "").Replace(" ", "");
            return hex.Length > 0 && macKey.Contains(hex, StringComparison.OrdinalIgnoreCase);
        }

        private static bool LooksLikeIp(string query) =>
            query.Contains('.') && query.Split('.').All(part => part.Length <= 3 && part.All(char.IsAsciiDigit));

        /// <summary>
        /// Brings <paramref name="shown"/> in line with <paramref name="wanted"/> with as few changes
        /// as possible, so unaffected rows keep their state. With <paramref name="holdOrder"/> the
        /// existing rows stay where they are and new ones are added at the end.
        /// </summary>
        public static void Sync<T>(ObservableCollection<T> shown, IReadOnlyList<T> wanted, bool holdOrder)
        {
            var keep = new HashSet<T>(wanted);
            for (int i = shown.Count - 1; i >= 0; i--)
            {
                if (!keep.Contains(shown[i])) shown.RemoveAt(i);
            }

            if (holdOrder)
            {
                var present = new HashSet<T>(shown);
                foreach (T item in wanted)
                {
                    if (present.Add(item)) shown.Add(item);
                }
                return;
            }

            for (int i = 0; i < wanted.Count; i++)
            {
                if (i < shown.Count && EqualityComparer<T>.Default.Equals(shown[i], wanted[i])) continue;
                int current = shown.IndexOf(wanted[i]);
                if (current >= 0) shown.RemoveAt(current);
                shown.Insert(i, wanted[i]);
            }
        }
    }
}
