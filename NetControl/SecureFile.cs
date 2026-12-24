using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace NetControl
{
    /// <summary>
    /// Reads and writes small app files encrypted at rest with AES-256-GCM.
    ///
    /// The random 256-bit data key is protected per platform with the strongest
    /// mechanism available without an extra dependency:
    ///   • Windows  — DPAPI (current user, <c>CRYPTPROTECT_UI_FORBIDDEN</c>, app entropy)
    ///                seals the key, via a direct crypt32.dll P/Invoke (no NuGet package).
    ///   • Linux/macOS — the key file is restricted to the owner (chmod 600). There is no
    ///                in-box OS keyring in .NET, so this is weaker than DPAPI; it still keeps
    ///                the key off other local users and out of backups that honor permissions.
    ///
    /// Files begin with a 4-byte magic + implicit version ("NCS1") so legacy plaintext can be
    /// detected and migrated. Decryption failures fail closed (treated as "no data"); the
    /// store never falls back to writing plaintext.
    /// </summary>
    internal static class SecureFile
    {
        private static readonly byte[] Magic = { 0x4E, 0x43, 0x53, 0x31 }; // "NCS1"
        private const int NonceSize = 12;   // 96-bit GCM nonce
        private const int TagSize = 16;     // 128-bit GCM auth tag
        private const int KeySize = 32;     // AES-256

        // App-specific secondary entropy for DPAPI. Not a secret by itself; it ties the
        // sealed key to this app so another DPAPI consumer for the same user can't unseal it.
        private static readonly byte[] DpapiEntropy =
            Encoding.UTF8.GetBytes("NetControl.DeviceSettings.v1");

        /// <summary>
        /// Returns the decrypted UTF-8 text of <paramref name="path"/>, or null when the file
        /// is absent or cannot be decrypted. Sets <paramref name="legacyPlaintext"/> true when
        /// the file had no header and was read as plaintext — the caller should re-save it so
        /// it becomes encrypted. A file or key that merely cannot be read right now (locked,
        /// no permission) throws instead, so callers never mistake it for "no data".
        /// </summary>
        public static string ReadAllText(string path, string keyPath, out bool legacyPlaintext)
        {
            legacyPlaintext = false;
            if (!File.Exists(path)) return null;

            byte[] raw = File.ReadAllBytes(path);

            if (!HasMagic(raw))
            {
                // Plaintext written before encryption existed — read once, caller re-saves sealed.
                legacyPlaintext = true;
                return Encoding.UTF8.GetString(raw);
            }

            byte[] key = LoadKey(keyPath);
            if (key == null) return null; // key missing or unusable → cannot decrypt, fail closed

            try
            {
                int offset = Magic.Length;
                if (raw.Length < offset + NonceSize + TagSize) return null;

                var nonce = new byte[NonceSize];
                var tag = new byte[TagSize];
                Buffer.BlockCopy(raw, offset, nonce, 0, NonceSize); offset += NonceSize;
                Buffer.BlockCopy(raw, offset, tag, 0, TagSize); offset += TagSize;

                int ctLen = raw.Length - offset;
                var cipher = new byte[ctLen];
                Buffer.BlockCopy(raw, offset, cipher, 0, ctLen);

                var plain = new byte[ctLen];
                using var gcm = new AesGcm(key, TagSize);
                gcm.Decrypt(nonce, cipher, tag, plain); // throws on tamper / wrong key
                return Encoding.UTF8.GetString(plain);
            }
            catch (CryptographicException)
            {
                // Wrong user, tampered, truncated or foreign file → treat as empty.
                return null;
            }
        }

        /// <summary>Encrypts <paramref name="text"/> and writes it to <paramref name="path"/> atomically.</summary>
        public static void WriteAllText(string path, string keyPath, string text)
        {
            byte[] key = GetOrCreateKey(keyPath);
            byte[] plain = Encoding.UTF8.GetBytes(text ?? string.Empty);

            var nonce = new byte[NonceSize];
            RandomNumberGenerator.Fill(nonce); // fresh nonce for every write
            var cipher = new byte[plain.Length];
            var tag = new byte[TagSize];
            using (var gcm = new AesGcm(key, TagSize))
            {
                gcm.Encrypt(nonce, plain, cipher, tag);
            }

            byte[] outBytes = new byte[Magic.Length + NonceSize + TagSize + cipher.Length];
            int o = 0;
            Buffer.BlockCopy(Magic, 0, outBytes, o, Magic.Length); o += Magic.Length;
            Buffer.BlockCopy(nonce, 0, outBytes, o, NonceSize); o += NonceSize;
            Buffer.BlockCopy(tag, 0, outBytes, o, TagSize); o += TagSize;
            Buffer.BlockCopy(cipher, 0, outBytes, o, cipher.Length);

            WriteFileAtomic(path, outBytes);
        }

        private static bool HasMagic(byte[] raw)
        {
            if (raw.Length < Magic.Length) return false;
            for (int i = 0; i < Magic.Length; i++)
                if (raw[i] != Magic[i]) return false;
            return true;
        }

        // ── Key management ──

        // Every store shares one key file; two of them must not both create it.
        private static readonly object KeyLock = new();

        private static byte[] GetOrCreateKey(string keyPath)
        {
            lock (KeyLock)
            {
                byte[] existing = LoadKey(keyPath);
                if (existing != null) return existing;

                // Keep an unusable key instead of overwriting it: older files depend on it.
                if (File.Exists(keyPath)) File.Move(keyPath, keyPath + ".unusable", overwrite: true);

                var key = new byte[KeySize];
                RandomNumberGenerator.Fill(key);
                StoreKey(keyPath, key);
                return key;
            }
        }

        private static byte[] LoadKey(string keyPath)
        {
            if (!File.Exists(keyPath)) return null;
            byte[] stored = File.ReadAllBytes(keyPath);
            try
            {
                byte[] key = OperatingSystem.IsWindows() ? DpapiUnprotect(stored) : stored;
                return key.Length == KeySize ? key : null;
            }
            catch (CryptographicException)
            {
                return null; // sealed for another user, corrupt, etc.
            }
        }

        private static void StoreKey(string keyPath, byte[] key)
        {
            byte[] toStore = OperatingSystem.IsWindows() ? DpapiProtect(key) : key;
            WriteFileAtomic(keyPath, toStore);
        }

        /// <summary>
        /// Writes bytes via a temp file + rename. The temp file is owner-only from the moment it
        /// exists and is flushed to disk first, so a power cut cannot leave an empty file behind.
        /// </summary>
        private static void WriteFileAtomic(string path, byte[] bytes)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            string tmp = path + ".tmp";
            var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(tmp, options))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }
            RestrictToOwner(tmp); // covers a leftover temp file created with wider permissions
            File.Move(tmp, path, overwrite: true);
        }

        private static void RestrictToOwner(string path)
        {
            if (OperatingSystem.IsWindows()) return; // DPAPI already binds to the user
            try
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch { /* best effort; not all filesystems support it */ }
        }

        // ── Windows DPAPI (current user) via crypt32.dll — no external package ──

        [StructLayout(LayoutKind.Sequential)]
        private struct DATA_BLOB
        {
            public int cbData;
            public IntPtr pbData;
        }

        private const int CRYPTPROTECT_UI_FORBIDDEN = 0x1;

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CryptProtectData(
            ref DATA_BLOB pDataIn, string szDataDescr, ref DATA_BLOB pOptionalEntropy,
            IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, ref DATA_BLOB pDataOut);

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CryptUnprotectData(
            ref DATA_BLOB pDataIn, IntPtr ppszDataDescr, ref DATA_BLOB pOptionalEntropy,
            IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, ref DATA_BLOB pDataOut);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr hMem);

        private static byte[] DpapiProtect(byte[] data) => DpapiRun(data, protect: true);
        private static byte[] DpapiUnprotect(byte[] data) => DpapiRun(data, protect: false);

        private static byte[] DpapiRun(byte[] data, bool protect)
        {
            var inBlob = new DATA_BLOB();
            var entBlob = new DATA_BLOB();
            var outBlob = new DATA_BLOB();
            try
            {
                inBlob.cbData = data.Length;
                inBlob.pbData = Marshal.AllocHGlobal(Math.Max(data.Length, 1));
                Marshal.Copy(data, 0, inBlob.pbData, data.Length);

                entBlob.cbData = DpapiEntropy.Length;
                entBlob.pbData = Marshal.AllocHGlobal(DpapiEntropy.Length);
                Marshal.Copy(DpapiEntropy, 0, entBlob.pbData, DpapiEntropy.Length);

                bool ok = protect
                    ? CryptProtectData(ref inBlob, "NetControl", ref entBlob, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, ref outBlob)
                    : CryptUnprotectData(ref inBlob, IntPtr.Zero, ref entBlob, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, ref outBlob);

                if (!ok)
                    throw new CryptographicException(Marshal.GetLastWin32Error());

                var result = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
                return result;
            }
            finally
            {
                if (inBlob.pbData != IntPtr.Zero) Marshal.FreeHGlobal(inBlob.pbData);
                if (entBlob.pbData != IntPtr.Zero) Marshal.FreeHGlobal(entBlob.pbData);
                if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
            }
        }
    }
}
