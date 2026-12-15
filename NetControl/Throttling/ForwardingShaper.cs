using System;
using System.Collections.Generic;
using System.Net;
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
    /// frames arrive at our NIC. This component decides, per captured frame, whether to
    /// re-inject it to its real next hop (metering it through the per-direction token
    /// bucket) or to drop it so the sender backs off. A redirected device with no limit is
    /// forwarded at full speed (never blocked here).
    ///
    /// It owns no capture handle of its own: the caller drives it from an existing capture
    /// loop and sends the rewritten frame on an existing send path. This keeps the number of
    /// concurrent pcap handles on the adapter low — important on Wi-Fi drivers, which often
    /// reject a third simultaneous handle and would otherwise leave redirected traffic
    /// black-holed (indistinguishable from a block).
    /// </summary>
    public sealed class ForwardingShaper
    {
        private readonly TokenBucketThrottler _throttler;

        /// <summary>
        /// The <paramref name="device"/> parameter is retained for source compatibility but
        /// is no longer used — the shaper does not open or own a capture handle.
        /// </summary>
        public ForwardingShaper(LibPcapLiveDevice device, TokenBucketThrottler throttler)
        {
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
    }
}
