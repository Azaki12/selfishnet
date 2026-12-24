using System;
using System.Collections.Generic;

namespace NetControl.Usage
{
    /// <summary>One bar of the chart: an hour, a day, or the part of a month inside the range.</summary>
    public record UsageBucket(DateOnly From, DateOnly To, int? Hour)
    {
        public string Caption
        {
            get
            {
                if (Hour is int h) return $"{h:00}:00 – {h:00}:59";
                if (From == To) return UsageRange.Format(From, "ddd d MMM");
                return new UsageRange(From, To).Caption;
            }
        }

        /// <summary>Compact label for the axis.</summary>
        public string AxisLabel => Hour is int h ? $"{h:00}:00"
            : UsageRange.Format(From, From == To ? "d MMM" : "MMM yy");
    }

    /// <summary>One device's traffic, with an entry per bucket of the report it belongs to.</summary>
    public class UsageSeries
    {
        public string Mac { get; init; }
        public string Name { get; set; }
        public long[] Down { get; init; }
        public long[] Up { get; init; }
        public long TotalDown { get; set; }
        public long TotalUp { get; set; }
        public long Total => TotalDown + TotalUp;
    }

    public class UsageReport
    {
        public UsageRange Range { get; init; }
        public IReadOnlyList<UsageBucket> Buckets { get; init; }
        public IReadOnlyList<UsageSeries> Devices { get; init; }
    }
}
