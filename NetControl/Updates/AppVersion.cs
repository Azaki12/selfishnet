using System;
using System.Reflection;
using System.Text.RegularExpressions;

namespace NetControl.Updates
{
    /// <summary>The app's own version, and the only release version format that is accepted.</summary>
    public static class AppVersion
    {
        // Strict on purpose: the version becomes part of download URLs and file names.
        private static readonly Regex Format = new(@"\Av?(\d{1,5})\.(\d{1,5})\.(\d{1,5})(\+[0-9A-Za-z.-]+)?\z", RegexOptions.CultureInvariant);

        /// <summary>Set at build time from the release tag; 0.0.0 when the build had no git tag to use.</summary>
        public static Version Current { get; } =
            TryParse(typeof(AppVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
                out Version own) ? own : new Version(0, 0, 0);

        /// <summary>Reads "v1.2.3" or "1.2.3" (build metadata ignored). Pre-releases are refused.</summary>
        public static bool TryParse(string text, out Version version)
        {
            Match m = Format.Match(text ?? "");
            version = m.Success ? new Version(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value)) : null;
            return m.Success;
        }
    }

    /// <summary>An update problem whose message is meant for the user.</summary>
    public class UpdateException : Exception
    {
        public UpdateException(string message, Exception inner = null) : base(message, inner) { }
    }
}
