using NetControl.Usage;
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace NetControl
{
    /// <summary>
    /// Moves data from the readable folder that versions up to 1.1.0 used into the
    /// <see cref="PrivateStore"/>, then removes that folder. Safe to interrupt and repeat.
    /// </summary>
    internal static class OldStorage
    {
        private const int HeaderSize = 4;
        private const int NonceSize = 12;
        private const int TagSize = 16;

        public static string DefaultFolder => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify), "NetControl");

        public static void MoveInto(PrivateStore store, string folder)
        {
            if (!Directory.Exists(folder)) return;
            try
            {
                string keyFile = Path.Combine(folder, "devices.key");
                byte[] key = PrivateStore.ReadKey(keyFile);

                bool all = Move(store, key, Path.Combine(folder, "devices.json"), DeviceSettingsStore.Label);
                all &= Move(store, key, Path.Combine(folder, "app.dat"), AppSettingsStore.Label);

                string usage = Path.Combine(folder, "usage");
                if (Directory.Exists(usage))
                {
                    foreach (string file in Directory.GetFiles(usage, "*.dat"))
                    {
                        if (DateOnly.TryParseExact(Path.GetFileNameWithoutExtension(file), "yyyy-MM-dd",
                                CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly day))
                            all &= Move(store, key, file, UsageHistoryStore.LabelOf(day));
                    }
                    foreach (string temp in Directory.GetFiles(usage, "*.dat.tmp")) File.Delete(temp);
                    if (!Directory.EnumerateFileSystemEntries(usage).Any()) Directory.Delete(usage);
                }

                foreach (string temp in new[] { "devices.json.tmp", "app.dat.tmp", "devices.key.tmp" })
                    File.Delete(Path.Combine(folder, temp));
                if (!all) return; // what is left still needs its key

                File.Delete(keyFile);
                File.Delete(keyFile + ".unusable");
                if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[SETTINGS] Moving older saved data will be tried again next time ({ex.GetType().Name}).");
            }
        }

        /// <summary>Moves one file. False if it has to stay because it can't be read yet.</summary>
        private static bool Move(PrivateStore store, byte[] key, string file, string label)
        {
            if (!File.Exists(file)) return true;
            byte[] raw = File.ReadAllBytes(file);
            bool encrypted = raw.AsSpan().StartsWith("NCS1"u8);
            if (encrypted && key == null) return false;

            string json = encrypted ? Decrypt(raw, key) : Encoding.UTF8.GetString(raw);
            // Both exist after an interrupted move (ours is newer), or when 1.1.0 was used again since (its is).
            if (IsJson(json) && (!store.Has(label) || File.GetLastWriteTimeUtc(file) > store.SavedAt(label)))
            {
                store.Write(label, json);
                if (store.Read(label) == null) return false;
            }
            File.Delete(file); // moved, already moved, or damaged beyond use
            return true;
        }

        private static string Decrypt(byte[] raw, byte[] key)
        {
            const int start = HeaderSize + NonceSize + TagSize;
            if (raw.Length < start) return null;
            try
            {
                var plain = new byte[raw.Length - start];
                using var gcm = new AesGcm(key, TagSize);
                gcm.Decrypt(raw.AsSpan(HeaderSize, NonceSize), raw.AsSpan(start), raw.AsSpan(HeaderSize + NonceSize, TagSize), plain);
                return Encoding.UTF8.GetString(plain);
            }
            catch (CryptographicException)
            {
                return null;
            }
        }

        private static bool IsJson(string text)
        {
            if (text == null) return false;
            try
            {
                using JsonDocument _ = JsonDocument.Parse(text);
                return true;
            }
            catch (JsonException)
            {
                return false;
            }
        }
    }
}
