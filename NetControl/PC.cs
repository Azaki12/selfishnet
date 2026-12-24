using System;
using System.ComponentModel;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.CompilerServices;
using System.Threading;
using Avalonia.Threading;

namespace NetControl
{
    public class PC : INotifyPropertyChanged
    {
        // ── Display properties (XAML bindings) ──

        public string IpDisplay => Ip?.ToString() ?? "—";
        public string MacDisplay => Mac?.ToString() ?? "—";

        /// <summary>
        /// Formatted colon-delimited MAC address (e.g. "74:D8:3E:6E:1B:C6") for tabular readability.
        /// </summary>
        public string MacFormatted => Mac == null ? "—" : FormatMac(Mac.ToString());

        /// <summary>Turns bare hex ("74D83E6E1BC6") into colon-delimited form.</summary>
        public static string FormatMac(string macStr) => macStr.Length == 12
            ? $"{macStr[0..2]}:{macStr[2..4]}:{macStr[4..6]}:{macStr[6..8]}:{macStr[8..10]}:{macStr[10..12]}"
            : macStr;

        // ── Core network properties ──

        private IPAddress _ip;
        public IPAddress Ip
        {
            get => _ip;
            set { if (_ip != value) { _ip = value; OnPropertyChanged(); OnPropertyChanged(nameof(IpDisplay)); } }
        }

        private PhysicalAddress _mac;
        public PhysicalAddress Mac
        {
            get => _mac;
            set { if (_mac != value) { _mac = value; OnPropertyChanged(); OnPropertyChanged(nameof(MacDisplay)); OnPropertyChanged(nameof(MacFormatted)); OnPropertyChanged(nameof(DeviceLabel)); } }
        }

        public string Name { get; set; } = "Unknown";

        // ── User-defined local name (persisted per MAC) ──

        private string _customName;
        /// <summary>User-assigned name that overrides the auto-detected label. Persisted per MAC.</summary>
        public string CustomName
        {
            get => _customName;
            set
            {
                string trimmed = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
                if (_customName != trimmed)
                {
                    _customName = trimmed;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(HasCustomName));
                    OnPropertyChanged(nameof(DeviceLabel));
                }
            }
        }

        public bool HasCustomName => !string.IsNullOrWhiteSpace(_customName);

        private bool _isEditingName;
        /// <summary>UI-only flag: true while the inline rename text box is shown (not persisted).</summary>
        public bool IsEditingName
        {
            get => _isEditingName;
            set
            {
                if (_isEditingName != value)
                {
                    _isEditingName = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(IsNotEditingName));
                }
            }
        }

        public bool IsNotEditingName => !_isEditingName;

        // ── Device identification ──

        private string _vendor;
        public string Vendor
        {
            get => _vendor;
            set { if (_vendor != value) { _vendor = value; OnPropertyChanged(); OnPropertyChanged(nameof(DeviceLabel)); } }
        }

        private string _hostname;
        public string Hostname
        {
            get => _hostname;
            set { if (_hostname != value) { _hostname = value; OnPropertyChanged(); OnPropertyChanged(nameof(DeviceLabel)); } }
        }

        private DeviceType _deviceCategory = DeviceType.Unknown;
        public DeviceType DeviceCategory
        {
            get => _deviceCategory;
            set { if (_deviceCategory != value) { _deviceCategory = value; OnPropertyChanged(); OnPropertyChanged(nameof(DeviceLabel)); OnPropertyChanged(nameof(CategoryName)); } }
        }

        public string CategoryName => _deviceCategory != DeviceType.Unknown ? _deviceCategory.ToString() : "Device";

        /// <summary>False while <see cref="DeviceLabel"/> has nothing better to show than the MAC.</summary>
        public bool IsIdentified => IsLocalPc || HasCustomName || !string.IsNullOrEmpty(_vendor) ||
                                    !string.IsNullOrEmpty(_hostname) || _deviceCategory != DeviceType.Unknown;

        /// <summary>
        /// Computed display label for UI: combines device type, vendor, and hostname.
        /// Falls back to formatted MAC address when no identification is available.
        /// </summary>
        public string DeviceLabel
        {
            get
            {
                // A user-assigned name always wins over auto-detection.
                if (!string.IsNullOrWhiteSpace(_customName))
                {
                    return TruncateWithEllipsis(_customName.Trim(), 55);
                }

                if (IsLocalPc)
                {
                    string localHostName = !string.IsNullOrEmpty(_hostname) &&
                                          !_hostname.EndsWith(".arpa", StringComparison.OrdinalIgnoreCase) &&
                                          !IPAddress.TryParse(_hostname, out _)
                                          ? _hostname.Trim()
                                          : Environment.MachineName;

                    return TruncateWithEllipsis($"{localHostName} (Local Host)", 55);
                }

                string type = _deviceCategory != DeviceType.Unknown ? _deviceCategory.ToString() : null;
                string name = !string.IsNullOrEmpty(_hostname) && !_hostname.EndsWith(".arpa", StringComparison.OrdinalIgnoreCase) ? _hostname.Trim() : null;
                bool isRandomized = string.Equals(_vendor, "Randomized MAC", StringComparison.Ordinal);
                string vendor = !string.IsNullOrEmpty(_vendor) && !isRandomized ? _vendor.Trim() : null;

                bool vendorRedundant = false;
                if (name != null && vendor != null)
                {
                    if (name.Contains(vendor, StringComparison.OrdinalIgnoreCase) ||
                        vendor.Contains(name, StringComparison.OrdinalIgnoreCase))
                    {
                        vendorRedundant = true;
                    }
                    else
                    {
                        var tokens = vendor.Split(new[] { ' ', ',', '-', '.', '_' }, StringSplitOptions.RemoveEmptyEntries);
                        if (tokens.Length > 0 && tokens[0].Length >= 3 && name.Contains(tokens[0], StringComparison.OrdinalIgnoreCase))
                        {
                            vendorRedundant = true;
                        }
                    }
                }

                string rawLabel;
                if (type != null && name != null && vendor != null)
                {
                    if (vendorRedundant)
                        rawLabel = $"{type} — {name}";
                    else
                        rawLabel = $"{type} — {name} ({vendor})";
                }
                else if (type != null && name != null)
                {
                    rawLabel = $"{type} — {name}";
                }
                else if (type != null && vendor != null)
                {
                    rawLabel = $"{type} ({vendor})";
                }
                else if (name != null && vendor != null)
                {
                    if (vendorRedundant)
                        rawLabel = name;
                    else
                        rawLabel = $"{name} ({vendor})";
                }
                else if (name != null)
                {
                    rawLabel = name;
                }
                else if (vendor != null)
                {
                    rawLabel = vendor;
                }
                else if (Mac != null)
                {
                    string macStr = Mac.ToString();
                    if (macStr.Length == 12)
                    {
                        string prefix = isRandomized ? "Randomized " : "";
                        rawLabel = $"{prefix}{macStr[0..2]}:{macStr[2..4]}:{macStr[4..6]}:{macStr[6..8]}:{macStr[8..10]}:{macStr[10..12]}";
                    }
                    else
                    {
                        rawLabel = "Unknown Device";
                    }
                }
                else
                {
                    rawLabel = "Unknown Device";
                }

                return TruncateWithEllipsis(rawLabel, 55);
            }
        }

        private static string TruncateWithEllipsis(string value, int maxLen = 55)
        {
            if (string.IsNullOrEmpty(value) || value.Length <= maxLen) return value;
            return string.Concat(value.AsSpan(0, maxLen - 1), "…");
        }

        private bool _redirect = false;
        public bool Redirect
        {
            get => _redirect;
            set
            {
                if (CanControl && _redirect != value)
                {
                    _redirect = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(IsThrottlingEnabled));
                    if (_redirect && _block)
                    {
                        _block = false;
                        OnPropertyChanged(nameof(Block));
                    }
                }
            }
        }

        private bool _block = false;
        public bool Block
        {
            get => _block;
            set
            {
                if (CanControl && _block != value)
                {
                    _block = value;
                    OnPropertyChanged();
                    if (_block && _redirect)
                    {
                        _redirect = false;
                        OnPropertyChanged(nameof(Redirect));
                        OnPropertyChanged(nameof(IsThrottlingEnabled));
                    }
                }
            }
        }

        private int _downloadLimitKb = 0;
        /// <summary>Allowed download bandwidth limit in KB/s (0 = Unlimited).</summary>
        public int DownloadLimitKb
        {
            get => _downloadLimitKb;
            set
            {
                int clamped = Math.Max(0, value);
                if (_downloadLimitKb != clamped)
                {
                    _downloadLimitKb = clamped;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(DownloadLimitDisplay));
                    OnPropertyChanged(nameof(HasAnyLimit));
                    OnPropertyChanged(nameof(LimitSummary));
                }
            }
        }

        private int _uploadLimitKb = 0;
        /// <summary>Allowed upload bandwidth limit in KB/s (0 = Unlimited).</summary>
        public int UploadLimitKb
        {
            get => _uploadLimitKb;
            set
            {
                int clamped = Math.Max(0, value);
                if (_uploadLimitKb != clamped)
                {
                    _uploadLimitKb = clamped;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(UploadLimitDisplay));
                    OnPropertyChanged(nameof(HasAnyLimit));
                    OnPropertyChanged(nameof(LimitSummary));
                }
            }
        }

        public string DownloadLimitDisplay => _downloadLimitKb == 0 ? "Unlimited" : $"{_downloadLimitKb} KB/s";
        public string UploadLimitDisplay => _uploadLimitKb == 0 ? "Unlimited" : $"{_uploadLimitKb} KB/s";

        public bool HasAnyLimit => _downloadLimitKb > 0 || _uploadLimitKb > 0;

        /// <summary>Compact per-direction cap readout for the monitor widget (∞ when unlimited).</summary>
        public string LimitSummary =>
            $"↓{(_downloadLimitKb > 0 ? _downloadLimitKb.ToString() : "∞")} ↑{(_uploadLimitKb > 0 ? _uploadLimitKb.ToString() : "∞")} KB/s";

        // ── Cumulative data usage + user-controlled data budget (persisted per MAC) ──

        private long _totalBytes;
        /// <summary>All-time cumulative bytes (download + upload) observed for this device.</summary>
        public long TotalBytes
        {
            get => Interlocked.Read(ref _totalBytes);
            set
            {
                Interlocked.Exchange(ref _totalBytes, Math.Max(0, value));
                OnPropertyChanged();
                OnPropertyChanged(nameof(DataUsedFormatted));
                OnPropertyChanged(nameof(IsOverDataCap));
            }
        }

        private double _dataCapGb;
        /// <summary>User-set maximum total data for this device, in GB (0 = unlimited).</summary>
        public double DataCapGb
        {
            get => _dataCapGb;
            set
            {
                double clamped = value < 0 ? 0 : value;
                if (Math.Abs(_dataCapGb - clamped) > 0.0001)
                {
                    _dataCapGb = clamped;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(DataCapDisplay));
                    OnPropertyChanged(nameof(IsOverDataCap));
                }
            }
        }

        public string DataUsedFormatted => FormatBytes(Interlocked.Read(ref _totalBytes));
        public string DataCapDisplay => _dataCapGb <= 0 ? "∞" : $"{_dataCapGb:0.##} GB";

        /// <summary>True when a cap is set and cumulative usage has reached it.</summary>
        public bool IsOverDataCap =>
            _dataCapGb > 0 && Interlocked.Read(ref _totalBytes) >= (long)(_dataCapGb * 1073741824.0);

        /// <summary>
        /// Adds observed bytes to the all-time total. When the device reaches its data cap,
        /// it is automatically blocked (if controllable) so it cannot exceed the budget.
        /// </summary>
        public void RegisterTrafficBytes(long bytes)
        {
            if (bytes <= 0) return;
            Interlocked.Add(ref _totalBytes, bytes);
            OnPropertyChanged(nameof(DataUsedFormatted));
            OnPropertyChanged(nameof(IsOverDataCap));

            if (IsOverDataCap && CanControl && !_block)
            {
                Block = true; // hard stop once the budget is spent
            }
        }

        public void ResetDataUsage()
        {
            Interlocked.Exchange(ref _totalBytes, 0);
            OnPropertyChanged(nameof(TotalBytes));
            OnPropertyChanged(nameof(DataUsedFormatted));
            OnPropertyChanged(nameof(IsOverDataCap));
        }

        public static string FormatBytes(long bytes)
        {
            if (bytes < 1024) return $"{bytes} B";
            double kb = bytes / 1024.0;
            if (kb < 1024) return $"{kb:0.#} KB";
            double mb = kb / 1024.0;
            if (mb < 1024) return $"{mb:0.#} MB";
            double gb = mb / 1024.0;
            return $"{gb:0.##} GB";
        }

        private bool _isGateway;
        public bool IsGateway
        {
            get => _isGateway;
            set
            {
                if (_isGateway != value)
                {
                    _isGateway = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(CanControl));
                    OnPropertyChanged(nameof(IsThrottlingEnabled));
                    OnPropertyChanged(nameof(HasRoleBadge));
                    OnPropertyChanged(nameof(RoleBadgeText));
                }
            }
        }

        private bool _isLocalPc;
        public bool IsLocalPc
        {
            get => _isLocalPc;
            set
            {
                if (_isLocalPc != value)
                {
                    _isLocalPc = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(CanControl));
                    OnPropertyChanged(nameof(IsThrottlingEnabled));
                    OnPropertyChanged(nameof(HasRoleBadge));
                    OnPropertyChanged(nameof(RoleBadgeText));
                }
            }
        }

        public bool HasRoleBadge => IsLocalPc || IsGateway;
        public string RoleBadgeText => IsLocalPc ? "YOU" : (IsGateway ? "GATEWAY" : "");

        public bool CanControl => !IsLocalPc && !IsGateway;

        public bool IsThrottlingEnabled => CanControl && _redirect;

        // ── Tracking ──

        public DateTime TimeSinceLastArp { get; set; }

        private long _bytesSent;
        private long _bytesReceived;

        /// <summary>Bytes sent in current monitoring cycle.</summary>
        public long BytesSent
        {
            get => Interlocked.Read(ref _bytesSent);
            set => Interlocked.Exchange(ref _bytesSent, value);
        }

        /// <summary>Bytes received in current monitoring cycle.</summary>
        public long BytesReceived
        {
            get => Interlocked.Read(ref _bytesReceived);
            set => Interlocked.Exchange(ref _bytesReceived, value);
        }

        public void AddBytesSent(long count) => Interlocked.Add(ref _bytesSent, count);
        public void AddBytesReceived(long count) => Interlocked.Add(ref _bytesReceived, count);

        public (long rx, long tx) ResetByteAccumulators()
        {
            long rx = Interlocked.Exchange(ref _bytesReceived, 0);
            long tx = Interlocked.Exchange(ref _bytesSent, 0);
            return (rx, tx);
        }

        // ── Smoothed Rate Tracking Properties ──

        private double _downloadSpeedKbps = 0.0;
        public double DownloadSpeedKbps
        {
            get => _downloadSpeedKbps;
            set
            {
                if (Math.Abs(_downloadSpeedKbps - value) > 0.01)
                {
                    _downloadSpeedKbps = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(DownloadSpeedFormatted));
                    OnPropertyChanged(nameof(DownloadSpeed));
                    OnPropertyChanged(nameof(HasActiveTraffic));
                    OnPropertyChanged(nameof(HasActiveDownload));
                    OnPropertyChanged(nameof(DownloadTrafficBrushHex));
                    OnPropertyChanged(nameof(TrafficBrushHex));
                }
            }
        }

        private double _uploadSpeedKbps = 0.0;
        public double UploadSpeedKbps
        {
            get => _uploadSpeedKbps;
            set
            {
                if (Math.Abs(_uploadSpeedKbps - value) > 0.01)
                {
                    _uploadSpeedKbps = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(UploadSpeedFormatted));
                    OnPropertyChanged(nameof(DownloadSpeed));
                    OnPropertyChanged(nameof(HasActiveTraffic));
                    OnPropertyChanged(nameof(HasActiveUpload));
                    OnPropertyChanged(nameof(UploadTrafficBrushHex));
                    OnPropertyChanged(nameof(TrafficBrushHex));
                }
            }
        }

        public string DownloadSpeedFormatted => FormatSpeed(_downloadSpeedKbps);
        public string UploadSpeedFormatted => FormatSpeed(_uploadSpeedKbps);

        // ── Bindable download / combined speed ──

        private string _downloadSpeed = "—";
        public string DownloadSpeed
        {
            get => _downloadSpeed;
            set
            {
                if (_downloadSpeed != value)
                {
                    _downloadSpeed = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(HasActiveTraffic));
                    OnPropertyChanged(nameof(TrafficBrushHex));
                }
            }
        }

        public bool HasActiveTraffic => _downloadSpeedKbps >= 0.1 || _uploadSpeedKbps >= 0.1 || (!string.IsNullOrEmpty(_downloadSpeed) && _downloadSpeed != "—" && !_downloadSpeed.Contains("0 KB/s"));
        public bool HasActiveDownload => _downloadSpeedKbps >= 0.1;
        public bool HasActiveUpload => _uploadSpeedKbps >= 0.1;

        public string DownloadTrafficBrushHex => HasActiveDownload ? "#3FB950" : "#6E7681";
        public string UploadTrafficBrushHex => HasActiveUpload ? "#58A6FF" : "#6E7681";
        public string TrafficBrushHex => HasActiveTraffic ? "#3FB950" : "#6E7681";

        public void UpdateTransferRates(double downloadKbps, double uploadKbps)
        {
            double down = downloadKbps < 0.05 ? 0.0 : downloadKbps;
            double up = uploadKbps < 0.05 ? 0.0 : uploadKbps;

            string prevDownText = FormatSpeed(_downloadSpeedKbps);
            string prevUpText = FormatSpeed(_uploadSpeedKbps);
            string newDownText = FormatSpeed(down);
            string newUpText = FormatSpeed(up);

            bool textChanged = prevDownText != newDownText || prevUpText != newUpText;
            bool rateChanged = Math.Abs(_downloadSpeedKbps - down) > 0.05 || Math.Abs(_uploadSpeedKbps - up) > 0.05;

            if (textChanged || rateChanged)
            {
                _downloadSpeedKbps = down;
                _uploadSpeedKbps = up;
                _downloadSpeed = $"↓{newDownText} ↑{newUpText}";

                OnPropertyChanged(nameof(DownloadSpeedKbps));
                OnPropertyChanged(nameof(UploadSpeedKbps));
                OnPropertyChanged(nameof(DownloadSpeedFormatted));
                OnPropertyChanged(nameof(UploadSpeedFormatted));
                OnPropertyChanged(nameof(DownloadSpeed));
                OnPropertyChanged(nameof(HasActiveTraffic));
                OnPropertyChanged(nameof(HasActiveDownload));
                OnPropertyChanged(nameof(HasActiveUpload));
                OnPropertyChanged(nameof(DownloadTrafficBrushHex));
                OnPropertyChanged(nameof(UploadTrafficBrushHex));
                OnPropertyChanged(nameof(TrafficBrushHex));
            }
        }

        public static string FormatSpeed(double kbps)
        {
            if (kbps < 0.1) return "0 KB/s";
            if (kbps >= 1024.0) return $"{kbps / 1024.0:F1} MB/s";
            return $"{kbps:F1} KB/s";
        }

        // ── INotifyPropertyChanged ──

        public event PropertyChangedEventHandler PropertyChanged;

        protected void OnPropertyChanged([CallerMemberName] string propertyName = null)
        {
            var handler = PropertyChanged;
            if (handler == null) return;

            if (Dispatcher.UIThread != null && !Dispatcher.UIThread.CheckAccess())
            {
                try
                {
                    Dispatcher.UIThread.Post(() => handler(this, new PropertyChangedEventArgs(propertyName)), DispatcherPriority.Background);
                }
                catch
                {
                    handler(this, new PropertyChangedEventArgs(propertyName));
                }
            }
            else
            {
                handler(this, new PropertyChangedEventArgs(propertyName));
            }
        }
    }
}