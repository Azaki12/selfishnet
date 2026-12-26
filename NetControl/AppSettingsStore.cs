using System;
using System.IO;
using System.Text.Json;

namespace NetControl
{
    /// <summary>
    /// App-wide options that survive a restart, stored encrypted next to the device settings.
    /// Like <see cref="DeviceSettingsStore"/>, a missing or damaged file never stops the app.
    /// </summary>
    public class AppSettingsStore
    {
        private class Options
        {
            public bool MonitorAllDevices { get; set; }
            public bool CheckForUpdates { get; set; } = true;
        }

        private readonly string _path;
        private readonly string _keyPath;
        private Options _options = new();

        public AppSettingsStore(string dataDir)
        {
            _path = Path.Combine(dataDir, "app.dat");
            _keyPath = Path.Combine(dataDir, "devices.key");
            try
            {
                string json = SecureFile.ReadAllText(_path, _keyPath, out bool plaintext);
                if (json != null && !plaintext) _options = JsonSerializer.Deserialize<Options>(json) ?? new Options();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[SETTINGS] Failed to load '{_path}': {ex.Message}");
            }
        }

        /// <summary>Whether every device is routed through this PC and counted. Saved on change.</summary>
        public bool MonitorAllDevices
        {
            get => _options.MonitorAllDevices;
            set
            {
                if (_options.MonitorAllDevices == value) return;
                _options.MonitorAllDevices = value;
                Save();
            }
        }

        /// <summary>Whether to look for new releases on GitHub by itself. Saved on change.</summary>
        public bool CheckForUpdates
        {
            get => _options.CheckForUpdates;
            set
            {
                if (_options.CheckForUpdates == value) return;
                _options.CheckForUpdates = value;
                Save();
            }
        }

        private void Save()
        {
            try
            {
                SecureFile.WriteAllText(_path, _keyPath, JsonSerializer.Serialize(_options));
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[SETTINGS] Failed to save '{_path}': {ex.Message}");
            }
        }
    }
}
