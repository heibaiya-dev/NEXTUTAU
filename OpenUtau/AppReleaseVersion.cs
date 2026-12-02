using System.Reflection;
using System.Text.RegularExpressions;

namespace OpenUtau.App {
    public static class AppReleaseVersion {
        static readonly Assembly Assembly = typeof(AppReleaseVersion).Assembly;
        public static string Label { get; } = Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? Assembly.GetName().Version?.ToString() ?? "unknown";
        public static bool IsPrerelease { get; } = Regex.IsMatch(Label, @"-(?:Alpha|Beta|Canary|Snapshot)V[0-9]+\z", RegexOptions.CultureInvariant);
    }
}
