using System;
using System.Collections.Generic;
using System.Net.NetworkInformation;
using System.Text.Json;

namespace NetControl
{
    /// <summary>Persisted per-device preferences, keyed by MAC address.</summary>
    public class DeviceSetting
    {
        public string CustomName { get; set; }
        public int DownloadLimitKb { get; set; }
        public int UploadLimitKb { get; set; }
        public bool Redirect { get; set; }
        public bool Block { get; set; }
        public long TotalBytes { get; set; }
        public double DataCapGb { get; set; }
    }

    /// <summary>
    /// Loads and saves per-device preferences (custom name, download/upload caps and the
    /// Limit/Block state) in the <see cref="PrivateStore"/>, keyed by the device's MAC address so that the
    /// settings survive IP changes and app restarts. All failures are swallowed so that a
    /// missing or corrupt file never prevents the app from running.
    /// </summary>
    public class DeviceSettingsStore
    {
        internal const string Label = "devices";

        private readonly PrivateStore _store;
        private readonly object _lock = new();
        private bool _loaded;
        private Dictionary<string, DeviceSetting> _map = new(StringComparer.OrdinalIgnoreCase);

        public DeviceSettingsStore(PrivateStore store)
        {
            _store = store;
            try
            {
                lock (_lock) Load();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[SETTINGS] Couldn't read the saved data yet ({ex.GetType().Name}).");
            }
        }

        /// <summary>Normalizes a MAC into a stable key (uppercase hex, no separators); null if absent.</summary>
        public static string NormalizeMac(PhysicalAddress mac)
        {
            if (mac == null) return null;
            byte[] bytes = mac.GetAddressBytes();
            if (bytes == null || bytes.Length == 0) return null;
            return Convert.ToHexString(bytes); // uppercase, no separators
        }

        public bool TryGet(string macKey, out DeviceSetting setting)
        {
            setting = null;
            if (string.IsNullOrEmpty(macKey)) return false;
            lock (_lock)
            {
                return _map.TryGetValue(macKey, out setting);
            }
        }

        /// <summary>Adds or replaces the setting for a MAC key (in memory; call <see cref="Save"/> to persist).</summary>
        public void Set(string macKey, DeviceSetting setting)
        {
            if (string.IsNullOrEmpty(macKey) || setting == null) return;
            lock (_lock)
            {
                _map[macKey] = setting;
            }
        }

        /// <summary>Reads what is saved. Throws if it can't be read right now.</summary>
        private void Load()
        {
            string json = _store.Read(Label);
            try
            {
                if (json != null)
                {
                    foreach ((string mac, DeviceSetting saved) in JsonSerializer.Deserialize<Dictionary<string, DeviceSetting>>(json))
                        _map.TryAdd(mac, saved); // changes made before a late load win
                }
            }
            catch (JsonException) { } // not our format; start fresh
            _loaded = true;
        }

        public void Save()
        {
            try
            {
                lock (_lock)
                {
                    if (!_loaded) Load(); // never replace settings that were only locked at startup
                    _store.Write(Label, JsonSerializer.Serialize(_map));
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[SETTINGS] Couldn't write the saved data ({ex.GetType().Name}); trying again later.");
            }
        }
    }
}
