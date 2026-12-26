using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using System;
using System.Diagnostics;
using System.Threading.Tasks;

namespace NetControl.Updates
{
    /// <summary>
    /// The bar that offers a new release. Looks for one at launch and once a day, and stays hidden
    /// until there is something to offer.
    /// </summary>
    public partial class UpdateBanner : UserControl
    {
        private static readonly TimeSpan CheckEvery = TimeSpan.FromDays(1);

        private AppSettingsStore _settings;
        private Func<Task<Version>> _getLatest;
        private Func<Version, Action<double>, Task> _install;
        private UpdateMethod _method;

        private DispatcherTimer _timer;
        private DateTime _lastChecked;
        private Version _offered;
        private bool _installing;

        public UpdateBanner()
        {
            InitializeComponent();
        }

        /// <summary>The new version is in place; the app should quit so it can take over.</summary>
        public event Action RestartRequested;

        public void Attach(AppSettingsStore settings, Func<Task<Version>> getLatest, UpdateMethod method,
            Func<Version, Action<double>, Task> install)
        {
            _settings = settings;
            _getLatest = getLatest;
            _method = method;
            _install = install;
        }

        /// <summary>Starts the automatic checks: now, then daily (retrying hourly while GitHub is unreachable).</summary>
        public void StartChecking()
        {
            _timer = new DispatcherTimer { Interval = TimeSpan.FromHours(1) };
            _timer.Tick += (s, e) => CheckIfDue();
            _timer.Start();
            CheckIfDue();
        }

        private async void CheckIfDue()
        {
            if (!_settings.CheckForUpdates || DateTime.UtcNow - _lastChecked < CheckEvery) return;
            string result = await CheckAsync();
            Console.WriteLine($"[UPDATE] {result}");
        }

        /// <summary>Looks for a newer release, shows the bar if there is one, and describes the outcome.</summary>
        public async Task<string> CheckAsync()
        {
            if (_installing) return "An update is being installed.";
            try
            {
                Version latest = await _getLatest();
                _lastChecked = DateTime.UtcNow;
                if (latest <= AppVersion.Current) return "You have the latest version.";
                if (!_installing) Offer(latest);
                return $"Version {latest} is available.";
            }
            catch (UpdateException ex)
            {
                return ex.Message;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[UPDATE] Check failed: {ex}");
                return "Couldn't check for updates.";
            }
        }

        private void Offer(Version version)
        {
            _offered = version;
            TitleText.Text = $"Version {version} is available";
            DetailText.Text = _method == UpdateMethod.OpenPage
                ? $"You have {AppVersion.Current}. This copy can't update itself, so download the new version."
                : $"You have {AppVersion.Current}. NetControl will restart, and limits and blocks pause for a moment.";
            UpdateButton.Content = _method == UpdateMethod.OpenPage ? "Download" : "Update";
            NotesButton.IsVisible = _method != UpdateMethod.OpenPage; // the same page as Download
            Progress.IsVisible = false;
            Buttons.IsVisible = true;
            IsVisible = true;
        }

        private async void OnUpdateClick(object sender, RoutedEventArgs e)
        {
            if (_installing) return;
            if (_method == UpdateMethod.OpenPage)
            {
                OpenPage();
                return;
            }

            _installing = true;
            Buttons.IsVisible = false;
            Progress.Value = 0;
            Progress.IsIndeterminate = _method == UpdateMethod.SystemHelper; // it doesn't report progress
            Progress.IsVisible = true;
            TitleText.Text = $"Updating to version {_offered}…";
            DetailText.Text = _method == UpdateMethod.SystemHelper
                ? "NetControl keeps running and restarts by itself when the update is ready."
                : "Downloading. NetControl keeps running until the update is ready.";
            try
            {
                double shown = 0;
                await _install(_offered, done =>
                {
                    if (done < 1 && done - shown < 0.01) return;
                    shown = done;
                    Dispatcher.UIThread.Post(() =>
                    {
                        Progress.Value = done;
                        if (done >= 1) DetailText.Text = "Checking the download…";
                    });
                });
                DetailText.Text = "Restarting…";
                RestartRequested?.Invoke();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[UPDATE] {ex}");
                TitleText.Text = $"Version {_offered} wasn't installed";
                DetailText.Text = ex is UpdateException ? ex.Message : $"Something went wrong: {ex.Message}";
                UpdateButton.Content = "Try again";
                Progress.IsVisible = false;
                Buttons.IsVisible = true;
                _installing = false;
            }
        }

        private void OnLaterClick(object sender, RoutedEventArgs e) => IsVisible = false;

        private void OnNotesClick(object sender, RoutedEventArgs e) => OpenPage();

        private void OpenPage()
        {
            string url = UpdateClient.PageUrl(_offered);
            try
            {
                // On Windows, Explorer opens the browser as the normal user even though this app is elevated.
                string opener = OperatingSystem.IsWindows() ? "explorer.exe" : OperatingSystem.IsMacOS() ? "open" : "xdg-open";
                using Process _ = Process.Start(new ProcessStartInfo(opener, url) { UseShellExecute = false });
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[UPDATE] Couldn't open a browser: {ex.Message}");
                DetailText.Text = $"Open this page in a browser: {url}";
            }
        }
    }
}
