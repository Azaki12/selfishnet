using System;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace NetControl.Updates
{
    /// <summary>
    /// Finds and downloads releases of this app on GitHub. Only the version number is taken from
    /// GitHub's answer; every URL is built here, so an answer can't point the app somewhere else.
    /// </summary>
    public class UpdateClient
    {
        private const string Repository = "Azaki12/selfishnet";
        private const long MaxArchiveBytes = 300L << 20;
        private const long MaxAppBytes = 600L << 20;
        private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(30);

        private readonly HttpClient _http;

        public UpdateClient(HttpMessageHandler handler = null)
        {
            _http = handler == null ? new HttpClient() : new HttpClient(handler);
            _http.Timeout = StallTimeout; // covers up to the response headers; reads have their own limit
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("NetControl"); // GitHub requires one; keep it generic
        }

        public static string PageUrl(Version version) => $"https://github.com/{Repository}/releases/tag/v{version}";

        /// <summary>Must match the names written by .github/workflows/release.yml.</summary>
        public static string AssetName(Version version, string rid) =>
            $"NetControl-v{version}-{rid}" + (rid.StartsWith("win-") ? ".zip" : ".tar.gz");

        private static string FileUrl(Version version, string name) =>
            $"https://github.com/{Repository}/releases/download/v{version}/{name}";

        public async Task<Version> GetLatestAsync(CancellationToken ct = default)
        {
            using JsonDocument release = await GetReleaseAsync("latest", ct);
            return AppVersion.TryParse(Text(release.RootElement, "tag_name"), out Version version) ? version : throw Unreadable();
        }

        private async Task<JsonDocument> GetReleaseAsync(string which, CancellationToken ct)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repository}/releases/{which}");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            string json = await GuardAsync(async () =>
            {
                using HttpResponseMessage response = await _http.SendAsync(request, ct);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadAsStringAsync(ct);
            }, ct);
            try
            {
                return JsonDocument.Parse(json);
            }
            catch (JsonException ex)
            {
                throw Unreadable(ex);
            }
        }

        private static UpdateException Unreadable(Exception inner = null) => new("GitHub's answer couldn't be read. Try again later.", inner);

        private static string Text(JsonElement item, string name) =>
            item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;

        /// <summary>The SHA-256 that GitHub itself calculated when the file was uploaded.</summary>
        private async Task<string> GetFingerprintAsync(Version version, string rid, CancellationToken ct)
        {
            using JsonDocument release = await GetReleaseAsync($"tags/v{version}", ct);
            if (release.RootElement.ValueKind != JsonValueKind.Object
                || !release.RootElement.TryGetProperty("assets", out JsonElement assets) || assets.ValueKind != JsonValueKind.Array)
                throw Unreadable();

            string name = AssetName(version, rid);
            JsonElement file = assets.EnumerateArray().FirstOrDefault(a => Text(a, "name") == name);
            if (file.ValueKind == JsonValueKind.Undefined) throw new UpdateException($"This release has no build for {rid}.");

            const string prefix = "sha256:";
            string digest = Text(file, "digest");
            if (digest?.Length != prefix.Length + 64 || !digest.StartsWith(prefix, StringComparison.Ordinal))
                throw new UpdateException("GitHub has no fingerprint for this download, so it can't be checked. Try again later.");
            return digest[prefix.Length..];
        }

        /// <summary>
        /// Downloads the build for <paramref name="rid"/>, checks it against GitHub's fingerprint and
        /// writes the app itself to <paramref name="destination"/>. Leaves nothing behind on failure.
        /// </summary>
        public async Task DownloadAsync(Version version, string rid, string destination, Action<double> progress, CancellationToken ct = default)
        {
            string expected = await GetFingerprintAsync(version, rid, ct);
            string archivePath = destination + ".download";
            try
            {
                // Stays open from download to extraction, so what is checked is what is unpacked.
                await using var archive = new FileStream(archivePath, FileMode.Create, FileAccess.ReadWrite, FileShare.None,
                    81920, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
                await GuardAsync(async () => { await FetchAsync(FileUrl(version, AssetName(version, rid)), archive, progress, ct); return true; }, ct);

                archive.Position = 0;
                string actual = Convert.ToHexString(await SHA256.HashDataAsync(archive, ct));
                if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
                    throw new UpdateException("The download was damaged, so it wasn't installed. Try again.");

                archive.Position = 0;
                await Task.Run(() => Extract(archive, rid, destination), ct);
            }
            catch (Exception ex)
            {
                File.Delete(destination);
                if (ex is InvalidDataException or EndOfStreamException or FormatException)
                    throw new UpdateException("The downloaded file couldn't be unpacked.", ex);
                throw;
            }
        }

        private async Task FetchAsync(string url, Stream target, Action<double> progress, CancellationToken ct)
        {
            using HttpResponseMessage response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            long? total = response.Content.Headers.ContentLength;
            await using Stream body = await response.Content.ReadAsStreamAsync(ct);

            using var stalled = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var buffer = new byte[81920];
            long done = 0;
            while (true)
            {
                stalled.CancelAfter(StallTimeout);
                int read = await body.ReadAsync(buffer, stalled.Token);
                if (read == 0) break;
                done += read;
                if (done > MaxArchiveBytes) throw new UpdateException("The download is larger than expected, so it wasn't installed.");
                await target.WriteAsync(buffer.AsMemory(0, read), ct);
                if (total > 0) progress?.Invoke(Math.Min(1, (double)done / total.Value));
            }
        }

        /// <summary>Unpacks just the app, by exact name, so nothing else in an archive can be written.</summary>
        private static void Extract(Stream archive, string rid, string destination)
        {
            if (rid.StartsWith("win-"))
            {
                using var zip = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true);
                ZipArchiveEntry entry = zip.GetEntry("NetControl.exe");
                if (entry != null)
                {
                    using Stream content = entry.Open();
                    WriteApp(content, destination);
                    return;
                }
            }
            else
            {
                using var gz = new GZipStream(archive, CompressionMode.Decompress, leaveOpen: true);
                using var tar = new TarReader(gz);
                while (tar.GetNextEntry() is { } entry)
                {
                    if (entry.Name is not ("./NetControl" or "NetControl")) continue;
                    if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) || entry.DataStream == null) break;
                    WriteApp(entry.DataStream, destination);
                    return;
                }
            }
            throw new UpdateException("The download doesn't contain the app.");
        }

        private static void WriteApp(Stream content, string destination)
        {
            var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                    | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
            using var file = new FileStream(destination, options);
            var buffer = new byte[81920];
            long done = 0;
            int read;
            while ((read = content.Read(buffer)) > 0)
            {
                if ((done += read) > MaxAppBytes) throw new UpdateException("The download is larger than expected, so it wasn't installed.");
                file.Write(buffer, 0, read);
            }
            file.Flush(flushToDisk: true);
        }

        private static async Task<T> GuardAsync<T>(Func<Task<T>> call, CancellationToken ct)
        {
            try
            {
                return await call();
            }
            catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested)
                || ex is IOException { InnerException: System.Net.Sockets.SocketException })
            {
                throw new UpdateException("Couldn't reach GitHub. Check the internet connection and try again.", ex);
            }
        }
    }
}
