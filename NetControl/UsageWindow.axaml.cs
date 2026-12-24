using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using NetControl.Usage;

namespace NetControl
{
    /// <summary>One device in the usage list. Reused between refreshes so rows keep their state.</summary>
    public class UsageRow : INotifyPropertyChanged
    {
        private const double FullShareWidth = 120;

        public string Mac { get; }
        public string MacText => PC.FormatMac(Mac);
        public string Name { get; private set; }
        public UsageSeries Series { get; private set; }
        public long[] Pattern { get; private set; }
        public double ShareWidth { get; private set; }
        public string DownText => PC.FormatBytes(Series.TotalDown);
        public string UpText => PC.FormatBytes(Series.TotalUp);
        public string TotalText => PC.FormatBytes(Series.Total);

        public event PropertyChangedEventHandler PropertyChanged;

        public UsageRow(string mac) => Mac = mac;

        public void Update(UsageSeries series, string name, long largestTotal)
        {
            Series = series;
            Name = name;
            Pattern = series.Down.Zip(series.Up, (d, u) => d + u).ToArray();
            ShareWidth = largestTotal <= 0 ? 0 : Math.Max(2, FullShareWidth * series.Total / largestTotal);
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty)); // everything changed
        }
    }

    /// <summary>
    /// Shows how much data the network used and when. Everything on it is a filter: the period
    /// buttons, the chart itself (drag for dates, click to look closer) and the device list.
    /// </summary>
    public partial class UsageWindow : Window
    {
        private readonly UsageHistoryStore _history;
        private readonly Func<string, string> _knownName;
        private readonly Func<bool> _isCounting;
        private readonly Func<bool> _isCountingAll;

        private readonly Dictionary<string, UsageRow> _rowsByMac = new();
        private readonly ObservableCollection<UsageRow> _rows = new();
        private readonly Stack<(UsageRange range, UsagePreset? preset)> _back = new();
        private readonly DispatcherTimer _refreshTimer;

        private UsageRange _range;
        private UsagePreset? _preset = UsagePreset.Last7Days;
        private UsageReport _report;
        private DateOnly? _firstDay;
        private string _selectedMac;
        private string _sortKey = "Total";
        private bool _sortDescending = true;
        private bool _updating; // true while the code, not the user, changes a control
        private int _loadId;

        /// <summary>The user asked for every device to be counted.</summary>
        public event Action CountAllRequested;

        public UsageWindow() => InitializeComponent();

        public UsageWindow(UsageHistoryStore history, Func<string, string> knownName,
            Func<bool> isCounting, Func<bool> isCountingAll) : this()
        {
            _history = history;
            _knownName = knownName;
            _isCounting = isCounting;
            _isCountingAll = isCountingAll;

            UsageList.ItemsSource = _rows;
            Chart.BucketClicked += i => Zoom(_report.Buckets[i].From, _report.Buckets[i].To);
            Chart.RangeDragged += (a, b) => Zoom(_report.Buckets[a].From, _report.Buckets[b].To);
            KeyDown += (s, e) => { if (e.Key == Key.Escape) SelectDevice(null); };

            _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            _refreshTimer.Tick += async (s, e) =>
            {
                UpdateNotice();
                if (_range.To >= Today || _preset != null) await LoadAsync(animate: false);
            };
            Opened += async (s, e) =>
            {
                TotalHeader.MarkOnly(_sortDescending);
                _refreshTimer.Start();
                await LoadAsync(animate: true);
            };
            Closed += (s, e) => _refreshTimer.Stop();
        }

        private static DateOnly Today => DateOnly.FromDateTime(DateTime.Now);

        // ── Choosing the period ──

        public async void OnPeriodClick(object sender, RoutedEventArgs e)
        {
            if (!Enum.TryParse((sender as Button)?.Tag as string, out UsagePreset preset)) return;
            _back.Clear();
            _preset = preset;
            await LoadAsync(animate: true);
        }

        public async void OnDatePicked(object sender, SelectionChangedEventArgs e)
        {
            if (_updating || FromPicker.SelectedDate is not DateTime from || ToPicker.SelectedDate is not DateTime to) return;
            // Picking a start after the end (or the reverse) moves the other date along.
            if (from > to) { if (sender == FromPicker) to = from; else from = to; }
            var picked = new UsageRange(DateOnly.FromDateTime(from), DateOnly.FromDateTime(to));
            if (picked == _range) return; // the picker reports dates set by the code a moment later
            _back.Clear();
            _preset = null;
            _range = picked;
            await LoadAsync(animate: true);
        }

        private async void Zoom(DateOnly from, DateOnly to)
        {
            var target = new UsageRange(from, to);
            if (target == _range) return;
            _back.Push((_range, _preset));
            _preset = null;
            _range = target;
            await LoadAsync(animate: true);
        }

        public async void OnBackClick(object sender, RoutedEventArgs e)
        {
            if (!_back.TryPop(out var previous)) return;
            (_range, _preset) = previous;
            await LoadAsync(animate: true);
        }

        // ── Other filters ──

        public void OnFilterChanged(object sender, TextChangedEventArgs e) => ShowReport(animate: false, keepOrder: false);

        public void OnSortClick(object sender, RoutedEventArgs e)
        {
            if (sender is not SortButton button) return;
            _sortDescending = button.Key == _sortKey ? !_sortDescending : button.DescendingFirst;
            _sortKey = button.Key;
            button.MarkOnly(_sortDescending);
            ShowReport(animate: false, keepOrder: false);
        }

        public void OnDeviceSelected(object sender, SelectionChangedEventArgs e)
        {
            if (!_updating) SelectDevice((UsageList.SelectedItem as UsageRow)?.Mac);
        }

        public void OnShowAllClick(object sender, RoutedEventArgs e) => SelectDevice(null);

        private void SelectDevice(string mac)
        {
            if (_selectedMac == mac) return;
            _selectedMac = mac;
            ShowReport(animate: false, keepOrder: true);
        }

        public void OnCountAllClick(object sender, RoutedEventArgs e)
        {
            CountAllRequested?.Invoke();
            UpdateNotice();
        }

        // ── Loading and showing ──

        private async Task LoadAsync(bool animate)
        {
            int id = ++_loadId;
            UsagePreset? preset = _preset;
            UsageRange range = _range;
            // Reading a year of files can take a moment, so it stays off the UI thread.
            (UsageReport report, DateOnly? firstDay) = await Task.Run(() =>
            {
                DateOnly? first = _history.FirstDay;
                if (preset is UsagePreset p) range = UsageRange.For(p, Today, first);
                return (_history.Query(range.From, range.To), first);
            });
            if (id != _loadId || Chart.IsDragging) return; // superseded, or the bars are in use

            _report = report;
            _range = report.Range;
            _firstDay = firstDay;
            ShowReport(animate, keepOrder: !animate && UsageList.IsPointerOver);
        }

        private void ShowReport(bool animate, bool keepOrder)
        {
            if (_report == null) return;

            // Devices matching the filter, in the chosen order.
            string filter = UsageFilterBox.Text;
            var named = _report.Devices
                .Select(d => (series: d, name: _knownName(d.Mac) ?? d.Name ?? PC.FormatMac(d.Mac)))
                .Where(d => DeviceListView.Matches(filter, d.series.Mac, d.name, null))
                .ToList();
            long largest = named.Count == 0 ? 0 : named.Max(d => d.series.Total);
            foreach (var (series, name) in named)
            {
                if (!_rowsByMac.TryGetValue(series.Mac, out UsageRow row)) _rowsByMac[series.Mac] = row = new UsageRow(series.Mac);
                row.Update(series, name, largest);
            }
            if (!named.Any(d => d.series.Mac == _selectedMac)) _selectedMac = null;

            _updating = true;
            try
            {
                DeviceListView.Sync(_rows, SortRows(named.Select(d => _rowsByMac[d.series.Mac])), keepOrder);
                UsageList.SelectedItem = _selectedMac == null ? null : _rowsByMac[_selectedMac];
                FromPicker.SelectedDate = _range.From.ToDateTime(TimeOnly.MinValue);
                ToPicker.SelectedDate = _range.To.ToDateTime(TimeOnly.MinValue);
            }
            finally
            {
                _updating = false;
            }

            // Bars: everything shown, plus the selected device on top of it.
            int buckets = _report.Buckets.Count;
            var down = new long[buckets];
            var up = new long[buckets];
            var top = new string[buckets];
            for (int i = 0; i < buckets; i++)
            {
                long most = 0;
                foreach (var (series, name) in named)
                {
                    down[i] += series.Down[i];
                    up[i] += series.Up[i];
                    if (series.Down[i] + series.Up[i] > most) (most, top[i]) = (series.Down[i] + series.Up[i], name);
                }
            }
            UsageRow selected = _selectedMac == null ? null : _rowsByMac[_selectedMac];
            Chart.Show(new UsageChartData
            {
                Buckets = _report.Buckets,
                Down = down,
                Up = up,
                TopDevice = top,
                FocusDown = selected?.Series.Down,
                FocusUp = selected?.Series.Up
            }, animate);

            ShowNumbers(selected, selected?.Series.Down ?? down, selected?.Series.Up ?? up, filter, named.Count);
            foreach (Button button in PeriodButtons.Children.OfType<Button>())
                button.Classes.Set("active", _preset?.ToString() == (string)button.Tag);
            BackButton.IsVisible = _back.Count > 0;
            UpdateNotice();
        }

        private IReadOnlyList<UsageRow> SortRows(IEnumerable<UsageRow> rows)
        {
            IOrderedEnumerable<UsageRow> By<T>(Func<UsageRow, T> key, IComparer<T> comparer = null) =>
                _sortDescending ? rows.OrderByDescending(key, comparer) : rows.OrderBy(key, comparer);
            return (_sortKey switch
            {
                "Name" => By(r => r.Name, StringComparer.CurrentCultureIgnoreCase),
                "Mac" => By(r => r.Mac, StringComparer.Ordinal),
                "Down" => By(r => r.Series.TotalDown),
                "Up" => By(r => r.Series.TotalUp),
                _ => By(r => r.Series.Total)
            }).ThenBy(r => r.Mac, StringComparer.Ordinal).ToList();
        }

        private void ShowNumbers(UsageRow selected, long[] down, long[] up, string filter, int devices)
        {
            string who = selected?.Name ?? (devices == 1 ? "1 device" : $"{devices} devices");
            CaptionText.Text = devices == 0 ? _report.Range.Caption : $"{_report.Range.Caption}  ·  {who}";
            ShowAllButton.IsVisible = selected != null;
            TotalText.Text = PC.FormatBytes(down.Sum() + up.Sum());
            DownText.Text = PC.FormatBytes(down.Sum());
            UpText.Text = PC.FormatBytes(up.Sum());

            int busiest = Enumerable.Range(0, down.Length).MaxBy(i => down[i] + up[i]);
            UsageBucket bucket = _report.Buckets[busiest];
            bool any = down[busiest] + up[busiest] > 0;
            BusiestLabel.Text = bucket.Hour != null ? "Busiest hour" : bucket.From == bucket.To ? "Busiest day" : "Busiest month";
            BusiestText.Text = !any ? "—" : bucket.Hour != null ? bucket.AxisLabel
                : bucket.From == bucket.To ? bucket.Caption : bucket.AxisLabel;

            EmptyText.IsVisible = down.Sum() + up.Sum() == 0;
            EmptyText.Text = devices == 0 && _report.Devices.Count > 0 && !string.IsNullOrWhiteSpace(filter)
                ? $"No device matches “{filter.Trim()}”."
                : "Nothing recorded on these dates.";
            HintText.Text = _report.Buckets[0].Hour != null
                ? "Select a device to see only its usage."
                : "Drag across the chart to pick dates. Click a bar to look closer.";
            SinceText.Text = _firstDay is DateOnly first
                ? $"Recording since {new UsageRange(first, first).Caption}. Kept for one year."
                : "Recording starts with the first traffic that passes through.";
        }

        private void UpdateNotice()
        {
            bool counting = _isCounting(), all = _isCountingAll();
            NoticeBar.IsVisible = !counting || !all;
            NoticeButton.IsVisible = !all;
            NoticeText.Text = !all
                ? "Only devices with Limit on are being counted. Counting every device sends all network traffic through this computer."
                : "Counting is paused because ARP spoof is stopped. Start it in the main window.";
        }
    }
}
