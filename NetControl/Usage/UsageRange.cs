using System;
using System.Globalization;

namespace NetControl.Usage
{
    public enum UsagePreset { Today, Last7Days, Last30Days, ThisMonth, All }

    /// <summary>An inclusive range of local calendar days.</summary>
    public readonly record struct UsageRange(DateOnly From, DateOnly To)
    {
        public static UsageRange For(UsagePreset preset, DateOnly today, DateOnly? firstDay) => preset switch
        {
            UsagePreset.Today => new UsageRange(today, today),
            UsagePreset.Last7Days => new UsageRange(today.AddDays(-6), today),
            UsagePreset.Last30Days => new UsageRange(today.AddDays(-29), today),
            UsagePreset.ThisMonth => new UsageRange(new DateOnly(today.Year, today.Month, 1), today),
            _ => new UsageRange(firstDay is DateOnly first && first < today ? first : today, today)
        };

        /// <summary>Short text for the period, for example "18 – 24 Dec 2026".</summary>
        public string Caption
        {
            get
            {
                if (From == To) return Format(To, "ddd d MMM yyyy");
                string start = From.Year != To.Year ? "d MMM yyyy" : From.Month != To.Month ? "d MMM" : "%d";
                return $"{Format(From, start)} – {Format(To, "d MMM yyyy")}";
            }
        }

        // Always the Gregorian calendar, whatever the system locale uses.
        internal static string Format(DateOnly day, string format) => day.ToString(format, CultureInfo.InvariantCulture);
    }
}
