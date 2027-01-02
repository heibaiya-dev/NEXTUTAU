using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Avalonia.Threading;
using OpenUtau.App.Controls;
using OpenUtau.App.Views;
using OpenUtau.Colors;
using OpenUtau.Core.Assistant.Agents;
using OpenUtau.App.Theme;
using OpenUtau.App.Performance;
using OpenUtau.Core;
using OpenUtau.Core.DawIntegration;
using Serilog;

namespace OpenUtau.App {
    public class App : Application {
        Task themeReady = Task.CompletedTask;
        int exitCleanupStarted;

        public override void Initialize() {
            Log.Information("Initializing application.");
            AvaloniaXamlLoader.Load(this);
#if DEBUG
            this.AttachDeveloperTools();
#endif
            InitializeCulture();
            ViewModels.DeveloperViewModel.Sink.Inst.SetReverseOrder(Core.Util.Preferences.Default.ReverseLogOrder);
            themeReady = InitializeTheme();
            InitializeUiScale();
            Log.Information("Initialized application.");
        }

        public override void OnFrameworkInitializationCompleted() {
            Log.Information("Framework initialization completed.");
            UnhandledExceptionGuard.InstallUiThreadHandlers();
            SmoothScrollViewer.RegisterClassHandlers();
            WorkspaceScrollbarHelper.RegisterClassHandlers();
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) {
                desktop.Exit += OnDesktopExit;
                RegisterRenderInput();
                AgentModelCatalog.ImportShippedProviderPreset();
                AgentModelSync.Start();
                if (OperatingSystem.IsWindows()) {
                    // Start on the running dispatcher. The fast path needs no temporary
                    // native window, rendering surface or animated progress bar.
                    Dispatcher.UIThread.Post(() => SplashWindow.StartDesktop(desktop, themeReady));
                } else {
                    desktop.MainWindow = new SplashWindow(themeReady);
                }
            }

            base.OnFrameworkInitializationCompleted();
        }

        static void RegisterRenderInput() {
            // 在顶层的隧道路由收取输入，覆盖分离的钢琴卷帘和已由控件处理的快捷键。
            static void Input(TopLevel _, RoutedEventArgs e) => Core.Render.RenderActivity.ReportInput();
            Core.Render.RenderActivity.ReportInput();
            InputElement.KeyDownEvent.AddClassHandler<TopLevel>(Input, RoutingStrategies.Tunnel, true);
            InputElement.KeyUpEvent.AddClassHandler<TopLevel>(Input, RoutingStrategies.Tunnel, true);
            InputElement.TextInputEvent.AddClassHandler<TopLevel>(Input, RoutingStrategies.Tunnel, true);
            InputElement.PointerPressedEvent.AddClassHandler<TopLevel>(Input, RoutingStrategies.Tunnel, true);
            InputElement.PointerReleasedEvent.AddClassHandler<TopLevel>(Input, RoutingStrategies.Tunnel, true);
            InputElement.PointerMovedEvent.AddClassHandler<TopLevel>(Input, RoutingStrategies.Tunnel, true);
            InputElement.PointerWheelChangedEvent.AddClassHandler<TopLevel>(Input, RoutingStrategies.Tunnel, true);
        }

        void OnDesktopExit(object? sender, EventArgs e) {
            if (Interlocked.Exchange(ref exitCleanupStarted, 1) != 0) {
                return;
            }
            try {
                WindowsPerformanceScheduler.Inst.Dispose();
            } catch (Exception error) {
                Log.Warning(error, "Failed to clean up Windows performance scheduling.");
            }
            if (!DocManager.Inst.IsInitialized) {
                return;
            }
            try {
                PlaybackManager.Inst.Shutdown();
            } catch (Exception error) {
                Log.Warning(error, "Failed to shut down playback.");
            }
            try {
                DawAutoConnector.Inst.Dispose();
                DawManager.Inst.Dispose();
            } catch (Exception error) {
                Log.Warning(error, "Failed to shut down DAW integration.");
            }
            try {
                DocManager.Inst.Shutdown();
            } catch (Exception error) {
                Log.Warning(error, "Failed to shut down document workers.");
            }
        }

        public void InitializeCulture() {
            Log.Information("Initializing culture.");
            string sysLang = CultureInfo.InstalledUICulture.Name;
            string prefLang = Core.Util.Preferences.Default.Language;
            var languages = GetLanguageCodes();
            if (languages.Contains(prefLang)) {
                SetLanguage(prefLang);
            } else if (languages.Contains(sysLang)) {
                SetLanguage(sysLang);
                Core.Util.Preferences.Default.Language = sysLang;
                Core.Util.Preferences.Save();
            } else {
                SetLanguage("en-US");
            }

            // Force using InvariantCulture to prevent issues caused by culture dependent string conversion, especially for floating point numbers.
            Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;
            Thread.CurrentThread.CurrentUICulture = CultureInfo.InvariantCulture;
            Log.Information("Initialized culture.");
        }

        // Listing languages should not instantiate every translation dictionary.
        public static string[] GetLanguageCodes() => Current?.Resources.Keys.OfType<string>()
            .Where(key => key.StartsWith("strings-", StringComparison.Ordinal))
            .Select(key => key[8..]).ToArray() ?? [];

        public static Dictionary<string, IResourceProvider> GetLanguages() {
            var result = new Dictionary<string, IResourceProvider>();
            foreach (var code in GetLanguageCodes()) {
                if (Current!.Resources.TryGetResource("strings-" + code, ThemeVariant.Default, out var resource)
                        && resource is IResourceProvider provider) result[code] = provider;
            }
            return result;
        }

        private readonly List<IResourceProvider> activeLanguages = new();

        public static void SetLanguage(string language) {
            if (Current is not App app) return;
            foreach (var dictionary in app.activeLanguages) app.Resources.MergedDictionaries.Remove(dictionary);
            app.activeLanguages.Clear();
            void Merge(string key) {
                if (app.Resources.TryGetResource(key, ThemeVariant.Default, out var resource) && resource is IResourceProvider dictionary) {
                    app.Resources.MergedDictionaries.Add(dictionary);
                    app.activeLanguages.Add(dictionary);
                }
            }
            Merge("strings-en-US");
            if (language != "en-US") Merge("strings-" + language);
            Merge("lunai-strings-en-US");
            if (language != "en-US") Merge("lunai-strings-" + language);
            UiFontManager.Apply();
        }

        static async Task InitializeTheme() {
            Log.Information("Initializing theme.");
            try {
                CustomTheme.ListThemes();
                await OudepLoaderRegistry.LoadAllAsync();
            } catch (Exception e) {
                Log.Error(e, "Failed to load themes from packages.");
            }
            SetTheme();
            Log.Information("Initialized theme.");
        }

        /// <summary>
        /// Runs the package loaders again and re-applies the theme after packages
        /// were installed, removed or edited (developer live-reload / JS phonemizers).
        /// </summary>
        public static async void ReloadPackages() {
            try {
                await OudepLoaderRegistry.LoadAllAsync();
            } catch (Exception e) {
                Log.Error(e, "Failed to load themes from packages.");
            }
            SetTheme();
        }

        public static void SetTheme() {
            if (Current == null) {
                return;
            }
            if (Core.Util.Preferences.Default.FollowSystemTheme) {
                SystemThemeController.SetTheme(Current, ApplySystemTheme);
                return;
            }
            ApplyTheme(Core.Util.Preferences.Default.ThemeName);
        }

        static void ApplySystemTheme(ThemeVariant platform) {
            string themeName = SystemThemeController.ResolveThemeName(
                followSystem: true,
                Core.Util.Preferences.Default.ThemeName,
                platform);
            ApplyTheme(themeName);
        }

        static void ApplyTheme(string themeName) {
            if (Current == null) {
                return;
            }
            switch (themeName) {
                case BuiltInThemeLoader.LightThemeName:
                    ApplyTheme((IResourceDictionary)Current.Resources["themes-light"]!);
                    Current.RequestedThemeVariant = ThemeVariant.Light;
                    OpenUtau.Colors.ThemeTemperature.ApplyToCurrentResources(
                        Core.Util.Preferences.Default.ThemeTemperature);
                    OpenUtau.Colors.ThemeTint.ApplyToCurrentResources(
                        Core.Util.Preferences.Default.ThemeTintAmount,
                        Core.Util.Preferences.Default.ThemeTintColor);
                    break;
                case BuiltInThemeLoader.DarkThemeName:
                    ApplyTheme((IResourceDictionary)Current.Resources["themes-dark"]!);
                    Current.RequestedThemeVariant = ThemeVariant.Dark;
                    OpenUtau.Colors.ThemeTemperature.ApplyToCurrentResources(
                        Core.Util.Preferences.Default.ThemeTemperature);
                    OpenUtau.Colors.ThemeTint.ApplyToCurrentResources(
                        Core.Util.Preferences.Default.ThemeTintAmount,
                        Core.Util.Preferences.Default.ThemeTintColor);
                    break;
                default:
                    if (BuiltInThemeLoader.TryCreateThemeByName(themeName, out var builtInTheme)) {
                        ThemeApplicator.Apply(builtInTheme);
                        Current.RequestedThemeVariant = builtInTheme.IsDarkMode ? ThemeVariant.Dark : ThemeVariant.Light;
                    } else {
                        CustomTheme.ApplyTheme(themeName);
                    }
                    break;
            }
            ThemeManager.LoadTheme();
        }

        private static void ApplyTheme(IResourceDictionary resDict) { 
            var res = Current?.Resources;
            foreach (var item in resDict) {
                res![item.Key] = item.Value;
            }
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Window, object> scaledWindows = new();

        public static void InitializeUiScale() {
            SetUiScale(Core.Util.Preferences.Default.UiScale);

            Window.WindowOpenedEvent.AddClassHandler<Window>((window, args) => {
                // Editor and tracking windows already handle their own bounds and monitor scale.
                if (window is Views.MainWindow or Views.PianoRollDetachedWindow or Views.AgentTrackingWindow) {
                    return;
                }
                if (!scaledWindows.TryAdd(window, new object())) {
                    return;
                }

                double scale = Core.Util.Preferences.Default.UiScale;
                if (Math.Abs(scale - 1.0) < 0.001) {
                    return;
                }

                var screen = window.Screens.ScreenFromWindow(window) ?? window.Screens.Primary;
                double maxWidth = screen != null ? (screen.WorkingArea.Width / screen.Scaling) * 0.95 : double.PositiveInfinity;
                double maxHeight = screen != null ? (screen.WorkingArea.Height / screen.Scaling) * 0.95 : double.PositiveInfinity;

                double targetWidth = !double.IsNaN(window.Width) ? window.Width : window.MinWidth;
                if ((window.SizeToContent == SizeToContent.Manual || window.SizeToContent == SizeToContent.Height)
                    && targetWidth > 0 && !double.IsInfinity(targetWidth)) {
                    if (window.MinWidth > 0 && !double.IsInfinity(window.MinWidth)) {
                        window.MinWidth = Math.Min(window.MinWidth * scale, maxWidth);
                    }
                    window.Width = Math.Min(targetWidth * scale, maxWidth);
                }

                double targetHeight = !double.IsNaN(window.Height) ? window.Height : window.MinHeight;
                if ((window.SizeToContent == SizeToContent.Manual || window.SizeToContent == SizeToContent.Width)
                    && targetHeight > 0 && !double.IsInfinity(targetHeight)) {
                    if (window.MinHeight > 0 && !double.IsInfinity(window.MinHeight)) {
                        window.MinHeight = Math.Min(window.MinHeight * scale, maxHeight);
                    }
                    window.Height = Math.Min(targetHeight * scale, maxHeight);
                }
            });
        }

        public static void SetUiScale(double scale) {
            scale = Math.Clamp(scale, 0.75, 2.0);
            if (Current != null) {
                Current.Resources["UiScale"] = scale;
            }
        }
    }
}
