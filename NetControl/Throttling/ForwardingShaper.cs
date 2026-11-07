using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Threading;
using SharpPcap;
using SharpPcap.LibPcap;

namespace NetControl.Throttling
{
    /// <summary>
    /// Immutable-ish snapshot of the information the shaper needs to relay a frame:
    /// our own MAC, the gateway MAC, the set of device IPs currently under control
    /// (redirected), and each controlled device's MAC for the return path.
    /// </summary>
    public sealed class RelayState
    {
        public byte[] LocalMac { get; init; }
        public byte[] RouterMac { get; init; }
        public HashSet<uint> ManagedIps { get; init; } = new();
        public Dictionary<uint, byte[]> DeviceMacByIp { get; init; } = new();
    }

    /// <summary>
    /// Userland forward-and-shape engine. While ARP spoofing is active on a platform that
    /// uses the managed <see cref="TokenBucketThrottler"/> (Windows), redirected devices'
    /// frames arrive at our NIC. This component relays each such frame to its real next hop
    /// at layer 2, metering it through the per-direction token bucket: frames that fit the
    /// rate are re-injected, frames that exceed it are dropped so the sender backs off.
    /// A redirected device with no limit is forwarded at full speed (never blocked here).
    /// </summary>
    public sealed class ForwardingShaper : IDisposable
    {
        private readonly LibPcapLiveDevice _device;
        private readonly TokenBucketThrottler _throttler;

        private volatile bool _running;
        private Thread _thread;

        public ForwardingShaper(LibPcapLiveDevice device, TokenBucketThrottler throttler)
        {
            _device = device;
            _throttler = throttler;
        }

        /// <summary>
        /// Decides whether a captured frame should be re-injected, and if so produces the
        /// rewritten frame. Pure and side-effect-free (aside from consuming token-bucket
        /// budget), so it is unit-testable without a live capture device.
        /// </summary>
        public bool TryProcess(byte[] frame, RelayState state, out byte[] outFrame)
        {
            outFrame = null;
            if (state == null) return false;
            if (!PacketRelay.TryParse(frame, state.LocalMac, out uint srcIp, out uint dstIp)) return false;

            uint managedIp;
            byte[] nextHopMac;
            bool isDownload;

            if (state.ManagedIps.Contains(dstIp))
            {
                // Internet/LAN -> controlled device : download for dstIp.
                managedIp = dstIp;
                isDownload = true;
                state.DeviceMacByIp.TryGetValue(dstIp, out nextHopMac);
            }
            else if (state.ManagedIps.Contains(srcIp))
            {
                // Controlled device -> elsewhere : upload for srcIp, next hop is the gateway.
                managedIp = srcIp;
                isDownload = false;
                nextHopMac = state.RouterMac;
            }
            else
            {
                // Not a frame for a controlled device: not ours to relay.
                return false;
            }

            // Fail-open: if we do not know the next hop right now, do not forward (and never
            // blackhole) — blocking is exclusively the ARP "Block" path, not a shaper effect.
            if (nextHopMac == null || nextHopMac.Length != 6 || state.LocalMac == null) return false;

            var ipAddr = UintToIp(managedIp);
            bool allowed = _throttler == null || _throttler.AllowPacket(ipAddr, frame.Length, isDownload);
            if (!allowed) return false; // over budget -> drop (this is the throttle)

            outFrame = PacketRelay.RewriteForward(frame, state.LocalMac, nextHopMac);
            return true;
        }

        public void Start(Func<RelayState> getState)
        {
            if (_running || _device == null || getState == null) return;
            _running = true;
            _thread = new Thread(() => CaptureLoop(getState)) { IsBackground = true };
            _thread.Start();
            Console.WriteLine("[SHAPER] Forwarding shaper started.");
        }

        public void Stop()
        {
            if (!_running) return;
            _running = false;
            _thread?.Join(TimeSpan.FromSeconds(3));
            _thread = null;
            Console.WriteLine("[SHAPER] Forwarding shaper stopped.");
        }

        private void CaptureLoop(Func<RelayState> getState)
        {
            RelayState state = SafeGetState(getState);
            long lastRefresh = Stopwatch.GetTimestamp();

            try
            {
                while (_running)
                {
                    // Refresh the managed-device snapshot at most every 500 ms.
                    if (Stopwatch.GetElapsedTime(lastRefresh).TotalMilliseconds >= 500)
                    {
                        state = SafeGetState(getState) ?? state;
                        lastRefresh = Stopwatch.GetTimestamp();
                    }

                    var status = _device.GetNextPacket(out PacketCapture pCapture);
                    if (status != GetPacketStatus.PacketRead) continue;

                    var raw = pCapture.GetPacket()?.Data;
                    if (raw == null) continue;

                    if (TryProcess(raw, state, out byte[] outFrame))
                    {
                        try { _device.SendPacket(outFrame); }
                        catch (Exception ex) { Console.WriteLine($"[SHAPER SEND ERROR] {ex.Message}"); }
                    }
                }
            }
            catch (Exception ex)
            {
                if (_running) Console.WriteLine($"[SHAPER ERROR] {ex.Message}");
            }
        }

        private static RelayState SafeGetState(Func<RelayState> getState)
        {
            try { return getState(); }
            catch { return null; }
        }

        private static IPAddress UintToIp(uint value)
        {
            return new IPAddress(new byte[]
            {
                (byte)(value >> 24),
                (byte)(value >> 16),
                (byte)(value >> 8),
                (byte)value
            });
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
