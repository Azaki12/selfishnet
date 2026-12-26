using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using NetControl.Updates;
using Xunit;

namespace NetControl.Tests
{
    public class UpdateTests : IDisposable
    {
        private static readonly Version V110 = new(1, 1, 0);
        private readonly string _dir = Directory.CreateTempSubdirectory("nc-tests-").FullName;

        public void Dispose() => Directory.Delete(_dir, true);

        private AppSettingsStore Settings() => new(new PrivateStore(_dir, "test"));

        private string At(string name) => Path.Combine(_dir, name);

        /// <summary>Stands in for GitHub: known URLs answer, everything else is 404.</summary>
        private class FakeGitHub : HttpMessageHandler
        {
            public readonly Dictionary<string, byte[]> Files = new();
            public readonly List<HttpRequestMessage> Requests = new();

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                Requests.Add(request);
                return Task.FromResult(Files.TryGetValue(request.RequestUri.ToString(), out byte[] body)
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }
                    : new HttpResponseMessage(HttpStatusCode.NotFound));
            }
        }

        private const string Api = "https://api.github.com/repos/Azaki12/selfishnet/releases/latest";
        private const string Files = "https://github.com/Azaki12/selfishnet/releases/download/v1.1.0/";

        private static byte[] Zip(params (string name, string content)[] entries)
        {
            using var buffer = new MemoryStream();
            using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
                foreach ((string name, string content) in entries)
                    using (Stream s = zip.CreateEntry(name).Open()) s.Write(Encoding.UTF8.GetBytes(content));
            return buffer.ToArray();
        }

        private static byte[] TarGz(params TarEntry[] entries)
        {
            using var buffer = new MemoryStream();
            using (var gz = new GZipStream(buffer, CompressionMode.Compress, true))
            using (var tar = new TarWriter(gz))
                foreach (TarEntry e in entries) tar.WriteEntry(e);
            return buffer.ToArray();
        }

        private static TarEntry TarFile(string name, string content) =>
            new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content)) };

        private const string Tagged = "https://api.github.com/repos/Azaki12/selfishnet/releases/tags/v1.1.0";

        private static string Sha(byte[] data) => "\"sha256:" + Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant() + "\"";

        /// <param name="digest">GitHub's fingerprint of the file, as JSON; the right one by default.</param>
        private static FakeGitHub Release(string rid, byte[] archive, string digest = null, string listedName = null)
        {
            string name = UpdateClient.AssetName(V110, rid);
            string json = $"{{\"assets\":[{{\"name\":\"other.zip\",\"digest\":\"sha256:{new string('1', 64)}\"}}," +
                $"{{\"name\":\"{listedName ?? name}\",\"digest\":{digest ?? Sha(archive)}}}]}}";
            return new FakeGitHub { Files = { [Files + name] = archive, [Tagged] = Encoding.UTF8.GetBytes(json) } };
        }

        // ── Versions ──

        [Theory]
        [InlineData("v1.2.3", "1.2.3")]
        [InlineData("1.2.3", "1.2.3")]
        [InlineData("1.2.3+abc123", "1.2.3")]
        [InlineData("v1.2.3-beta", null)]
        [InlineData("v1.2", null)]
        [InlineData("v1.2.3/../../evil", null)]
        [InlineData("v99999999999.0.0", null)]
        [InlineData("", null)]
        [InlineData(null, null)]
        public void Version_ParsesOnlyPlainReleases(string text, string expected)
        {
            Assert.Equal(expected != null, AppVersion.TryParse(text, out Version v));
            Assert.Equal(expected, v?.ToString());
        }

        [Fact]
        public void OwnVersion_ComesFromTheBuild_WithThreeParts() =>
            Assert.Equal(3, AppVersion.Current.ToString().Split('.').Length);

        // ── Checking ──

        [Fact]
        public async Task Latest_ReadsTheTag_AndSendsNothingPersonal()
        {
            var hub = new FakeGitHub { Files = { [Api] = Encoding.UTF8.GetBytes("{\"tag_name\":\"v1.1.0\",\"body\":\"x\"}") } };
            Assert.Equal(V110, await new UpdateClient(hub).GetLatestAsync());
            HttpRequestMessage sent = Assert.Single(hub.Requests);
            Assert.Equal("NetControl", sent.Headers.UserAgent.ToString());
            Assert.Equal(new[] { "Accept", "User-Agent" }, sent.Headers.Select(h => h.Key).OrderBy(k => k));
        }

        [Theory]
        [InlineData("{\"tag_name\":\"nightly\"}")]
        [InlineData("{}")]
        [InlineData("[]")]
        [InlineData("<html>login to the hotel wifi</html>")]
        public async Task Latest_UnusableAnswer_IsAnUpdateError(string body)
        {
            var hub = new FakeGitHub { Files = { [Api] = Encoding.UTF8.GetBytes(body) } };
            await Assert.ThrowsAsync<UpdateException>(() => new UpdateClient(hub).GetLatestAsync());
        }

        [Fact]
        public async Task Latest_ServerError_IsAnUpdateError() =>
            await Assert.ThrowsAsync<UpdateException>(() => new UpdateClient(new FakeGitHub()).GetLatestAsync());

        // ── Downloading ──

        [Fact]
        public async Task Download_Windows_ExtractsOnlyTheApp()
        {
            FakeGitHub hub = Release("win-x64", Zip(("../evil.exe", "bad"), ("NetControl.exe", "new app")));
            var seen = new List<double>();
            await new UpdateClient(hub).DownloadAsync(V110, "win-x64", At("new.exe"), seen.Add);
            Assert.Equal("new app", File.ReadAllText(At("new.exe")));
            Assert.Equal(new[] { At("new.exe") }, Directory.GetFiles(_dir)); // no archive left behind
            Assert.Equal(1, seen[^1]);
        }

        [Fact]
        public async Task Download_Linux_ExtractsTheApp()
        {
            FakeGitHub hub = Release("linux-x64", TarGz(TarFile("./netcontrol.desktop", "[Desktop Entry]"), TarFile("./NetControl", "new app")));
            await new UpdateClient(hub).DownloadAsync(V110, "linux-x64", At("new"), null);
            Assert.Equal("new app", File.ReadAllText(At("new")));
            if (!OperatingSystem.IsWindows()) Assert.True(File.GetUnixFileMode(At("new")).HasFlag(UnixFileMode.UserExecute));
        }

        [Fact]
        public async Task Download_LinkInsteadOfTheApp_IsRefused()
        {
            var link = new PaxTarEntry(TarEntryType.SymbolicLink, "./NetControl") { LinkName = "/etc/passwd" };
            await RefusedAsync(Release("linux-x64", TarGz(link)), "linux-x64");
        }

        [Fact]
        public async Task Download_WrongChecksum_IsRefused()
        {
            string wrong = $"\"sha256:{new string('0', 64)}\"";
            await RefusedAsync(Release("win-x64", Zip(("NetControl.exe", "tampered")), wrong), "win-x64");
        }

        [Theory]
        [InlineData("null")]
        [InlineData("\"\"")]
        [InlineData("\"sha256:\"")]
        [InlineData("\"md5:d41d8cd98f00b204e9800998ecf8427e\"")]
        [InlineData("5")]
        public async Task Download_WithoutAUsableFingerprint_IsRefused(string digest) =>
            await RefusedAsync(Release("win-x64", Zip(("NetControl.exe", "x")), digest), "win-x64");

        [Fact]
        public async Task Download_NoBuildForThisSystem_IsRefused() =>
            await RefusedAsync(Release("win-x64", Zip(("NetControl.exe", "x")), listedName: "something-else.zip"), "win-x64");

        [Fact]
        public async Task Download_ArchiveWithoutTheApp_IsRefused() =>
            await RefusedAsync(Release("win-x64", Zip(("readme.txt", "x"))), "win-x64");

        private async Task RefusedAsync(FakeGitHub hub, string rid)
        {
            await Assert.ThrowsAsync<UpdateException>(() => new UpdateClient(hub).DownloadAsync(V110, rid, At("new"), null));
            Assert.Empty(Directory.GetFiles(_dir));
        }

        // ── Swapping the file ──

        [Theory]
        [InlineData("NetControl.exe", "NetControl.previous.exe")]
        [InlineData("NetControl", "NetControl.previous")]
        public void Swap_KeepsThePreviousVersion_AndCanBeUndone(string app, string previous)
        {
            File.WriteAllText(At(app), "old");
            File.WriteAllText(At("staged"), "new");
            File.WriteAllText(At(previous), "older");
            var swap = new FileSwap(At(app));

            swap.Apply(At("staged"));
            Assert.Equal("new", File.ReadAllText(At(app)));
            Assert.Equal("old", File.ReadAllText(At(previous)));

            swap.Undo();
            Assert.Equal("old", File.ReadAllText(At(app)));
            Assert.Single(Directory.GetFiles(_dir));
        }

        [Fact]
        public void Swap_ThatFails_LeavesTheAppInPlace()
        {
            File.WriteAllText(At("NetControl.exe"), "old");
            Assert.ThrowsAny<IOException>(() => new FileSwap(At("NetControl.exe")).Apply(At("missing")));
            Assert.Equal("old", File.ReadAllText(At("NetControl.exe")));
        }

        // ── Choosing how to update ──

        [Theory]
        // os, singleFile, root, underSystemd, helper → method
        [InlineData("windows", true, true, false, false, UpdateMethod.ReplaceFile)]
        [InlineData("windows", true, false, false, false, UpdateMethod.ReplaceFile)]
        [InlineData("windows", false, true, false, false, UpdateMethod.OpenPage)] // developer build
        [InlineData("linux", true, true, false, false, UpdateMethod.ReplaceFile)]
        [InlineData("linux", true, false, false, false, UpdateMethod.OpenPage)]   // setcap would be lost
        [InlineData("linux", true, false, true, true, UpdateMethod.SystemHelper)]
        [InlineData("linux", true, false, true, false, UpdateMethod.OpenPage)]    // older Pi install
        [InlineData("linux", true, true, true, false, UpdateMethod.OpenPage)]     // systemd would race the restart
        [InlineData("osx", true, true, false, false, UpdateMethod.OpenPage)]
        public void Method_FitsTheInstall(string os, bool single, bool root, bool systemd, bool helper, UpdateMethod expected) =>
            Assert.Equal(expected, UpdateInstaller.Choose(os, single, root, systemd, helper));

        [Fact]
        public void CheckForUpdates_IsOnByDefault_RememberedAndKeepsOtherOptions()
        {
            Assert.True(Settings().CheckForUpdates);
            Settings().MonitorAllDevices = true;
            Assert.True(Settings().CheckForUpdates); // files from before this option
            Settings().CheckForUpdates = false;
            Assert.False(Settings().CheckForUpdates);
            Assert.True(Settings().MonitorAllDevices);
            Assert.DoesNotContain("CheckForUpdates", Encoding.UTF8.GetString(Directory.GetFiles(_dir).SelectMany(File.ReadAllBytes).ToArray()));
        }
    }
}
