using System;
using System.Collections.Generic;
using System.IO;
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
    /// Limit/Block state) to a JSON file, keyed by the device's MAC address so that the
    /// settings survive IP changes and app restarts. All failures are swallowed so that a
    /// missing or corrupt settings file never prevents the app from running.
    /// </summary>
    public class DeviceSettingsStore
    {
        private readonly string _path;
        private readonly string _keyPath;
        private readonly object _lock = new();
        private Dictionary<string, DeviceSetting> _map = new(StringComparer.OrdinalIgnoreCase);

        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

        public DeviceSettingsStore(string path)
        {
            _path = path;
            string dir = Path.GetDirectoryName(path);
            _keyPath = string.IsNullOrEmpty(dir) ? "devices.key" : Path.Combine(dir, "devices.key");
            Load();
        }

        /// <summary>Creates a store backed by %APPDATA%/NetControl/devices.json (or the OS equivalent).</summary>
        public static DeviceSettingsStore CreateDefault()
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "NetControl");
            return new DeviceSettingsStore(Path.Combine(dir, "devices.json"));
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

        private void Load()
        {
            try
            {
                string json = SecureFile.ReadAllText(_path, _keyPath, out bool legacyPlaintext);
                if (json == null) return;

                var loaded = JsonSerializer.Deserialize<Dictionary<string, DeviceSetting>>(json);
                if (loaded != null)
                {
                    _map = new Dictionary<string, DeviceSetting>(loaded, StringComparer.OrdinalIgnoreCase);
                }

                // Upgrade any pre-encryption plaintext file to the encrypted format immediately,
                // so the plaintext copy never lingers on disk.
                if (legacyPlaintext) Save();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[SETTINGS] Failed to load '{_path}': {ex.Message}");
            }
        }

        public void Save()
        {
            try
            {
                lock (_lock)
                {
                    string json = JsonSerializer.Serialize(_map, JsonOptions);
                    SecureFile.WriteAllText(_path, _keyPath, json);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[SETTINGS] Failed to save '{_path}': {ex.Message}");
            }
        }
    }
}
