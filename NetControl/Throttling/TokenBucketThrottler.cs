using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;

namespace NetControl.Throttling
{
    /// <summary>
    /// Pure C# managed Token Bucket traffic shaper with independent download and
    /// upload buckets per target IP. Operates without external binary or OS-specific
    /// dependencies; on Windows it is paired with <see cref="ForwardingShaper"/>, which
    /// relays captured frames and consults <see cref="AllowPacket"/> to decide whether
    /// a packet fits within the configured per-direction rate.
    /// </summary>
    public class TokenBucketThrottler : IBandwidthThrottler
    {
        public string InterfaceName { get; }

        private readonly ConcurrentDictionary<string, TokenBucket> _downBuckets = new();
        private readonly ConcurrentDictionary<string, TokenBucket> _upBuckets = new();
        private bool _isDisposed = false;

        public TokenBucketThrottler(string interfaceName)
        {
            InterfaceName = interfaceName ?? string.Empty;
        }

        public void SetLimit(IPAddress ip, int downKbps, int upKbps)
        {
            if (_isDisposed || ip == null) return;

            ApplyDirection(_downBuckets, ip.ToString(), downKbps);
            ApplyDirection(_upBuckets, ip.ToString(), upKbps);
        }

        private static void ApplyDirection(ConcurrentDictionary<string, TokenBucket> buckets, string ipStr, int limitKbps)
        {
            if (limitKbps <= 0)
            {
                buckets.TryRemove(ipStr, out _);
                return;
            }

            long rateBytesPerSec = (long)limitKbps * 1024;
            // Allow up to 1.5 seconds worth of burst capacity
            long maxCapacity = Math.Max(rateBytesPerSec * 3 / 2, 4096);

            buckets.AddOrUpdate(
                ipStr,
                _ => new TokenBucket(rateBytesPerSec, maxCapacity),
                (_, existing) =>
                {
                    existing.UpdateRate(rateBytesPerSec, maxCapacity);
                    return existing;
                });
        }

        public void RemoveLimit(IPAddress ip)
        {
            if (_isDisposed || ip == null) return;
            _downBuckets.TryRemove(ip.ToString(), out _);
            _upBuckets.TryRemove(ip.ToString(), out _);
        }

        /// <summary>
        /// Evaluates whether a packet of the given size should be allowed through for the
        /// given direction. Returns true when allowance is available or the direction is
        /// not throttled; returns false when the packet exceeds the rate-limit budget.
        /// </summary>
        public bool AllowPacket(IPAddress ip, int packetSizeBytes, bool isDownload)
        {
            if (_isDisposed || ip == null) return true;

            var buckets = isDownload ? _downBuckets : _upBuckets;
            if (buckets.TryGetValue(ip.ToString(), out var bucket))
            {
                return bucket.TryConsume(packetSizeBytes);
            }

            return true;
        }

        public void ResetAll()
        {
            _downBuckets.Clear();
            _upBuckets.Clear();
        }

        public void Dispose()
        {
            if (!_isDisposed)
            {
                _isDisposed = true;
                ResetAll();
            }
            GC.SuppressFinalize(this);
        }

        private sealed class TokenBucket
        {
            private long _rateBytesPerSec;
            private long _capacity;
            private double _tokens;
            private long _lastRefillTicks;
            private readonly object _bucketLock = new();

            public TokenBucket(long rateBytesPerSec, long capacity)
            {
                _rateBytesPerSec = rateBytesPerSec;
                _capacity = capacity;
                _tokens = capacity;
                _lastRefillTicks = Stopwatch.GetTimestamp();
            }

            public void UpdateRate(long newRateBytesPerSec, long newCapacity)
            {
                lock (_bucketLock)
                {
                    _rateBytesPerSec = newRateBytesPerSec;
                    _capacity = newCapacity;
                    if (_tokens > _capacity)
                    {
                        _tokens = _capacity;
                    }
                }
            }

            public bool TryConsume(int bytes)
            {
                lock (_bucketLock)
                {
                    long now = Stopwatch.GetTimestamp();
                    double elapsedSeconds = (double)(now - _lastRefillTicks) / Stopwatch.Frequency;
                    _lastRefillTicks = now;

                    // Refill tokens
                    _tokens = Math.Min(_capacity, _tokens + elapsedSeconds * _rateBytesPerSec);

                    if (_tokens >= bytes)
                    {
                        _tokens -= bytes;
                        return true;
                    }

                    return false;
                }
            }
        }
    }
}
