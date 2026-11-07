# NetControl Real Throttling + UI Redesign Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Make per-device download/upload bandwidth caps actually limit throughput on Windows, and ship a cleaner, fully-English main window.

**Architecture:** Replace the single per-device cap with separate download/upload caps throughout the model and throttler interface. Add a userland `ForwardingShaper` that, while spoofing on Windows, relays each redirected device's frames at L2 and meters them through per-direction token buckets (drop when over cap = throttle). Redesign `MainWindow.axaml` around a merged device cell and per-direction speed+cap columns.

**Tech Stack:** .NET 8, Avalonia UI, SharpPcap over Npcap, xUnit.

**Spec:** `docs/superpowers/specs/2026-11-07-netcontrol-throttling-and-ui-redesign-design.md`

## Global Constraints

- Target framework: .NET 8.0 (LTS); language/runtime unchanged.
- Packet capture/inject via SharpPcap/`LibPcapLiveDevice` only; no new native driver (no WinDivert).
- IPv4 only (EtherType `0x0800`); non-IPv4 frames are ignored, never crash.
- Do NOT enable OS IP forwarding / `IPEnableRouter` anywhere.
- UI copy is English only. Keep the existing dark theme brushes defined in `App.axaml`; do not introduce new color literals where a brush exists.
- Branding stays "NetControl".
- Windows x64 is the primary platform for the new engine; Linux `tc` / macOS `dummynet` must still compile and keep working (no regression), adapted best-effort to the new signature.

## Review Focus

- **Limited-but-uncapped device (cap = 0) must still forward, not block** — a redirected device with no cap set must pass traffic at full speed. Pinned in Task 3.
- **Loop guard** — a frame whose `eth.src == LocalMac` (our own re-injection) must never be re-forwarded. Pinned in Task 2.
- **Missing next-hop MAC (fail-open)** — if the required next-hop MAC (router or device) is unknown at that instant, the shaper must not silently blackhole a *limited* device. Pinned in Task 3.
- **Non-IPv4 / unmanaged / malformed frame** — ARP, IPv6, runt, or a frame for an unmanaged IP reaching the capture must be classified "not forwardable" and ignored without exception. Pinned in Task 2.
- **Stop restores speed** — stopping spoof clears all buckets and stops the shaper so devices return to full speed. Pinned in Task 4.

---

### Task 1: Separate download/upload caps (model, interface, token buckets)

**Files:**
- Modify: `NetControl/PC.cs` (replace `BandwidthLimitKb`/`BandwidthLimitDisplay`)
- Modify: `NetControl/Throttling/IBandwidthThrottler.cs`
- Modify: `NetControl/Throttling/TokenBucketThrottler.cs`
- Modify: `NetControl/Throttling/LinuxTcThrottler.cs` (signature only, best-effort)
- Modify: `NetControl/Throttling/MacDummynetThrottler.cs` (signature only, best-effort)
- Modify: `NetControl/CArp.cs` (`UpdateDeviceBandwidthLimit`, `SpoofLoop`, `OnDeviceAddedForThrottling` property names)
- Test: `tests/NetControl.Tests/TrafficRateTests.cs` (extend)

**Interfaces:**
- Produces:
  - `PC.DownloadLimitKb : int` and `PC.UploadLimitKb : int` (both 0 = unlimited; clamped `>= 0`; raise `PropertyChanged`).
  - `IBandwidthThrottler.SetLimit(IPAddress ip, int downKbps, int upKbps)` (replaces the single-arg overload).
  - `TokenBucketThrottler.AllowPacket(IPAddress ip, int packetSizeBytes, bool isDownload) : bool` — consults the per-direction bucket; returns `true` when that direction has no bucket (unlimited).

- [ ] **Step 1: Write failing tests** in `TrafficRateTests.cs`:
  - `SetLimit_DownOnly_ThrottlesDownloadNotUpload`: after `SetLimit(ip, 100, 0)`, repeated `AllowPacket(ip, 1024, isDownload:true)` eventually returns `false` within one second's budget, while `AllowPacket(ip, 1024, isDownload:false)` always returns `true`.
  - `SetLimit_SeparateRates_EachDirectionIndependent`: `SetLimit(ip, 50, 200)` yields a stricter allowance for download than upload over a fixed drain loop.
  - `AllowPacket_NoLimit_AlwaysTrue`: with no `SetLimit`, both directions return `true`.
- [ ] **Step 2: Run tests, verify they fail to compile/pass**

Run: `dotnet test tests/NetControl.Tests --filter TrafficRateTests`
Expected: FAIL (new signature/method missing).

- [ ] **Step 3: Implement the model + interface + token buckets**
  - `PC`: replace `BandwidthLimitKb` with `DownloadLimitKb` and `UploadLimitKb` (same clamp + notify pattern as the old property); update `IsThrottlingEnabled` unchanged. Remove `BandwidthLimitDisplay` (new UI binds the two values directly).
  - `IBandwidthThrottler.SetLimit` → three-arg signature.
  - `TokenBucketThrottler`: keep two `ConcurrentDictionary<string, TokenBucket>` (`_downBuckets`, `_upBuckets`); `SetLimit` sets/removes each direction (0 removes that direction); add `AllowPacket(ip, bytes, isDownload)` selecting the dict; `RemoveLimit`/`ResetAll` clear both.
  - `LinuxTcThrottler.SetLimit(ip, down, up)` / `MacDummynetThrottler.SetLimit(ip, down, up)`: best-effort — use `down > 0 ? down : up` as the existing single-class rate; leave the rest of each file unchanged. (Documented limitation per spec §5.)
  - `CArp`: in `OnDeviceAddedForThrottling` watch `nameof(PC.DownloadLimitKb)` and `nameof(PC.UploadLimitKb)` instead of `BandwidthLimitKb`; in `UpdateDeviceBandwidthLimit` and `SpoofLoop` call `SetLimit(ip, target.DownloadLimitKb, target.UploadLimitKb)` and treat "either > 0" as "has a limit".
- [ ] **Step 4: Run tests, verify pass**

Run: `dotnet test tests/NetControl.Tests --filter TrafficRateTests`
Expected: PASS.

- [ ] **Step 5: Verify whole solution still builds**

Run: `dotnet build NetControl.sln`
Expected: Build succeeded.

- [ ] **Step 6: Commit** (`feat(throttle): separate download/upload caps in model and throttlers`)

---

### Task 2: Packet relay pure logic (classify + L2 rewrite)

**Files:**
- Create: `NetControl/Throttling/PacketRelay.cs`
- Test: `tests/NetControl.Tests/PacketRelayTests.cs`

**Interfaces:**
- Consumes: nothing from other tasks.
- Produces (static helpers; all operate on raw Ethernet/IPv4 frame byte arrays, big-endian fields at the offsets already used in `CArp.TrafficMonitorLoop`):
  - `PacketRelay.TryParse(byte[] frame, byte[] localMac, out uint srcIp, out uint dstIp) : bool` — returns `false` (ignored) when: frame length < 34; EtherType not `0x0800`; or `eth.src == localMac` (loop guard). Otherwise fills `srcIp`/`dstIp` from offsets 26–29 / 30–33 and returns `true`.
  - `PacketRelay.RewriteForward(byte[] frame, byte[] localMac, byte[] nextHopMac) : byte[]` — returns a copy with `eth.dst = nextHopMac` (bytes 0–5) and `eth.src = localMac` (bytes 6–11); bytes 12+ (IP payload) untouched.

- [ ] **Step 1: Write failing tests** in `PacketRelayTests.cs`:
  - `TryParse_Ipv4Frame_ReturnsIpsBigEndian`: a crafted 60-byte IPv4 frame yields the expected `srcIp`/`dstIp` integers.
  - `TryParse_OwnMacSource_ReturnsFalse`: frame with `eth.src == localMac` → `false` (loop guard).
  - `TryParse_NonIpv4_ReturnsFalse`: EtherType `0x0806` (ARP) → `false`.
  - `TryParse_RuntFrame_ReturnsFalse`: 20-byte frame → `false`, no exception.
  - `RewriteForward_SetsMacsPreservesPayload`: dst/src MAC bytes updated; bytes 12..end byte-for-byte identical to input.
- [ ] **Step 2: Run tests, verify fail**

Run: `dotnet test tests/NetControl.Tests --filter PacketRelayTests`
Expected: FAIL (type missing).

- [ ] **Step 3: Implement `PacketRelay`** per the Interfaces block (pure byte math; no allocations beyond the returned copy).
- [ ] **Step 4: Run tests, verify pass**

Run: `dotnet test tests/NetControl.Tests --filter PacketRelayTests`
Expected: PASS.

- [ ] **Step 5: Commit** (`feat(throttle): add PacketRelay frame classify + L2 rewrite helpers`)

---

### Task 3: ForwardingShaper decision + capture loop

**Files:**
- Create: `NetControl/Throttling/ForwardingShaper.cs`
- Test: `tests/NetControl.Tests/ForwardingShaperTests.cs`

**Interfaces:**
- Consumes: `PacketRelay` (Task 2); `TokenBucketThrottler.AllowPacket` (Task 1).
- Produces:
  - `RelayState` (plain class): `byte[] LocalMac; byte[] RouterMac; HashSet<uint> ManagedIps; Dictionary<uint, byte[]> DeviceMacByIp;`
  - `ForwardingShaper(LibPcapLiveDevice device, TokenBucketThrottler throttler)`.
  - `ForwardingShaper.Start(Func<RelayState> getState)` / `Stop()` — background capture thread; refreshes state at most every 500 ms.
  - `ForwardingShaper.TryProcess(byte[] frame, RelayState state, out byte[] outFrame) : bool` — the testable decision: returns `true` with `outFrame` set when the frame should be re-injected; `false` (drop/ignore) otherwise.

  `TryProcess` logic: `PacketRelay.TryParse` fails → `false`. If `dstIp ∈ ManagedIps` → download for `dstIp`, next hop = `DeviceMacByIp[dstIp]`, direction `isDownload:true`. Else if `srcIp ∈ ManagedIps` → upload for `srcIp`, next hop = `RouterMac`, `isDownload:false`. Else → `false`. If next-hop MAC is null/unknown → `false` (fail-open: not our frame to shape right now; it is never the *block* path). Call `throttler.AllowPacket(managedIp, frame.Length, isDownload)`; if `false` → drop (`return false`); if `true` → `outFrame = PacketRelay.RewriteForward(frame, LocalMac, nextHop)`, `return true`.

- [ ] **Step 1: Write failing tests** in `ForwardingShaperTests.cs` (construct shaper with `device: null` — only `TryProcess` is exercised, never `Start`):
  - `TryProcess_DownloadUnderCap_ForwardsToDeviceMac`: managed device with a generous cap; download frame → `true`, `outFrame` dst == device MAC, src == local MAC.
  - `TryProcess_UploadFrame_ForwardsToRouterMac`: frame from managed device → `true`, dst == router MAC.
  - `TryProcess_NoCap_StillForwards` (Review Focus): managed device in state but **no** `SetLimit` → `true` (forwards at full speed, not blocked).
  - `TryProcess_OverCap_Drops`: tiny cap, drain the bucket, next frame → `false`.
  - `TryProcess_UnknownNextHopMac_DoesNotForward` (Review Focus): `DeviceMacByIp` missing the dst → `false`, no exception.
  - `TryProcess_UnmanagedIp_Ignored`: neither IP managed → `false`.
- [ ] **Step 2: Run tests, verify fail**

Run: `dotnet test tests/NetControl.Tests --filter ForwardingShaperTests`
Expected: FAIL (type missing).

- [ ] **Step 3: Implement `ForwardingShaper`.** `TryProcess` per Interfaces. `Start` opens nothing new (device passed in), loops `GetNextPacket` → `TryProcess` → `_device.SendPacket(outFrame)` on allow; refreshes `RelayState` via `getState()` throttled to 500 ms; `Stop` joins the thread. Wrap the loop body in try/catch and log-and-continue, matching `CArp` conventions.
- [ ] **Step 4: Run tests, verify pass**

Run: `dotnet test tests/NetControl.Tests --filter ForwardingShaperTests`
Expected: PASS.

- [ ] **Step 5: Commit** (`feat(throttle): add ForwardingShaper userland relay + metering`)

---

### Task 4: Wire the shaper into the ARP engine

**Files:**
- Modify: `NetControl/CArp.cs` (own a `ForwardingShaper`; start/stop with spoof; build `RelayState`)
- Test: `tests/NetControl.Tests/` (extend an existing suite with a `RelayState`-builder unit test)

**Interfaces:**
- Consumes: `ForwardingShaper` (Task 3), `TokenBucketThrottler` (Task 1).
- Produces: `CArp` starts a `ForwardingShaper` in `StartSpoofing` **only when** `_bandwidthThrottler is TokenBucketThrottler` (i.e. Windows / managed fallback — the platforms that need userland forwarding), using a second `LibPcapLiveDevice` handle (mirroring `StartTrafficMonitor`) with BPF filter `"ip and ether dst <localMac> and not ether src <localMac>"`. Stops it in `StopSpoofing`/`Dispose` before `RestoreArpTables`.
  - `CArp.BuildRelayState() : RelayState` — snapshot of `LocalMac`, `RouterMac`, and every `PC` with `Redirect && CanControl && Mac != null` as `ManagedIps` + `DeviceMacByIp`.

- [ ] **Step 1: Write failing test**: `BuildRelayState_IncludesOnlyRedirectedControllableDevices` — given a `PcList` with a local PC, gateway, a redirected device, and a plain device, the returned `ManagedIps` contains only the redirected controllable device and `DeviceMacByIp` maps its IP→MAC.
- [ ] **Step 2: Run test, verify fail**

Run: `dotnet test tests/NetControl.Tests --filter BuildRelayState`
Expected: FAIL.

- [ ] **Step 3: Implement** `BuildRelayState` and the start/stop wiring in `CArp`. Shaper lifetime strictly within spoofing; `StopSpoofing` stops shaper, then existing `_bandwidthThrottler.ResetAll()` + `RestoreArpTables()` run (restores speed — Review Focus).
- [ ] **Step 4: Run test + full build**

Run: `dotnet test tests/NetControl.Tests --filter BuildRelayState` then `dotnet build NetControl.sln`
Expected: PASS + Build succeeded.

- [ ] **Step 5: Commit** (`feat(engine): run ForwardingShaper during spoof on managed-throttler platforms`)

---

### Task 5: UI redesign + full English

**Files:**
- Modify: `NetControl/MainWindow.axaml` (layout + copy)
- Modify: `NetControl/MainWindow.axaml.cs` (summary strip bindings; remove `BandwidthLimitKb` references; rename metric labels if needed)
- Modify: `NetControl/App.axaml` (only if a new style/brush is genuinely needed, e.g. a segmented toggle)
- Test: build + manual (XAML has no unit tests)

**Interfaces:**
- Consumes: `PC.DownloadLimitKb` / `PC.UploadLimitKb` (Task 1), existing `DownloadSpeedFormatted` / `UploadSpeedFormatted`, `IsThrottlingEnabled`, `Redirect`, `Block`, `CanControl`.

- [ ] **Step 1: Rewrite `MainWindow.axaml`** per spec §6:
  - Replace all Spanish strings with English: `Interfaz:`→`Interface:`, `Escanear Red`→`Scan Network`, `TOTAL DISPOSITIVOS`→`TOTAL DEVICES`, `INTERCEPTADOS`→`LIMITED`, `BLOQUEADOS`→`BLOCKED`, `PUERTA DE ENLACE`→`GATEWAY`, empty-state heading→`No devices detected`, empty-state body→`Select a network interface above and click 'Scan Network' to begin ARP discovery.`
  - Collapse the 4 KPI card grid into one compact horizontal summary strip (Devices · Limited · Blocked · Gateway) bound to the existing `TotalDevicesCount`/`SpoofedCount`/`BlockedCount`/`GatewayIpDisplay`.
  - Device row template: merged **Device** cell (label + badges on line 1, `IP · MAC` monospace muted on line 2); **Download** column = `↓ speed` + `NumericUpDown` bound to `DownloadLimitKb` (`IsEnabled={Binding IsThrottlingEnabled}`); **Upload** column = `↑ speed` + `NumericUpDown` bound to `UploadLimitKb`; **Control** column = Limit (binds `Redirect`) + Block (binds `Block`) as two styled toggle buttons/checkboxes.
  - Widen default window to ~1100; update header grid column defs to match the row template.
- [ ] **Step 2: Update `MainWindow.axaml.cs`** — remove any `BandwidthLimitKb` reference; keep metric recalculation (rename `SpoofedCount` usage to the "Limited" label only in XAML, property name may stay). Ensure no dangling bindings.
- [ ] **Step 3: Build and run**

Run: `dotnet build NetControl.sln`
Expected: Build succeeded, no XAML binding/compile errors.

- [ ] **Step 4: Manual visual check** (operator): launch app, confirm English throughout, columns readable, cap boxes enable only in Limit mode.
- [ ] **Step 5: Commit** (`feat(ui): English redesign with per-direction speed/cap columns`)

---

## Notes for the implementer
- Follow existing threading conventions in `CArp` (background threads, `Join` with timeout, log-and-continue).
- Do not touch `RestoreArpTables` / ARP packet construction logic.
- Keep the Linux/macOS throttler bodies otherwise intact; only the method signature and the one rate expression change.
