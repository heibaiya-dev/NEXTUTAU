using System;
using Avalonia;
using Avalonia.Platform;
using Avalonia.Styling;
using OpenUtau.Colors;
using OpenUtau.Core.Util;

namespace OpenUtau.App.Theme {
    /// <summary>
    /// Supplies the platform theme and forwards platform changes without polling.
    /// </summary>
    internal static class SystemThemeController {
        static readonly object SyncRoot = new();
        static Application? subscribedApplication;
        static IPlatformSettings? subscribedPlatformSettings;
        static Action<ThemeVariant>? applyTheme;
        static bool isApplying;
        static ThemeVariant? lastPlatformVariant;

        /// <summary>
        /// Keeps the configured manual theme as the fallback when following is disabled.
        /// </summary>
        internal static string ResolveThemeName(bool followSystem, string configured, ThemeVariant platform) {
            if (!followSystem) {
                return configured;
            }
            return platform == ThemeVariant.Dark
                ? BuiltInThemeLoader.DarkThemeName
                : BuiltInThemeLoader.LightThemeName;
        }

        internal static void SetTheme(Application application, Action<ThemeVariant> apply) {
            EnsureSubscribed(application, apply);
            // Explicit SetTheme calls may also carry updated tint/temperature resources.
            ApplyTheme(application, GetPlatformThemeVariant(application), force: true);
        }

        internal static ThemeVariant GetPlatformThemeVariant(Application application) {
            // ActualThemeVariant follows RequestedThemeVariant when it is explicitly set,
            // so PlatformSettings is the source of truth for the operating-system appearance.
            if (application.PlatformSettings is { } settings) {
                return (ThemeVariant)settings.GetColorValues().ThemeVariant;
            }
            return application.ActualThemeVariant == ThemeVariant.Dark
                ? ThemeVariant.Dark
                : ThemeVariant.Light;
        }

        static void EnsureSubscribed(Application application, Action<ThemeVariant> apply) {
            lock (SyncRoot) {
                applyTheme = apply;
                if (ReferenceEquals(subscribedApplication, application)) {
                    return;
                }

                if (subscribedApplication != null) {
                    subscribedApplication.ActualThemeVariantChanged -= OnActualThemeVariantChanged;
                }
                if (subscribedPlatformSettings != null) {
                    subscribedPlatformSettings.ColorValuesChanged -= OnColorValuesChanged;
                }

                subscribedApplication = application;
                subscribedPlatformSettings = application.PlatformSettings;
                lastPlatformVariant = null;
                subscribedApplication.ActualThemeVariantChanged += OnActualThemeVariantChanged;
                if (subscribedPlatformSettings != null) {
                    subscribedPlatformSettings.ColorValuesChanged += OnColorValuesChanged;
                }
            }
        }

        static void OnActualThemeVariantChanged(object? sender, EventArgs e) {
            if (sender is Application application) {
                OnPlatformThemeChanged(application, null);
            }
        }

        static void OnColorValuesChanged(object? sender, PlatformColorValues e) {
            Application? application;
            lock (SyncRoot) {
                application = subscribedApplication;
            }
            OnPlatformThemeChanged(application, (ThemeVariant)e.ThemeVariant);
        }

        static void OnPlatformThemeChanged(Application? application, ThemeVariant? platform) {
            if (application == null || !Preferences.Default.FollowSystemTheme) {
                return;
            }
            lock (SyncRoot) {
                if (isApplying || !ReferenceEquals(application, subscribedApplication)) {
                    return;
                }
            }
            ApplyTheme(application!, platform ?? GetPlatformThemeVariant(application!));
        }

        static void ApplyTheme(Application application, ThemeVariant platform, bool force = false) {
            Action<ThemeVariant>? apply;
            lock (SyncRoot) {
                if (isApplying || !ReferenceEquals(application, subscribedApplication)) {
                    return;
                }
                if (!force && lastPlatformVariant == platform) {
                    return;
                }
                isApplying = true;
                apply = applyTheme;
            }

            try {
                apply?.Invoke(platform);
                lock (SyncRoot) {
                    lastPlatformVariant = platform;
                }
            } finally {
                lock (SyncRoot) {
                    isApplying = false;
                }
            }
        }
    }
}
