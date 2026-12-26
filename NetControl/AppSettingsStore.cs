using System;
using System.Text.Json;

namespace NetControl
{
    /// <summary>
    /// App-wide options that survive a restart, kept in the <see cref="PrivateStore"/>.
    /// Like <see cref="DeviceSettingsStore"/>, a missing or damaged file never stops the app.
    /// </summary>
    public class AppSettingsStore
    {
        private class Options
        {
            public bool MonitorAllDevices { get; set; }
            public bool CheckForUpdates { get; set; } = true;
        }

        internal const string Label = "options";

        private readonly PrivateStore _store;
        private readonly Options _options = new();

        public AppSettingsStore(PrivateStore store)
        {
            _store = store;
            try
            {
                string json = store.Read(Label);
                if (json != null) _options = JsonSerializer.Deserialize<Options>(json) ?? new Options();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[SETTINGS] Couldn't read the saved data ({ex.GetType().Name}).");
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
                _store.Write(Label, JsonSerializer.Serialize(_options));
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[SETTINGS] Couldn't write the saved data ({ex.GetType().Name}).");
            }
        }
    }
}
