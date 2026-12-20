using System;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;

namespace OpenUtau.App {
    public static class AppReleaseVersion {
        static readonly Assembly Assembly = typeof(AppReleaseVersion).Assembly;
        public static string Label { get; } = Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? Assembly.GetName().Version?.ToString() ?? "unknown";
        public static string PackageVersion { get; } = Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .First(a => a.Key == "NextUtauPackageVersion").Value!;
        public static string DisplayName { get; } = Assembly.GetCustomAttribute<AssemblyProductAttribute>()?.Product ?? "NEXTUTAU";
        public static bool IsAuroraBuild { get; } = Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Any(metadata =>
            metadata.Key == "NextUtauBuildName" && string.Equals(metadata.Value, "Aurora", StringComparison.OrdinalIgnoreCase));
        public static bool IsPrerelease { get; } = Regex.IsMatch(Label, @"-(?:Alpha|Beta|Canary|Snapshot)V[0-9]+(?:\.[0-9]+)?\z", RegexOptions.CultureInvariant);
    }
}
