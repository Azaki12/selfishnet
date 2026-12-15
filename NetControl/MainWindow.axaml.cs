using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using SharpPcap.LibPcap;
using System;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace NetControl
{
    public partial class MainWindow : Window, INotifyPropertyChanged
    {
        private CArp _engine;
        private IDeviceIdentifierService _identifierService;
        public ObservableCollection<PC> DetectedPCs { get; set; }

        // Per-device persisted preferences (custom name, caps, Limit/Block), keyed by MAC.
        private readonly DeviceSettingsStore _settingsStore = DeviceSettingsStore.CreateDefault();
        private readonly HashSet<PC> _settingsApplied = new();
        private bool _applyingSettings;

        // Compact always-on-top live monitor (single instance).
        private MonitorWindow _monitorWindow;

        // Periodically flushes accumulated per-device data usage to disk.
        private DispatcherTimer _saveTimer;

        // Desired "monitor all" state, re-applied to each new engine on scan.
        private bool _monitorAllDesired;

        // ── Dashboard Metrics Properties ──

        private int _totalDevicesCount = 0;
        public int TotalDevicesCount
        {
            get => _totalDevicesCount;
            set
            {
                if (_totalDevicesCount != value)
                {
                    _totalDevicesCount = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(HasNoDevices));
                    OnPropertyChanged(nameof(HasDevices));
                }
            }
        }

        public bool HasNoDevices => _totalDevicesCount == 0;
        public bool HasDevices => _totalDevicesCount > 0;

        private int _spoofedCount = 0;
        public int SpoofedCount
        {
            get => _spoofedCount;
            set { if (_spoofedCount != value) { _spoofedCount = value; OnPropertyChanged(); } }
        }

        private int _blockedCount = 0;
        public int BlockedCount
        {
            get => _blockedCount;
            set { if (_blockedCount != value) { _blockedCount = value; OnPropertyChanged(); } }
        }

        private string _gatewayIpDisplay = "—";
        public string GatewayIpDisplay
        {
            get => _gatewayIpDisplay;
            set { if (_gatewayIpDisplay != value) { _gatewayIpDisplay = value; OnPropertyChanged(); } }
        }

        // ── Warning & Disclaimer Banner Properties ──

        private bool _isElevationWarningVisible;
        public bool IsElevationWarningVisible
        {
            get => _isElevationWarningVisible;
            set { if (_isElevationWarningVisible != value) { _isElevationWarningVisible = value; OnPropertyChanged(); } }
        }

        private string _elevationGuidance = string.Empty;
        public string ElevationGuidance
        {
            get => _elevationGuidance;
            set { if (_elevationGuidance != value) { _elevationGuidance = value; OnPropertyChanged(); } }
        }

        private bool _isDisclaimerVisible = true;
        public bool IsDisclaimerVisible
        {
            get => _isDisclaimerVisible;
            set { if (_isDisclaimerVisible != value) { _isDisclaimerVisible = value; OnPropertyChanged(); } }
        }

        public MainWindow()
        {
            InitializeComponent();
            DataContext = this;

            // Proactively verify privileges and capabilities
            bool elevated = PrivilegeDetector.IsElevated();
            bool hasCaps = PrivilegeDetector.HasCaptureCapabilities();
            if (!elevated && !hasCaps)
            {
                IsElevationWarningVisible = true;
                ElevationGuidance = PrivilegeDetector.GetElevationGuidance();
            }

            DetectedPCs = new ObservableCollection<PC>();
            DetectedPCs.CollectionChanged += OnDetectedPcsCollectionChanged;

            var listBox = this.FindControl<ListBox>("PcListBox");
            if (listBox != null)
            {
                listBox.ItemsSource = DetectedPCs;
            }

            AppDomain.CurrentDomain.ProcessExit += (s, e) => Cleanup();

            try
            {
                System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += (s, e) =>
                {
                    Dispatcher.UIThread.InvokeAsync(LoadInterfaces);
                };
            }
            catch { }

            LoadInterfaces();
            SetupTrayIcon();

            _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
            _saveTimer.Tick += (s, e) => SaveAllDeviceSettings();
            _saveTimer.Start();

            if (IsElevationWarningVisible)
            {
                SetStatus("Warning: Superuser privileges or CAP_NET_RAW required.", "warning");
            }

            // Scan the network and begin ARP shaping automatically once the window is up.
            Opened += OnWindowOpened;
        }

        // ── Automatic start (scan → spoof) on launch ──

        private bool _autoStarted;

        private async void OnWindowOpened(object sender, EventArgs e)
        {
            if (_autoStarted) return;
            _autoStarted = true;
            await RunAutoStartSequenceAsync();
        }

        /// <summary>
        /// Launch flow: pick the active interface, scan for devices, then — once the
        /// gateway MAC is discovered and we actually hold capture privileges — begin
        /// ARP interception/shaping. Any missing precondition stops at scan-only and
        /// explains why, rather than failing silently. Works identically on Windows and Linux.
        /// </summary>
        private async Task RunAutoStartSequenceAsync()
        {
            try
            {
                var combo = this.FindControl<ComboBox>("NetInterfacesBox");
                if (!(combo?.SelectedItem is LibPcapLiveDevice))
                {
                    SetStatus("Auto-start: no usable network interface detected.", "warning");
                    return;
                }

                SetStatus("Auto-start: scanning the network…", "info");
                await StartScanAsync();

                if (_engine == null)
                {
                    SetStatus("Auto-start: scan did not initialize; start it manually.", "warning");
                    return;
                }

                // Shaping requires raw capture; without it we stay in discovery-only mode.
                if (!PrivilegeDetector.HasCaptureCapabilities())
                {
                    SetStatus("Auto-start: scanning only — elevate (admin / sudo / CAP_NET_RAW) to enable ARP spoof.", "warning");
                    return;
                }

                SetStatus("Auto-start: waiting for gateway discovery…", "info");
                bool ready = await WaitForRouterMacAsync(TimeSpan.FromSeconds(15));
                if (!ready)
                {
                    SetStatus("Auto-start: gateway not found yet — press START ARP SPOOF once it appears.", "warning");
                    return;
                }

                await StartSpoofAsync();
            }
            catch (Exception ex)
            {
                SetStatus($"Auto-start error: {ex.Message}", "error");
                Console.WriteLine($"[AUTOSTART ERROR] {ex}");
            }
        }

        /// <summary>Polls (on the UI thread) for the gateway MAC up to a bounded timeout.</summary>
        private async Task<bool> WaitForRouterMacAsync(TimeSpan timeout)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.Elapsed < timeout)
            {
                if (_engine?.RouterMac != null) return true;
                await Task.Delay(300);
            }
            return _engine?.RouterMac != null;
        }

        // ── Compact live monitor window ──

        public void OnMonitorClick(object sender, RoutedEventArgs e)
        {
            ToggleMonitor();
        }

        /// <summary>Opens the monitor widget if closed, closes it if open.</summary>
        private void ToggleMonitor()
        {
            Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_monitorWindow == null) OpenMonitor();
                else _monitorWindow.Close(); // Closed handler nulls the field and resets labels
            });
        }

        /// <summary>Reflects the monitor's open/closed state on the button and tray item.</summary>
        private void UpdateMonitorToggleLabels()
        {
            bool open = _monitorWindow != null;
            var label = this.FindControl<TextBlock>("BtnMonitorText");
            if (label != null) label.Text = open ? "Hide Monitor" : "Monitor";
            if (_monitorMenuItem != null) _monitorMenuItem.Header = open ? "Hide monitor" : "Open monitor";
        }

        public void OnMonitorAllChanged(object sender, RoutedEventArgs e)
        {
            if (sender is CheckBox cb)
            {
                _monitorAllDesired = cb.IsChecked == true;
                if (_engine != null) _engine.MonitorAllDevices = _monitorAllDesired;
            }
        }

        private void OpenMonitor()
        {
            Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_monitorWindow == null)
                {
                    _monitorWindow = new MonitorWindow(DetectedPCs);
                    _monitorWindow.Closed += (s, args) => { _monitorWindow = null; UpdateMonitorToggleLabels(); };
                    _monitorWindow.Show();
                    UpdateMonitorToggleLabels();
                }
                else
                {
                    _monitorWindow.Activate();
                }
            });
        }

        // ── System tray / run in background ──

        private TrayIcon _trayIcon;
        private NativeMenuItem _monitorMenuItem;

        private void SetupTrayIcon()
        {
            try
            {
                WindowIcon icon = null;
                try
                {
                    using var stream = AssetLoader.Open(new Uri("avares://NetControl/Assets/app_icon.ico"));
                    icon = new WindowIcon(stream);
                }
                catch { /* tray still works without a custom icon on some platforms */ }

                var menu = new NativeMenu();

                var showItem = new NativeMenuItem("Show NetControl");
                showItem.Click += (s, e) => RestoreFromTray();
                menu.Items.Add(showItem);

                _monitorMenuItem = new NativeMenuItem("Open monitor");
                _monitorMenuItem.Click += (s, e) => ToggleMonitor();
                menu.Items.Add(_monitorMenuItem);

                var quitItem = new NativeMenuItem("Quit");
                quitItem.Click += (s, e) => QuitApplication();
                menu.Items.Add(quitItem);

                _trayIcon = new TrayIcon
                {
                    Icon = icon,
                    ToolTipText = "NetControl — running in background",
                    IsVisible = true,
                    Menu = menu
                };
                _trayIcon.Clicked += (s, e) => RestoreFromTray();

                TrayIcon.SetIcons(Application.Current, new TrayIcons { _trayIcon });
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[TRAY] Failed to initialize tray icon: {ex.Message}");
            }
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
        {
            base.OnPropertyChanged(change);

            // Minimizing hides the window to the tray while the engine keeps running.
            if (change.Property == WindowStateProperty && WindowState == WindowState.Minimized)
            {
                Hide();
            }
        }

        private void RestoreFromTray()
        {
            Dispatcher.UIThread.InvokeAsync(() =>
            {
                Show();
                WindowState = WindowState.Normal;
                Activate();
            });
        }

        private void QuitApplication()
        {
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                desktop.Shutdown();
            }
            else
            {
                Environment.Exit(0);
            }
        }

        public void OnDismissDisclaimerClick(object sender, RoutedEventArgs e)
        {
            IsDisclaimerVisible = false;
        }

        private void OnDetectedPcsCollectionChanged(object sender, NotifyCollectionChangedEventArgs e)
        {
            if (e.NewItems != null)
            {
                foreach (PC pc in e.NewItems)
                {
                    pc.PropertyChanged += OnPcPropertyChanged;
                    ApplySavedSettings(pc);
                    if (pc.IsGateway && pc.Ip != null)
                    {
                        GatewayIpDisplay = pc.Ip.ToString();
                    }
                }
            }

            if (e.OldItems != null)
            {
                foreach (PC pc in e.OldItems)
                {
                    pc.PropertyChanged -= OnPcPropertyChanged;
                }
            }

            RecalculateDashboardMetrics();
        }

        private void OnPcPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            var pc = sender as PC;

            // A device's MAC can arrive after it is first added; apply saved settings then.
            if (e.PropertyName == nameof(PC.Mac))
            {
                ApplySavedSettings(pc);
            }

            if (e.PropertyName == nameof(PC.Redirect) ||
                e.PropertyName == nameof(PC.Block) ||
                e.PropertyName == nameof(PC.IsGateway))
            {
                RecalculateDashboardMetrics();
            }

            // Caps and Limit/Block save immediately; the custom name saves on commit
            // (see the rename handlers) to avoid a disk write on every keystroke.
            if (e.PropertyName == nameof(PC.DownloadLimitKb) ||
                e.PropertyName == nameof(PC.UploadLimitKb) ||
                e.PropertyName == nameof(PC.DataCapGb) ||
                e.PropertyName == nameof(PC.Redirect) ||
                e.PropertyName == nameof(PC.Block))
            {
                SaveDeviceSetting(pc);
            }
        }

        /// <summary>Applies any stored preferences for a device the first time its MAC is known.</summary>
        private void ApplySavedSettings(PC pc)
        {
            if (pc == null || pc.Mac == null) return;
            if (!_settingsApplied.Add(pc)) return; // already applied for this instance

            string key = DeviceSettingsStore.NormalizeMac(pc.Mac);
            if (key == null || !_settingsStore.TryGet(key, out DeviceSetting s)) return;

            _applyingSettings = true;
            try
            {
                pc.CustomName = s.CustomName;
                pc.DownloadLimitKb = s.DownloadLimitKb;
                pc.UploadLimitKb = s.UploadLimitKb;
                pc.TotalBytes = s.TotalBytes;
                pc.DataCapGb = s.DataCapGb;
                if (pc.CanControl)
                {
                    pc.Redirect = s.Redirect;
                    pc.Block = s.Block;
                }
            }
            finally
            {
                _applyingSettings = false;
            }
        }

        private static DeviceSetting Snapshot(PC pc) => new DeviceSetting
        {
            CustomName = pc.CustomName,
            DownloadLimitKb = pc.DownloadLimitKb,
            UploadLimitKb = pc.UploadLimitKb,
            Redirect = pc.Redirect,
            Block = pc.Block,
            TotalBytes = pc.TotalBytes,
            DataCapGb = pc.DataCapGb
        };

        /// <summary>Flushes the current preferences (incl. accumulated usage) for every device.</summary>
        private void SaveAllDeviceSettings()
        {
            foreach (PC pc in DetectedPCs)
            {
                if (pc?.Mac == null) continue;
                string key = DeviceSettingsStore.NormalizeMac(pc.Mac);
                if (key != null) _settingsStore.Set(key, Snapshot(pc));
            }
            _settingsStore.Save();
        }

        public void OnResetUsageClick(object sender, RoutedEventArgs e)
        {
            if ((sender as Control)?.DataContext is PC pc)
            {
                pc.ResetDataUsage();
                SaveDeviceSetting(pc);
            }
        }

        /// <summary>Persists the current preferences for a device, keyed by its MAC.</summary>
        private void SaveDeviceSetting(PC pc)
        {
            if (_applyingSettings || pc?.Mac == null) return;
            string key = DeviceSettingsStore.NormalizeMac(pc.Mac);
            if (key == null) return;

            _settingsStore.Set(key, Snapshot(pc));
            _settingsStore.Save();
        }

        // ── Inline device rename ──

        public void OnRenameClick(object sender, RoutedEventArgs e)
        {
            if ((sender as Control)?.DataContext is PC pc) pc.IsEditingName = true;
        }

        public void OnRenameKeyDown(object sender, Avalonia.Input.KeyEventArgs e)
        {
            if (e.Key == Avalonia.Input.Key.Enter && (sender as Control)?.DataContext is PC pc)
            {
                pc.IsEditingName = false;
                SaveDeviceSetting(pc);
            }
        }

        public void OnRenameLostFocus(object sender, RoutedEventArgs e)
        {
            if ((sender as Control)?.DataContext is PC pc)
            {
                pc.IsEditingName = false;
                SaveDeviceSetting(pc);
            }
        }

        private void RecalculateDashboardMetrics()
        {
            TotalDevicesCount = DetectedPCs.Count;
            SpoofedCount = DetectedPCs.Count(p => p.Redirect);
            BlockedCount = DetectedPCs.Count(p => p.Block);

            var gateway = DetectedPCs.FirstOrDefault(p => p.IsGateway);
            if (gateway?.Ip != null)
            {
                GatewayIpDisplay = gateway.Ip.ToString();
            }
        }

        private void LoadInterfaces()
        {
            try
            {
                var devices = SharpPcap.CaptureDeviceList.Instance;
                var validDevices = devices.OfType<LibPcapLiveDevice>().Where(d => d.Addresses.Any(a =>
                    a.Addr.ipAddress != null &&
                    a.Addr.ipAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)).ToList();

                var combo = this.FindControl<ComboBox>("NetInterfacesBox");
                if (combo != null)
                {
                    combo.ItemsSource = validDevices;
                    combo.DisplayMemberBinding = new Avalonia.Data.Binding("Name");

                    if (validDevices.Any())
                    {
                        combo.SelectedIndex = 0;
                        SetStatus($"{validDevices.Count} interface(s) detected.", "success");
                    }
                    else
                    {
                        SetStatus("No valid network interfaces detected.", "warning");
                    }
                }
            }
            catch (Exception ex)
            {
                SetStatus($"Error loading interfaces: {ex.Message}", "error");
            }
        }

        public async void OnScanClick(object sender, RoutedEventArgs e)
        {
            await StartScanAsync();
        }

        /// <summary>Core network scan: stops any prior engine, then starts ARP discovery,
        /// traffic monitoring and mDNS on the selected interface. Awaitable so the
        /// auto-start sequence can chain spoofing after it completes.</summary>
        private async Task StartScanAsync()
        {
            var combo = this.FindControl<ComboBox>("NetInterfacesBox");
            var device = combo?.SelectedItem as LibPcapLiveDevice;
            if (device == null)
            {
                SetStatus("Select a network interface first.", "warning");
                return;
            }

            var btnScan = this.FindControl<Button>("BtnScan");
            var btnSpoof = this.FindControl<Button>("BtnSpoof");
            var spoofText = this.FindControl<TextBlock>("SpoofButtonText");
            var spoofIcon = this.FindControl<Avalonia.Controls.PathIcon>("SpoofButtonIcon");

            if (btnScan != null) btnScan.IsEnabled = false;
            if (btnSpoof != null) btnSpoof.IsEnabled = false;

            // If engine exists, stop previous operations asynchronously
            if (_engine != null || _identifierService != null)
            {
                SetStatus("Stopping previous scan and releasing network resources...", "warning");
                var oldEngine = _engine;
                var oldIdService = _identifierService;
                if (oldEngine != null)
                {
                    oldEngine.OnInterfaceDisconnected -= OnEngineInterfaceDisconnected;
                }
                _engine = null;
                _identifierService = null;

                await Task.Run(() =>
                {
                    try
                    {
                        oldIdService?.StopMdnsListener();
                        oldIdService?.Dispose();
                        oldEngine?.StopArpListener();
                        oldEngine?.StopDiscovery();
                        oldEngine?.StopSpoofing();
                        oldEngine?.StopTrafficMonitor();
                        oldEngine?.Dispose();
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[CLEANUP ERROR] {ex.Message}");
                    }
                });

                if (btnSpoof != null)
                {
                    btnSpoof.Classes.Clear();
                    btnSpoof.Classes.Add("danger");
                }
                if (spoofText != null) spoofText.Text = "START ARP SPOOF";
                if (spoofIcon != null && Application.Current?.Resources.TryGetResource("IconZap", null, out var zapGeom) == true)
                {
                    spoofIcon.Data = zapGeom as Geometry;
                }
            }

            DetectedPCs.Clear();
            GatewayIpDisplay = "—";

            try
            {
                SetStatus("Initializing network scan...", "info");

                var deviceList = new PcList();
                deviceList.SetOnDeviceAdded((newPc) =>
                {
                    Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        DetectedPCs.Add(newPc);
                        SetStatus($"{DetectedPCs.Count} device(s) detected on the network.", "success");
                    });
                });

                CArp newEngine = null;
                IDeviceIdentifierService newIdService = null;

                await Task.Run(() =>
                {
                    newEngine = new CArp(device, deviceList);
                    newIdService = new DeviceIdentifierService(device, deviceList);
                    deviceList.SetIdentifierService(newIdService);

                    newEngine.StartArpListener();
                    newEngine.StartArpDiscovery();
                    newEngine.StartTrafficMonitor();
                    newIdService.StartMdnsListener();
                });

                _engine = newEngine;
                _identifierService = newIdService;
                _engine.MonitorAllDevices = _monitorAllDesired;
                _engine.OnInterfaceDisconnected += OnEngineInterfaceDisconnected;

                // Show detected network info in metadata footer
                string localIp = _engine.LocalIp != null ? new System.Net.IPAddress(_engine.LocalIp).ToString() : "N/A";
                string routerIp = _engine.RouterIp != null ? new System.Net.IPAddress(_engine.RouterIp).ToString() : "N/A";
                string subnet = _engine.SubnetMask != null ? new System.Net.IPAddress(_engine.SubnetMask).ToString() : "/24 (fallback)";

                if (!string.IsNullOrEmpty(routerIp) && routerIp != "N/A")
                {
                    GatewayIpDisplay = routerIp;
                }

                var localIpText = this.FindControl<TextBlock>("LocalIpText");
                if (localIpText != null) localIpText.Text = $"Local: {localIp}";

                var subnetText = this.FindControl<TextBlock>("SubnetText");
                if (subnetText != null) subnetText.Text = $"Subnet: {subnet}";

                SetStatus($"Active scan on {device.Name}", "info");
            }
            catch (Exception ex)
            {
                SetStatus($"Error starting scan: {ex.Message}", "error");
                Console.WriteLine($"[SCAN ERROR] {ex}");
            }
            finally
            {
                if (btnScan != null) btnScan.IsEnabled = true;
                if (btnSpoof != null) btnSpoof.IsEnabled = true;
            }
        }

        public async void OnSpoofClick(object sender, RoutedEventArgs e)
        {
            var spoofText = this.FindControl<TextBlock>("SpoofButtonText");
            bool isStarting = spoofText?.Text?.Contains("START") == true;
            if (isStarting) await StartSpoofAsync();
            else await StopSpoofAsync();
        }

        /// <summary>Begins ARP interception/shaping. Awaitable so auto-start can chain it
        /// after discovery; shared by the button handler and the launch sequence.</summary>
        private async Task StartSpoofAsync()
        {
            if (!PrivilegeDetector.HasCaptureCapabilities())
            {
                SetStatus("Cannot start spoof: superuser (root/admin) or CAP_NET_RAW required.", "error");
                IsElevationWarningVisible = true;
                return;
            }

            if (_engine == null)
            {
                SetStatus("Scan the network before starting spoof.", "warning");
                return;
            }

            var btn = this.FindControl<Button>("BtnSpoof");
            var spoofText = this.FindControl<TextBlock>("SpoofButtonText");
            var spoofIcon = this.FindControl<Avalonia.Controls.PathIcon>("SpoofButtonIcon");

            if (btn != null) btn.IsEnabled = false;
            try
            {
                if (_engine.RouterMac == null)
                {
                    SetStatus("Router MAC not detected. Scan again.", "error");
                    return;
                }

                await Task.Run(() => _engine.StartSpoofing());

                if (btn != null)
                {
                    btn.Classes.Clear();
                    btn.Classes.Add("active-stop");
                }
                if (spoofText != null) spoofText.Text = "STOP SPOOF";
                if (spoofIcon != null && Application.Current?.Resources.TryGetResource("IconStopCircle", null, out var stopGeom) == true)
                {
                    spoofIcon.Data = stopGeom as Geometry;
                }

                // On the managed (Windows) throttler, limiting relies on the userland
                // forwarder. If its capture handle couldn't open (some Wi-Fi adapters),
                // redirect fails open — say so rather than silently not throttling.
                bool managed = _engine.BandwidthThrottler is NetControl.Throttling.TokenBucketThrottler;
                if (managed && !_engine.ForwardingActive)
                    SetStatus("ARP Spoof active — but forwarding is unavailable on this adapter; limits won't apply (devices stay online).", "warning");
                else
                    SetStatus("ARP Spoof active — intercepting and shaping traffic.", "error");
            }
            finally
            {
                if (btn != null) btn.IsEnabled = true;
            }
        }

        /// <summary>Stops ARP spoofing and restores the network, resetting the button state.</summary>
        private async Task StopSpoofAsync()
        {
            if (_engine == null) return;

            var btn = this.FindControl<Button>("BtnSpoof");
            var spoofText = this.FindControl<TextBlock>("SpoofButtonText");
            var spoofIcon = this.FindControl<Avalonia.Controls.PathIcon>("SpoofButtonIcon");

            if (btn != null) btn.IsEnabled = false;
            try
            {
                SetStatus("Stopping spoof and restoring network tables...", "warning");
                await Task.Run(() => _engine.StopSpoofing());

                if (btn != null)
                {
                    btn.Classes.Clear();
                    btn.Classes.Add("danger");
                }
                if (spoofText != null) spoofText.Text = "START ARP SPOOF";
                if (spoofIcon != null && Application.Current?.Resources.TryGetResource("IconZap", null, out var zapGeom) == true)
                {
                    spoofIcon.Data = zapGeom as Geometry;
                }

                SetStatus("Spoof stopped. Network restored.", "success");
            }
            finally
            {
                if (btn != null) btn.IsEnabled = true;
            }
        }

        /// <summary>
        /// Updates the status pill with a message and semantic level (success, info, warning, error).
        /// Thread-safe: can be called from any thread.
        /// </summary>
        private void SetStatus(string message, string level = "info")
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                var status = this.FindControl<TextBlock>("StatusText");
                var dot = this.FindControl<Avalonia.Controls.Shapes.Ellipse>("StatusDot");
                var border = this.FindControl<Border>("StatusPillBorder");

                if (status != null)
                {
                    status.Text = message;
                }

                Color dotColor;
                Color borderBg;

                switch (level.ToLowerInvariant())
                {
                    case "success":
                        dotColor = Color.Parse("#3FB950");
                        borderBg = Color.Parse("#161B22");
                        break;
                    case "warning":
                        dotColor = Color.Parse("#D29922");
                        borderBg = Color.Parse("#271E0B");
                        break;
                    case "error":
                        dotColor = Color.Parse("#F85149");
                        borderBg = Color.Parse("#261214");
                        break;
                    case "info":
                    default:
                        dotColor = Color.Parse("#58A6FF");
                        borderBg = Color.Parse("#161B22");
                        break;
                }

                if (dot != null)
                {
                    dot.Fill = new SolidColorBrush(dotColor);
                }
                if (border != null)
                {
                    border.Background = new SolidColorBrush(borderBg);
                }
            }
            else
            {
                Dispatcher.UIThread.InvokeAsync(() => SetStatus(message, level));
            }
        }

        private void OnEngineInterfaceDisconnected(string reason)
        {
            Dispatcher.UIThread.InvokeAsync(() =>
            {
                SetStatus($"Network disconnected: {reason}", "error");

                var btnSpoof = this.FindControl<Button>("BtnSpoof");
                var spoofText = this.FindControl<TextBlock>("SpoofButtonText");
                var spoofIcon = this.FindControl<Avalonia.Controls.PathIcon>("SpoofButtonIcon");

                if (btnSpoof != null)
                {
                    btnSpoof.Classes.Clear();
                    btnSpoof.Classes.Add("danger");
                    btnSpoof.IsEnabled = true;
                }
                if (spoofText != null) spoofText.Text = "START ARP SPOOF";
                if (spoofIcon != null && Application.Current?.Resources.TryGetResource("IconZap", null, out var zapGeom) == true)
                {
                    spoofIcon.Data = zapGeom as Geometry;
                }

                LoadInterfaces();
            });
        }

        private void Cleanup()
        {
            try
            {
                _saveTimer?.Stop();
                _saveTimer = null;
                SaveAllDeviceSettings(); // persist final usage totals
                if (_engine != null)
                {
                    _engine.OnInterfaceDisconnected -= OnEngineInterfaceDisconnected;
                }
                _identifierService?.StopMdnsListener();
                _identifierService?.Dispose();
                _identifierService = null;
                _engine?.Dispose();
                _engine = null;

                if (_monitorWindow != null)
                {
                    var mw = _monitorWindow;
                    _monitorWindow = null;
                    mw.Close();
                }

                if (_trayIcon != null)
                {
                    _trayIcon.IsVisible = false;
                    _trayIcon.Dispose();
                    _trayIcon = null;
                }
            }
            catch { }
        }

        protected override void OnClosed(EventArgs e)
        {
            Cleanup();
            base.OnClosed(e);
        }

        // ── INotifyPropertyChanged ──

        public new event PropertyChangedEventHandler PropertyChanged;

        private void OnPropertyChanged([CallerMemberName] string propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}