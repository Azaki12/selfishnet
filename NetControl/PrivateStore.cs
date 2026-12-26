using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace NetControl
{
    /// <summary>
    /// The only place that reads and writes the app's own files. Contents are encrypted with
    /// AES-256-GCM, and names are anonymous, so neither the folder nor the files show which app they
    /// belong to or what they hold.
    ///
    /// Names are derived from this device, this user and a purpose label: stable here, different
    /// everywhere else. That stops programs that look for a known path. It doesn't stop one that runs
    /// as the same user and knows this code; nothing stored without a password can.
    ///
    /// The data key is sealed with DPAPI for the current user on Windows, and readable only by the
    /// owner elsewhere. Anything damaged, copied from elsewhere or not encrypted reads as "nothing".
    /// Never put a path or an exception message (it may contain one) in a log.
    /// </summary>
    public class PrivateStore
    {
        private const int NonceSize = 12;
        private const int TagSize = 16;
        private const int KeySize = 32;
        private const string KeyLabel = "key";

        // Every store shares one key; two of them must not both create it.
        private static readonly object KeyLock = new();

        private readonly string _folder;
        private readonly string _identity;

        /// <param name="identity">Device and user the names are derived from; the current ones by default.</param>
        public PrivateStore(string folder, string identity = null)
        {
            _folder = folder;
            _identity = identity ?? CurrentIdentity();
        }

        /// <summary>This user's store, with data from older versions moved into it.</summary>
        public static PrivateStore Open()
        {
            var store = new PrivateStore(DefaultFolder());
            OldStorage.MoveInto(store, OldStorage.DefaultFolder);
            return store;
        }

        /// <summary>The saved JSON, or null when there is none that can be trusted. Throws if it exists but can't be read right now.</summary>
        public string Read(string label)
        {
            string path = PathOf(label);
            if (!File.Exists(path)) return null;
            byte[] raw = File.ReadAllBytes(path);
            byte[] key = LoadKey();
            if (key == null || raw.Length < NonceSize + TagSize) return null;

            var plain = new byte[raw.Length - NonceSize - TagSize];
            try
            {
                using var gcm = new AesGcm(key, TagSize);
                gcm.Decrypt(raw.AsSpan(0, NonceSize), raw.AsSpan(NonceSize + TagSize), raw.AsSpan(NonceSize, TagSize), plain,
                    Encoding.UTF8.GetBytes(label)); // bound to its label, so files can't be swapped
                using JsonDocument payload = JsonDocument.Parse(plain);
                return payload.RootElement.GetProperty("v").GetInt32() == 1 ? payload.RootElement.GetProperty("d").GetRawText() : null;
            }
            catch (Exception ex) when (ex is CryptographicException or JsonException or KeyNotFoundException or InvalidOperationException)
            {
                return null;
            }
        }

        public void Write(string label, string json)
        {
            // The format version is inside the encrypted part: a readable one would be a signature.
            byte[] plain = Encoding.UTF8.GetBytes($"{{\"v\":1,\"d\":{json}}}");
            var raw = new byte[NonceSize + TagSize + plain.Length];
            RandomNumberGenerator.Fill(raw.AsSpan(0, NonceSize));
            using (var gcm = new AesGcm(GetOrCreateKey(), TagSize))
                gcm.Encrypt(raw.AsSpan(0, NonceSize), plain, raw.AsSpan(NonceSize + TagSize), raw.AsSpan(NonceSize, TagSize), Encoding.UTF8.GetBytes(label));
            WriteFile(PathOf(label), raw);
        }

        public void Delete(string label) => File.Delete(PathOf(label));

        public bool Has(string label) => File.Exists(PathOf(label));

        /// <summary>When something was last saved under the label (a very old date if never).</summary>
        public DateTime SavedAt(string label) => File.GetLastWriteTimeUtc(PathOf(label));

        /// <summary>Which of the labels have something saved. Names can't be turned back into labels, so callers offer candidates.</summary>
        public IEnumerable<T> Existing<T>(IEnumerable<T> candidates, Func<T, string> labelOf)
        {
            if (!Directory.Exists(_folder)) return Array.Empty<T>();
            HashSet<string> names = Directory.EnumerateFiles(_folder).Select(Path.GetFileName).ToHashSet();
            return names.Count == 0 ? Array.Empty<T>() : candidates.Where(c => names.Contains(NameFor(_identity, labelOf(c)))).ToArray();
        }

        // ── Names ──

        /// <summary>A GUID-shaped name, like hundreds of others in the same place.</summary>
        public static string NameFor(string identity, string label)
        {
            // The app's name only goes into the hash, to keep apart from other apps using the same method.
            byte[] hash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(identity), Encoding.UTF8.GetBytes("NetControl|" + label));
            return new Guid(hash.AsSpan(0, 16)).ToString("B");
        }

        public static string DefaultFolder() => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
            NameFor(CurrentIdentity(), "folder"));

        private string PathOf(string label) => Path.Combine(_folder, NameFor(_identity, label));

        private static string CurrentIdentity()
        {
            if (OperatingSystem.IsWindows())
            {
                using RegistryKey machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using RegistryKey crypto = machine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
                using WindowsIdentity user = WindowsIdentity.GetCurrent();
                return $"{crypto?.GetValue("MachineGuid") ?? Environment.MachineName}|{user.User?.Value}";
            }
            // The home folder rather than the account, so "sudo -E" keeps using the same data.
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return $"{UnixMachineId() ?? Environment.MachineName}|{home}";
        }

        private static string UnixMachineId()
        {
            if (OperatingSystem.IsMacOS())
            {
                var id = new byte[16];
                var wait = new long[2];
                return gethostuuid(id, wait) == 0 ? Convert.ToHexString(id) : null;
            }
            return new[] { "/etc/machine-id", "/var/lib/dbus/machine-id" }
                .Where(File.Exists).Select(f => File.ReadAllText(f).Trim()).FirstOrDefault(id => id.Length > 0);
        }

        [DllImport("libc")]
        private static extern int gethostuuid(byte[] id, long[] wait);

        // ── Key ──

        private byte[] GetOrCreateKey()
        {
            lock (KeyLock)
            {
                byte[] key = LoadKey();
                if (key != null) return key;

                // Keep an unusable key instead of overwriting it: older files depend on it.
                if (Has(KeyLabel)) File.Move(PathOf(KeyLabel), PathOf("unusable key"), overwrite: true);

                key = RandomNumberGenerator.GetBytes(KeySize);
                WriteFile(PathOf(KeyLabel), OperatingSystem.IsWindows() ? Dpapi.Protect(key) : key);
                return key;
            }
        }

        private byte[] LoadKey() => ReadKey(PathOf(KeyLabel));

        /// <summary>The key in a file, or null when there is none or it was sealed for someone else.</summary>
        internal static byte[] ReadKey(string path)
        {
            if (!File.Exists(path)) return null;
            byte[] stored = File.ReadAllBytes(path);
            try
            {
                byte[] key = OperatingSystem.IsWindows() ? Dpapi.Unprotect(stored) : stored;
                return key.Length == KeySize ? key : null;
            }
            catch (CryptographicException)
            {
                return null;
            }
        }

        // ── Files ──

        /// <summary>
        /// Writes a temp file, then renames it over the old one. The temp file is owner-only from the
        /// start and flushed first, so a power cut can't leave an empty file behind.
        /// </summary>
        private void WriteFile(string path, byte[] bytes)
        {
            const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(_folder);
            else Directory.CreateDirectory(_folder, ownerOnly | UnixFileMode.UserExecute);

            string temp = path + "~";
            File.Delete(temp); // a leftover one could have wider permissions
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = ownerOnly;
            using (var stream = new FileStream(temp, options))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
    }
}
