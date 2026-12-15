using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;

namespace NetControl
{
    /// <summary>Callback when a device is detected or removed.</summary>
    public delegate void OnDeviceEvent(PC pc);

    public class PcList : IDisposable
    {
        private OnDeviceEvent _onDeviceAdded;
        private OnDeviceEvent _onDeviceRemoved;
        private IDeviceIdentifierService _identifierService;

        private readonly object _syncLock = new();
        private readonly List<PC> _devices = new();

        /// <summary>
        /// Returns a thread-safe snapshot (array copy) for external iteration.
        /// </summary>
        public IReadOnlyList<PC> Devices
        {
            get
            {
                lock (_syncLock)
                {
                    return _devices.ToArray();
                }
            }
        }

        public bool AddDevice(PC pc)
        {
            if (pc?.Ip == null) return false;

            bool isNew = false;
            bool matched = false;
            List<PC> displaced = null; // stale entries evicted because their IP was reassigned
            lock (_syncLock)
            {
                // Primary identity is the MAC address. A device keeps its managed state
                // (limit/block/usage, all saved per MAC) across IP changes — DHCP renewals,
                // reconnects, or a device deliberately releasing its lease — because we match
                // the existing entry by MAC and just move it to the new IP. This is what
                // stops an IP change from bypassing a rule.
                if (pc.Mac != null)
                {
                    foreach (PC item in _devices)
                    {
                        if (item.Mac != null && item.Mac.Equals(pc.Mac))
                        {
                            item.TimeSinceLastArp = DateTime.Now;
                            if (pc.Ip != null && !pc.Ip.Equals(item.Ip))
                            {
                                item.Ip = pc.Ip; // follow the device to its new address
                                // Evict any other entry that was holding this IP (the old
                                // occupant has moved or left); it would otherwise be a ghost.
                                displaced = EvictOthersWithIpNoLock(pc.Ip, keep: item);
                            }
                            if (pc.IsGateway && !item.IsGateway) item.IsGateway = true;
                            if (pc.IsLocalPc && !item.IsLocalPc) item.IsLocalPc = true;
                            matched = true;
                            break;
                        }
                    }
                }

                // Fallback: match by IP only when the MAC is unknown on one side. A known but
                // DIFFERENT MAC at the same IP means a new physical device took that address,
                // so we must NOT reuse the old entry's rules — fall through and add it fresh.
                if (!matched)
                {
                    foreach (PC item in _devices)
                    {
                        if (item.Ip != null && item.Ip.Equals(pc.Ip) &&
                            (item.Mac == null || pc.Mac == null || item.Mac.Equals(pc.Mac)))
                        {
                            item.TimeSinceLastArp = DateTime.Now;
                            if (pc.Mac != null && item.Mac == null) item.Mac = pc.Mac;
                            if (pc.IsGateway && !item.IsGateway) item.IsGateway = true;
                            if (pc.IsLocalPc && !item.IsLocalPc) item.IsLocalPc = true;
                            matched = true;
                            break;
                        }
                    }
                }

                if (!matched)
                {
                    _devices.Add(pc);
                    isNew = true;
                }
            }

            // Invoke callbacks outside the lock to prevent UI thread deadlocks.
            FireRemovals(displaced);

            if (isNew)
            {
                _onDeviceAdded?.Invoke(pc);

                // Fire-and-forget device identification (OUI + DNS + heuristic)
                if (_identifierService != null)
                {
                    _ = _identifierService.IdentifyDeviceAsync(pc, CancellationToken.None);
                }
            }

            return isNew;
        }

        /// <summary>
        /// Removes every device (other than <paramref name="keep"/>) currently holding
        /// <paramref name="ip"/>. Caller must hold <see cref="_syncLock"/>. Returns the
        /// evicted entries so the caller can fire removal callbacks outside the lock.
        /// </summary>
        private List<PC> EvictOthersWithIpNoLock(IPAddress ip, PC keep)
        {
            List<PC> removed = null;
            for (int i = _devices.Count - 1; i >= 0; i--)
            {
                PC d = _devices[i];
                if (!ReferenceEquals(d, keep) && d.Ip != null && d.Ip.Equals(ip))
                {
                    (removed ??= new List<PC>()).Add(d);
                    _devices.RemoveAt(i);
                }
            }
            return removed;
        }

        private void FireRemovals(List<PC> removed)
        {
            if (removed == null) return;
            foreach (PC pc in removed) _onDeviceRemoved?.Invoke(pc);
        }

        public bool RemoveDevice(PC pc)
        {
            if (pc?.Ip == null) return false;
            PC found = null;
            lock (_syncLock)
            {
                for (int i = 0; i < _devices.Count; i++)
                {
                    if (_devices[i].Ip != null && _devices[i].Ip.Equals(pc.Ip))
                    {
                        found = _devices[i];
                        _devices.RemoveAt(i);
                        break;
                    }
                }
            }

            if (found != null)
            {
                _onDeviceRemoved?.Invoke(found);
                return true;
            }
            return false;
        }

        public PC GetRouter()
        {
            lock (_syncLock)
            {
                foreach (PC item in _devices)
                {
                    if (item.IsGateway) return item;
                }
            }
            return null;
        }

        public PC GetLocalPC()
        {
            lock (_syncLock)
            {
                foreach (PC item in _devices)
                {
                    if (item.IsLocalPc) return item;
                }
            }
            return null;
        }

        public PC GetDeviceByIp(IPAddress ip)
        {
            if (ip == null) return null;
            lock (_syncLock)
            {
                foreach (PC item in _devices)
                {
                    if (item.Ip != null && item.Ip.Equals(ip))
                        return item;
                }
            }
            return null;
        }

        public PC GetDeviceByIp(byte[] ip)
        {
            if (ip == null) return null;
            lock (_syncLock)
            {
                foreach (PC item in _devices)
                {
                    if (item.Ip != null && Tools.AreValuesEqual(item.Ip.GetAddressBytes(), ip))
                        return item;
                }
            }
            return null;
        }

        public PC GetDeviceByMac(byte[] mac)
        {
            if (mac == null) return null;
            lock (_syncLock)
            {
                foreach (PC item in _devices)
                {
                    if (item.Mac != null && Tools.AreValuesEqual(item.Mac.GetAddressBytes(), mac))
                        return item;
                }
            }
            return null;
        }

        public void ResetAllPacketCounts()
        {
            lock (_syncLock)
            {
                foreach (PC item in _devices)
                {
                    item.BytesReceived = 0;
                    item.BytesSent = 0;
                }
            }
        }

        public void SetOnDeviceAdded(OnDeviceEvent callback)
        {
            _onDeviceAdded += callback;
        }

        public void SetOnDeviceRemoved(OnDeviceEvent callback)
        {
            _onDeviceRemoved += callback;
        }

        public void SetIdentifierService(IDeviceIdentifierService service)
        {
            _identifierService = service;
        }

        public void Clear()
        {
            lock (_syncLock)
            {
                _devices.Clear();
            }
        }

        public void Dispose()
        {
            Clear();
            GC.SuppressFinalize(this);
        }
    }
}
