using System;
using System.Globalization;
using OpenUtau.Core.Util;

namespace OpenUtau.App.Performance {
    /// <summary>
    /// Small localised labels for the performance entry point. These stay in code so this
    /// integration does not change the application's existing resource dictionaries.
    /// </summary>
    internal static class PerformanceUiText {
        internal static bool IsChinese {
            get {
                string language = Preferences.Default.Language;
                if (string.IsNullOrWhiteSpace(language)) {
                    language = CultureInfo.InstalledUICulture.Name;
                }
                return language.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
            }
        }

        public static string DialogTitle => IsChinese ? "调节性能" : "Tune performance";
        public static string DialogHint => IsChinese
            ? "拖动滑块预览，点击「应用」后生效。可随时在偏好设置中更改。"
            : "Drag to preview, then select Apply. You can change this later in Preferences.";
        public static string Apply => IsChinese ? "应用" : "Apply";
        public static string Cancel => IsChinese ? "取消" : "Cancel";
        public static string Skip => IsChinese ? "跳过" : "Skip";
        public static string SettingsTitle => IsChinese ? "性能调度" : "Performance";
        public static string CurrentLevel => Core.DiffSinger.PerformanceProfile.Level switch {
            0 => IsChinese ? "节能" : "Eco",
            2 => IsChinese ? "性能" : "Fast",
            3 => IsChinese ? "狂暴" : "Turbo",
            4 => "AstraBoost",
            _ => IsChinese ? "普通" : "Normal",
        };
        public static string Summary => $"{SettingsTitle} · {CurrentLevel}";
        public static string SettingsHint => IsChinese
            ? "在前台按档位优化当前应用；离开窗口或退出时恢复。"
            : "Tune this app while it is in the foreground; restore it when you leave or quit.";
    }
}
