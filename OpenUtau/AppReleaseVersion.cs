using System;
using System.Reflection;

namespace OpenUtau.App {
    public static class AppReleaseVersion {
        static readonly Assembly Assembly = typeof(AppReleaseVersion).Assembly;
        public static string Label { get; } = Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? Assembly.GetName().Version?.ToString() ?? "unknown";
        public static bool IsPrerelease => !Label.EndsWith("-Release", StringComparison.Ordinal);
    }
}
