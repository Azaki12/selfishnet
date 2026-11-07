# NetControl — Real Bandwidth Throttling + UI Redesign

**Date:** 2026-11-07
**Branch:** kelpfish
**Status:** Design (awaiting review)

## 1. Context & Intent

NetControl is a cross-platform (.NET 8 / Avalonia) LAN diagnostics tool that
discovers devices, performs ARP redirection (MITM), and is meant to throttle or
block per-device bandwidth. It is used on networks the operator owns or is
authorized to administer.

Two problems motivate this work:

1. **Throttling does not work on Windows — it only blocks.** The per-device
   KB/s cap has no effect; only the "Block" action does anything.
2. **The UI has leftover Spanish text and a cramped layout** that is hard to
   read. The owner wants a cleaner, fully-English interface.

The owner is not a networking expert and has delegated technical correctness.
This spec therefore errs toward safety (clean restore, fail-open forwarding) and
explains the mechanism in plain terms.

### Root cause of problem 1 (confirmed by reading the code)

- `BandwidthThrottlerFactory` returns platform backends: Linux `tc`, macOS
  `dummynet`, and **Windows → `TokenBucketThrottler`**.
- `TokenBucketThrottler` is an in-memory meter with an `AllowPacket()` method
  that **nothing in the codebase ever calls.** It is dead code.
- Separately, "Redirect" relies on IP forwarding to pass a victim's traffic
  through this PC. Windows does **not** forward by default, so on Windows a
  redirected device's traffic is effectively black-holed (looks like a block),
  and there is no code path that would meter it even if it were forwarded.

So Windows needs something the app does not have: a userland component that
**forwards** a redirected device's packets *and* **meters** them.

## 2. Goals / Non-Goals

### Goals
- A per-device **download** cap and a separate **upload** cap, in KB/s, that
  actually limit throughput on **Windows**.
- Redirected devices with no cap keep working (full-speed pass-through), i.e.
  "Redirect/Limit" stops behaving like a block.
- Safe teardown: stopping spoof or exiting restores ARP tables and forwarding
  cleanly; failures forward rather than drop (no accidental outage).
- A redesigned, fully-English main window that is easier to read, with room for
  per-direction live speed + cap.

### Non-Goals
- Rewriting the Linux `tc` / macOS `dummynet` shapers. They keep working; the
  interface change below is applied to them best-effort (see §5).
- IPv6 shaping (the tool is IPv4-only today; unchanged).
- Delay-based shaping / fair queueing. We use simple tail-drop metering, which
  is sufficient for TCP rate control.
- Per-application or per-port rules. Caps are per-device only.

## 3. The Forwarding + Shaping Engine (Windows) — Approach A

A new class `NetControl.Throttling.ForwardingShaper` (implements a shared
interface, see §5) runs while spoofing is active. It uses the Npcap/SharpPcap
handle the app already opens.

### 3.1 What it captures
Only frames that the ARP poisoning has redirected to us:
- Ethernet `dst == LocalMac`, EtherType IPv4 (`0x0800`), and
- `ip.dst != LocalIp` (packets meant to pass *through* us), and
- `eth.src != LocalMac` (ignore frames we re-injected — loop guard).

Non-redirected devices are not poisoned, so their traffic never reaches us;
the engine only ever sees traffic for devices the operator chose to control.

### 3.2 Classification & metering
For each captured frame, with the set of managed devices (IP → PC) in hand:
- If `ip.src` is a managed device IP → this is that device's **upload**.
  Meter against its **upload** token bucket.
- If `ip.dst` is a managed device IP → this is its **download**.
  Meter against its **download** token bucket.
- A frame can match both only in LAN-local device↔device cases; each direction
  is metered independently against the respective device/bucket.

Metering uses the existing token-bucket math (bytes/sec rate, ~1.5s burst
capacity). `cap == 0` means unlimited → always allowed.

### 3.3 Forwarding (L2 relay)
If the bucket allows the frame:
- Rewrite `eth.src = LocalMac`.
- Rewrite `eth.dst`:
  - device → elsewhere (upload): `eth.dst = RouterMac`.
  - elsewhere → device (download): `eth.dst = <device MAC>`.
- Leave the IP/TCP/UDP payload untouched → IP/TCP/UDP checksums remain valid.
- Re-inject via the serialized `SendPacketLocked` path.

If the bucket denies the frame: **drop it** (do not forward). TCP interprets the
loss as congestion and slows down; this is the throttle.

### 3.4 Fail-open rule
Any unexpected state (unknown MAC for the required next hop, classification
miss, exception) → **forward unmodified-destination best effort or pass**, never
silently blackhole a device that is only meant to be *limited*. Blocking remains
exclusively the job of the existing "Block" ARP path, never a side effect of the
shaper. (A device in "Block" mode is poisoned to a dead MAC and is *not* handled
by the shaper at all.)

### 3.5 Threading & lifecycle
- The shaper runs on its own background thread, started by `CArp.StartSpoofing`
  and stopped by `CArp.StopSpoofing` / `Dispose`, mirroring the existing
  monitor/listener thread pattern.
- It reads the managed-device set and per-device buckets through thread-safe
  structures already used in `CArp` / `PcList`.
- On stop: stop capturing, clear buckets, and let the existing `RestoreArpTables`
  run (unchanged). No OS-level forwarding is enabled, so there is nothing to
  undo there.

### 3.6 Why not the OS forwarder / WinDivert
- Relying on Windows IP forwarding (`IPEnableRouter`) would forward at full
  speed and bypass metering entirely — it cannot shape. We deliberately do
  **not** enable it.
- WinDivert/WFP would allow delay-based shaping but adds a second signed native
  driver alongside Npcap. Not worth the packaging/signing cost here.

## 4. Data Model Changes (`PC.cs`)

Replace the single cap with two:
- `int DownloadLimitKb` (0 = unlimited)
- `int UploadLimitKb` (0 = unlimited)
- `BandwidthLimitKb` is removed; `BandwidthLimitDisplay` split into
  `DownloadLimitDisplay` / `UploadLimitDisplay` (or dropped if unused by the new
  UI).
- `IsThrottlingEnabled` semantics unchanged (enabled when `CanControl && Redirect`).

`Redirect`/`Block` mutual-exclusion logic is unchanged. In the UI, "Redirect"
is surfaced as **Limit**.

## 5. Throttler Interface Change (`IBandwidthThrottler`)

```
void SetLimit(IPAddress ip, int downKbps, int upKbps);  // 0 = unlimited for that direction
void RemoveLimit(IPAddress ip);
void ResetAll();
```

- **Windows:** backed by `ForwardingShaper` — honors both directions natively.
- **Linux (`tc`) / macOS (`dummynet`):** signature updated; implementation
  best-effort. Minimum viable mapping: apply the **download** value to the
  existing device-facing class and treat `up` as a second class where the
  backend supports it, otherwise document that Linux/mac currently shape the
  combined/download path. (These platforms already "worked"; we are not
  regressing them, only adapting the call site.)
- `TokenBucketThrottler` keeps its two buckets per IP (down/up) and exposes
  `AllowPacket(ip, bytes, isDownload)` for the shaper to call.

`CArp.UpdateDeviceBandwidthLimit` and the `SpoofLoop` call sites are updated to
pass both values.

## 6. UI Redesign (`MainWindow.axaml`, `App.axaml`, code-behind)

Keep the existing dark theme and brushes. Full English. Layout:

```
┌ NetControl ───────────────────────  [Interface ▼]  [Scan]  [● Start Spoof] ┐
│ 12 Devices   ·   3 Limited   ·   1 Blocked   ·   Gateway 192.168.1.1        │
├──────────────────────────────┬───────────────┬───────────────┬─────────────┤
│ DEVICE                       │ DOWNLOAD      │ UPLOAD        │ CONTROL     │
├──────────────────────────────┼───────────────┼───────────────┼─────────────┤
│ 📱 iPhone — Apple            │ ↓ 1.2 MB/s    │ ↑ 240 KB/s    │ [Limit][Block] │
│    192.168.1.23 · 74:D8:3E…  │ cap[ 500 ]KB/s│ cap[  0  ]KB/s │             │
├──────────────────────────────┼───────────────┼───────────────┼─────────────┤
│ 💻 DESKTOP-PC  (You)         │ ↓ 3.4 MB/s    │ ↑ 1.1 MB/s    │  — local —  │
└──────────────────────────────┴───────────────┴───────────────┴─────────────┘
  ● Ready.                                   Local 192.168.1.10 · Subnet /24
```

Changes:
- **Device cell** merges IP + MAC + identification/badges into one two-line cell.
- **Download** and **Upload** each become a column stacking live speed + a cap
  `NumericUpDown` (enabled only in Limit mode). This resolves the cramped
  "traffic box."
- **Control** column: a mutually-exclusive **Limit / Block** toggle replacing the
  two bare checkboxes.
- The four large KPI cards collapse into a single compact summary strip
  (Devices · Limited · Blocked · Gateway).
- Replace all Spanish strings (`Interfaz`, `Escanear Red`, `TOTAL DISPOSITIVOS`,
  `INTERCEPTADOS`, `BLOQUEADOS`, `PUERTA DE ENLACE`, and the two empty-state
  lines) with English.
- Default window width increased (~1100) to give columns room.

No functional change to Scan/Spoof buttons, banners, or status pill beyond
wording and placement.

## 7. Error Handling & Safety
- Fail-open forwarding (§3.4): a limited device is never accidentally cut off.
- Loop guard on re-injected frames (§3.1).
- Clean ARP restore on stop/dispose (existing `RestoreArpTables`, unchanged).
- No OS routing flags toggled; nothing global to leave behind.
- All shaper exceptions logged and swallowed per existing engine conventions.

## 8. Testing Plan
Automated (added to `tests/NetControl.Tests`, runnable here):
- Token bucket honors separate down/up rates and refills correctly (extend
  existing `TrafficRateTests` / `AtomicAccumulatorTests`).
- Frame classifier: given a synthetic Ethernet/IPv4 frame + managed-device map,
  returns correct direction + target device; loop-guard drops own-MAC frames;
  non-managed frames pass through unchanged.
- MAC-rewrite helper produces correct `eth.src`/`eth.dst` without touching the
  IP payload (checksum bytes unchanged).

Manual (owner, on a real LAN — checklist to be provided):
- Pick a phone/laptop, set a 500 KB/s download cap, confirm a speed test is
  capped near 500 KB/s and recovers to full speed when the cap is removed.
- Confirm upload cap independently.
- Confirm "Block" still fully cuts the device.
- Confirm stopping spoof restores normal speed within a few seconds.

## 9. Risks
- Userland forwarding adds CPU load proportional to the throttled devices'
  traffic volume; acceptable for a handful of devices on a LAN.
- Re-injection timing/ordering is coarser than kernel shaping; TCP tolerates it,
  but UDP-heavy flows may see more loss at the cap. Acceptable for this tool.
- Live throttling cannot be verified in this environment; correctness of the
  classifier/rewrite/bucket is covered by unit tests, end-to-end rate behavior
  by the owner's manual checklist.
