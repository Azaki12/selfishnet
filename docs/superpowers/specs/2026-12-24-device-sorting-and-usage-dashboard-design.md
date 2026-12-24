# Device sorting, MAC filter and usage dashboard

**Why:** find a device quickly in a long list, and see who used how much data on which dates.

## Approved behaviour

- **Device list:** click any header (Device, IP, MAC, Download, Upload, Data used, Limit, Block) to
  sort, click again to reverse. A filter box matches part of a MAC (with or without separators),
  name or IP. Live re-ordering is held while the user types in a row or points at the list.
- **Count every device:** "Monitor all devices" is remembered across restarts. The dashboard says so
  when it is off and offers to turn it on.
- **Usage dashboard:** its own window. Presets, custom from/to dates, MAC/name filter, totals, chart
  per hour, day or month, sortable device table. Offline devices stay in the history.
- **History:** starts at this version, kept 365 days, encrypted, separate per machine. Resetting a
  device's running total leaves its history alone.

## Look: simple, and the chart is the control

One large total, one chart, one list. The chart mirrors downloads above and uploads below a shared
baseline on the same scale. Drag across it to pick dates, click a bar to go one level deeper (month,
day, hours), and use Back to return. Selecting a device keeps the whole network as a grey shadow
behind that device's bars. Each row carries a small bar pattern of its own usage.

## Approaches considered

1. **One encrypted file per day (chosen).** Only today's small file is rewritten every 30 seconds,
   which spares the Pi's SD card, and one damaged file costs one day.
2. One encrypted file for everything: simplest, but a year of data would be rewritten every time.
3. SQLite: needs new native packages for encryption on every platform.

The chart is drawn by the app itself, so no charting package is added.

## Pieces

| File | Job |
|------|-----|
| `Usage/UsageHistoryStore.cs` | record, save, load, query, prune |
| `Usage/UsageReport.cs` | query result: buckets and per-device series |
| `Usage/UsageRange.cs` | date presets and the period caption |
| `Usage/UsageChart.cs`, `Usage/UsageSpark.cs` | drawing and chart interaction |
| `UsageWindow.axaml(.cs)` | the dashboard |
| `DeviceListView.cs` | sort, filter and in-place list sync (pure logic) |
| `AppSettingsStore.cs` | remembered app options |
| `SecureFile.cs` | never replace a key because of a temporary read error; owner-only from creation |

## Must hold

- The traffic loop also forwards packets on Windows, so recording must never wait for the disk.
- File names and dates use the invariant culture (some locales use another calendar).
- The gateway is not recorded: its traffic is the other side of a device's traffic.
- A file that cannot be read right now must not be overwritten with less data.
