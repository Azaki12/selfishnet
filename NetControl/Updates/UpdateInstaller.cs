using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace NetControl.Updates
{
    public enum UpdateMethod
    {
        /// <summary>Only show where to get the new version.</summary>
        OpenPage,
        /// <summary>Swap this app's own file, then restart.</summary>
        ReplaceFile,
        /// <summary>Ask the root-owned systemd helper (deploy/netcontrol-update.sh) to do it.</summary>
        SystemHelper
    }

    /// <summary>Puts a new app file in place while keeping the old one, and can put it back.</summary>
    public class FileSwap
    {
        private readonly string _app;
        private readonly string _previous;

        public FileSwap(string appPath)
        {
            _app = appPath;
            string ext = Path.GetExtension(appPath).Equals(".exe", StringComparison.OrdinalIgnoreCase) ? Path.GetExtension(appPath) : "";
            _previous = appPath[..^ext.Length] + ".previous" + ext;
        }

        public void Apply(string stagedPath)
        {
            // A running program can be renamed (not overwritten) on Windows, and on Linux too.
            File.Move(_app, _previous, overwrite: true);
            try
            {
                File.Move(stagedPath, _app);
            }
            catch
            {
                Undo();
                throw;
            }
        }

        public void Undo() => File.Move(_previous, _app, overwrite: true);
    }

    /// <summary>Installs a release in the way that fits how this copy of the app was installed.</summary>
    public class UpdateInstaller
    {
        public const string AfterUpdateArg = "--after-update";
        public const string VersionArg = "--version";

        private readonly UpdateClient _client;
        private readonly string _requestFile = Environment.GetEnvironmentVariable("NETCONTROL_UPDATE_REQUEST");
        private readonly string _statusFile = Environment.GetEnvironmentVariable("NETCONTROL_UPDATE_STATUS");

        public UpdateInstaller(UpdateClient client)
        {
            _client = client;
            string os = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsLinux() ? "linux" : "osx";
            Method = Choose(os,
                singleFile: !File.Exists(Path.Combine(AppContext.BaseDirectory, "NetControl.dll")),
                root: !OperatingSystem.IsWindows() && Environment.UserName == "root",
                underSystemd: Environment.GetEnvironmentVariable("INVOCATION_ID") != null,
                hasHelper: !string.IsNullOrEmpty(_requestFile) && !string.IsNullOrEmpty(_statusFile));
        }

        public UpdateMethod Method { get; }

        public static UpdateMethod Choose(string os, bool singleFile, bool root, bool underSystemd, bool hasHelper)
        {
            if (!singleFile) return UpdateMethod.OpenPage; // developer build
            if (os == "windows") return UpdateMethod.ReplaceFile;
            if (os != "linux") return UpdateMethod.OpenPage;
            if (hasHelper) return UpdateMethod.SystemHelper;
            // Without root the network permission sits on the file itself (setcap) and a new file wouldn't have it.
            return root && !underSystemd ? UpdateMethod.ReplaceFile : UpdateMethod.OpenPage;
        }

        /// <summary>
        /// Installs the release. When this returns, the caller must quit: the new version is either
        /// waiting for this one to finish, or about to be started by the system.
        /// </summary>
        public Task InstallAsync(Version version, Action<double> progress) => Method switch
        {
            UpdateMethod.ReplaceFile => ReplaceSelfAsync(version, progress),
            UpdateMethod.SystemHelper => AskHelperAsync(TimeSpan.FromMinutes(31)), // the helper unit is stopped after 30
            _ => throw new UpdateException("This copy can't update itself. Download the new version instead.")
        };

        private async Task ReplaceSelfAsync(Version version, Action<double> progress)
        {
            string app = Environment.ProcessPath;
            // Next to the app: same permissions as the app itself, and the final move is a plain rename.
            string staged = Path.Combine(Path.GetDirectoryName(app), "NetControl.new" + Path.GetExtension(app));
            string rid = (OperatingSystem.IsWindows() ? "win-" : "linux-") + RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
            try
            {
                await _client.DownloadAsync(version, rid, staged, progress);
                await ConfirmRunsAsync(staged, version);

                var swap = new FileSwap(app);
                swap.Apply(staged);
                try
                {
                    var start = new ProcessStartInfo(app) { UseShellExecute = false };
                    start.ArgumentList.Add(AfterUpdateArg);
                    start.ArgumentList.Add(Environment.ProcessId.ToString());
                    using Process _ = Process.Start(start);
                }
                catch
                {
                    swap.Undo();
                    throw;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                TryDelete(staged);
                throw new UpdateException($"Couldn't replace the app file: {ex.Message}", ex);
            }
            catch
            {
                TryDelete(staged);
                throw;
            }
        }

        /// <summary>Starts the new file just to ask its version, so a build that can't run here is never installed.</summary>
        private static async Task ConfirmRunsAsync(string path, Version expected)
        {
            try
            {
                var start = new ProcessStartInfo(path, VersionArg) { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
                using Process process = Process.Start(start);
                using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3)); // first start unpacks itself, and may be virus-scanned
                try
                {
                    string output = await process.StandardOutput.ReadToEndAsync(limit.Token);
                    await process.WaitForExitAsync(limit.Token);
                    if (process.ExitCode == 0 && output.Trim() == expected.ToString()) return;
                }
                catch (OperationCanceledException)
                {
                    process.Kill();
                    await process.WaitForExitAsync();
                }
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                throw new UpdateException("The new version doesn't run on this computer, so it wasn't installed.", ex);
            }
            throw new UpdateException("The new version doesn't run on this computer, so it wasn't installed.");
        }

        /// <summary>
        /// The request only says "update now"; the helper decides what to install by itself. On success
        /// it restarts the service, which ends this process while it waits here.
        /// </summary>
        private async Task AskHelperAsync(TimeSpan timeout)
        {
            DateTime before = File.GetLastWriteTimeUtc(_statusFile); // a fixed old date when missing
            try
            {
                await File.WriteAllTextAsync(_requestFile, "");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new UpdateException($"Couldn't ask the update service: {ex.Message}", ex);
            }

            for (var waited = Stopwatch.StartNew(); waited.Elapsed < timeout; await Task.Delay(1000))
            {
                if (File.GetLastWriteTimeUtc(_statusFile) == before) continue;
                string status = (await File.ReadAllTextAsync(_statusFile)).Trim();
                if (status.Length > 0) throw new UpdateException(status);
            }
            throw new UpdateException("The update service didn't answer. See: journalctl -u netcontrol-update");
        }

        private static void TryDelete(string path)
        {
            try { File.Delete(path); }
            catch (Exception ex) { Console.WriteLine($"[UPDATE] Couldn't remove the downloaded file ({ex.GetType().Name})."); }
        }

        /// <summary>Called by the new version: waits for the old one to restore the network and exit.</summary>
        public static void WaitForPrevious(string[] args)
        {
            int at = Array.IndexOf(args, AfterUpdateArg);
            if (at < 0 || at + 1 >= args.Length || !int.TryParse(args[at + 1], out int pid)) return;
            try
            {
                using Process previous = Process.GetProcessById(pid);
                previous.WaitForExit(60_000);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { } // already gone
        }
    }
}
