using System;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Threading;
using OpenUtau.App.Performance;
using OpenUtau.Classic;
using OpenUtau.Core;
using Serilog;

namespace OpenUtau.App.Views {
    public partial class SplashWindow : Window, IDisposable {
        public SplashWindow() : this(Task.CompletedTask) { }

        internal SplashWindow(Task? startOnActivation) {
            InitializeComponent();
            SetStatusKey("progress.splash.starting");
            this.Cursor = new Cursor(StandardCursorType.AppStarting);
            Closed += (_, _) => disposable.Dispose();
            if (startOnActivation == null) return;
            // Screens are not populated yet when Opened fires on X11 and
            // Wayland, so retry on activation changes until they are. This
            // fires several times per launch (GetObservable also pushes the
            // current value on subscribe), so Start() is guarded to run once.
            disposable.Add(this.GetObservable(Window.IsActiveProperty)
                .Subscribe(_ => SplashWindow_Opened(startOnActivation)));
        }

        private readonly CompositeDisposable disposable = new();
        private bool started;

        public void Dispose() {
            disposable.Dispose();
        }

        private void SplashWindow_Opened(Task themeReady) {
            if (started || (Screens.Primary == null && Screens.ScreenCount == 0)) {
                return;
            }
            started = true;

            if (App.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) {
                StartDesktop(desktop, themeReady, this);
            }
        }

        private void SetStatusKey(string key) {
            StatusText.Text = ThemeManager.GetString(key);
        }

        internal static async void StartDesktop(IClassicDesktopStyleApplicationLifetime desktop,
                Task themeReady, SplashWindow? splash = null) {
            string status = "progress.splash.starting";
            void Report(string key) {
                // Keep both the reference and the current label on the UI thread.
                Dispatcher.UIThread.Post(() => {
                    status = key;
                    splash?.SetStatusKey(key);
                });
            }
            var mainThread = Thread.CurrentThread;
            var mainScheduler = TaskScheduler.FromCurrentSynchronizationContext();
            try {
                var initialize = Task.Run(() => {
                    Log.Information("Initializing OpenUtau.");
                    Report("progress.splash.tools");
                    ToolsManager.Inst.Initialize();
                    // Before the singer search, so the warnings it raises can be published.
                    Report("progress.splash.plugins");
                    SingerManager.Inst.PluginHost = SingerPlugins.SingerPluginHost.Instance;
                    DocManager.Inst.Initialize(mainThread, mainScheduler);
                    DocManager.Inst.PostOnUIThread = action => Dispatcher.UIThread.Post(action);
                    Report("progress.loadingsingers");
                    SingerManager.Inst.Initialize();
                    Report("progress.splash.audio");
                    try {
                        string? target = Updates.HotfixDevice.MarkId.Value is string id
                            ? Convert.ToHexStringLower(Updates.ScreenMarkCodec.TargetHash(Convert.FromHexString(id))) : null;
                        PlaybackManager.ConfigureOutputMark(Updates.HotfixDevice.Code.Value, target);
                    } catch (Exception e) when (e is System.IO.IOException or System.IO.InvalidDataException or
                            UnauthorizedAccessException or System.Security.SecurityException or FormatException or
                            NotSupportedException or System.Security.Cryptography.CryptographicException) {
                        Log.Warning("Local device identity unavailable; audio watermark disabled.");
                    }
                    InitAudio();
                });
                var ready = Task.WhenAll(initialize, themeReady);
                if (splash == null && !ready.IsCompleted) {
                    // Avoid creating a GPU surface for short local singer scans.
                    await Task.WhenAny(ready, Task.Delay(450));
                    if (!ready.IsCompleted) {
                        splash = new SplashWindow(startOnActivation: null);
                        desktop.MainWindow = splash;
                        splash.SetStatusKey(status);
                        splash.Show();
                    }
                }
                await ready;
                if (splash != null && !splash.IsVisible) return;
                // PathManager and Preferences are ready here. Do not touch the profile before
                // this point; its storage lives under the resolved application data path.
                WindowsPerformanceScheduler.Inst.InitializeAfterPathSetup();
                splash?.SetStatusKey("progress.splash.ui");
                var pending = ViewModels.MainWindowViewModel.PrepareStartupProject(
                    Environment.GetCommandLineArgs(), Core.Util.Preferences.Default.RecoveryPath);
                var mainWindow = new MainWindow();
                ModelResourcePrompt.Attach(mainWindow);
                WindowsPerformanceScheduler.Inst.Attach(mainWindow);
                mainWindow.Show();
                desktop.MainWindow = mainWindow;
                mainWindow.InitProject(pending);
                splash?.Close();
                mainWindow.ShowStartupNotices();
            } catch (Exception error) when (UnhandledExceptionGuard.IsCancellation(error)) {
                desktop.Shutdown();
            } catch (Exception error) {
                UnhandledExceptionGuard.ReportFatal(error, "startup");
            }
        }

        private static void InitAudio() {
            Log.Information("Initializing audio.");
            if (OS.IsWindows() && Core.Util.Preferences.Default.AudioBackEnd == 0) {
                try {
                    PlaybackManager.Inst.AudioOutput = new NAudioOutput();
                } catch (Exception e0) {
                    Log.Error(e0, "Failed to init NAudio");
                }
            } else {
                switch (Core.Util.Preferences.Default.AudioBackEnd) {
                    case 0:
                    case 1:
                        try {
                            PlaybackManager.Inst.AudioOutput = new Audio.MiniAudioOutput();
                        } catch (Exception e1) {
                            Log.Error(e1, "Failed to init MiniAudio");
                        }
                        break;
                    case 2:
                        try {
                            PlaybackManager.Inst.AudioOutput = new Audio.SDL3AudioOutput();
                        } catch (Exception e2) {
                            Log.Error(e2, "Failed to init SDL3 Audio");
                        }
                        break;
                }
            }
            Log.Information("Initialized audio.");
        }
    }
}
