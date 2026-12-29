using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using ReactiveUI.Avalonia;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Util;
using Serilog;
using Velopack;
using Velopack.Logging;

namespace OpenUtau.App {
    public class Program {
        // Initialization code. Don't use any Avalonia, third-party APIs or any
        // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
        // yet and stuff might break.
        [STAThread]
        public static void Main(string[] args) {
            // 限定用途的 UAC 子进程不启动界面、插件、更新器或工程加载。
            if (OperatingSystem.IsWindows() && args is [NextUtau.PerformanceUI.WindowsBoost.Switch, ..]) {
                Environment.ExitCode = NextUtau.PerformanceUI.WindowsBoost.RunHelper(args);
                return;
            }
            // A dedicated viewer must work while the editor is dying, even when startup itself
            // failed. It never enters the editor or registers another set of crash handlers.
            if (args is [CrashViewer.ViewerSwitch, var token]) {
                if (CrashViewer.ReadNotice(Path.GetTempPath(), token) is { } notice) {
                    CrashViewer.Run(notice);
                }
                return;
            }
            // Must be first on ordinary launches: installation hooks exit inside Run().
            VelopackApp.Build()
                .SetAutoApplyOnStartup(false)
                .SetLogger(new SerilogVelopackLogger())
                .Run();

            CrashViewer.WaitForViewer(args);
            // A quick restart can overlap two 2s document worker joins and the NetMQ cleanup.
            string? name = OperatingSystem.IsWindows() ? @"Local\NEXTUTAU.Editor" : null;
            if (!RunWithInstanceLock(name, TimeSpan.FromSeconds(5), () => RunEditor(args))) {
                Console.Error.WriteLine("NEXTUTAU is already running.");
            }
        }

        static void RunEditor(string[] args) {
            // A second launch while the editor is creating an ONNX session must not consume its
            // live breadcrumb. A previous native fault uses the same isolated viewer on next launch.
            if (CrashReport.TakePrevious() is { } previous) {
                CrashViewer.Run(new(previous, new(CrashSaveState.NativeCrash)));
                return;
            }
            UnhandledExceptionGuard.InstallEarly();
            try {
                CrashReport.InstallNativeHandlers();
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                InitLogging();
                OnnxNative.Register();
                // Preferences has an explicit static constructor. Overlap its file reads and
                // deserialization with platform setup. The first consumer joins via the CLR.
                if (OS.IsWindows()) {
                    _ = System.Threading.Tasks.Task.Run(() => Preferences.Default);
                }
                StartEditor(args);
            } catch (Exception e) when (UnhandledExceptionGuard.IsCancellation(e)) {
                Log.Information("Application startup or shutdown was canceled.");
            } catch (Exception e) {
                UnhandledExceptionGuard.ReportFatal(e);
            }
        }

        internal static bool RunWithInstanceLock(string? name, TimeSpan timeout, Action run) {
            Mutex? mutex = null;
            if (name != null) {
                try {
                    mutex = new Mutex(false, name);
                    if (!mutex.WaitOne(timeout)) {
                        mutex.Dispose();
                        return false;
                    }
                } catch (AbandonedMutexException) {
                    // WaitOne transferred ownership from a crashed editor to this thread.
                } catch (Exception e) when (e is UnauthorizedAccessException or IOException or PlatformNotSupportedException) {
                    // A lock failure must not prevent a normal launch on unusual Windows policies.
                    mutex?.Dispose();
                    mutex = null;
                    Debug.WriteLine($"Could not acquire the NEXTUTAU instance lock: {e.Message}");
                }
            }
            // Keep ownership through the desktop lifetime, including any cancelled close attempts.
            using (mutex) {
                try {
                    run();
                    return true;
                } finally {
                    mutex?.ReleaseMutex();
                }
            }
        }

        static void StartEditor(string[] args) {
            Log.Information($"{Environment.OSVersion}");
            Log.Information($"{RuntimeInformation.OSDescription} " +
                $"{RuntimeInformation.OSArchitecture} " +
                $"{RuntimeInformation.ProcessArchitecture}");
            Log.Information($"NEXTUTAU v{AppReleaseVersion.Label} " +
                $"{RuntimeInformation.RuntimeIdentifier}");
            Log.Information($"Installed = {PathManager.Inst.IsInstalled}");
            Log.Information($"Data path = {PathManager.Inst.DataPath}");
            Log.Information($"Legacy data path = {PathManager.Inst.LegacyDataPath}");
            Log.Information($"Singers path = {PathManager.Inst.SingersPath}");
            Log.Information($"Cache path = {PathManager.Inst.CachePath}");
            Log.Information($"System encoding = {Encoding.GetEncoding(0)?.WebName ?? "null"}");
            OpenUtau.Core.Util.InstallLayoutCleanup.Run();
            try {
                Run(args);
                Log.Information($"Exiting.");
            } finally {
                if (!OS.IsMacOS()) {
                    // Cleanup() hangs on macOS https://github.com/zeromq/netmq/issues/1018
                    CleanupNetMQ(NetMQ.NetMQConfig.Cleanup);
                }
            }
            Log.Information($"Exited.");
            Log.CloseAndFlush();
        }

        internal static void CleanupNetMQ(Action<bool> cleanup) {
            // Even without draining outstanding sockets, NetMQ 4.x waits for its reaper.
            // A stalled transport must not hold the main thread and the editor lock forever.
            var worker = Task.Run(() => {
                try {
                    cleanup(false);
                } catch (Exception e) {
                    Log.Warning(e, "Failed to shut down NetMQ.");
                }
            });
            if (!worker.Wait(TimeSpan.FromMilliseconds(500))) {
                Log.Warning("NetMQ cleanup did not finish before exit.");
            }
        }

        // Avalonia configuration, don't remove; also used by visual designer.
        public static AppBuilder BuildAvaloniaApp() {
            FontManagerOptions fontOptions = new();
            if (OS.IsLinux()) {
                using Process process = Process.Start(new ProcessStartInfo("fc-match")
                {
                    ArgumentList = { "-f", "%{family}" },
                    RedirectStandardOutput = true
                })!;
                process.WaitForExit();

                string fontFamily = process.StandardOutput.ReadToEnd();
                if (!string.IsNullOrEmpty(fontFamily)) {
                    string [] fontFamilies = fontFamily.Split(',');
                    fontOptions.DefaultFamilyName = fontFamilies[0];
                }
            } else if (OS.IsMacOS()) {
                //To avoid text display corruption, specify Hiragino Sans font first.
                //Due to the specification of AvaloniaUI, this only affects when the language is set to Japanese.
                fontOptions.DefaultFamilyName = "Hiragino Sans, Segoe UI, San Francisco, Helvetica Neue";
            }
            var builder = AppBuilder.Configure<App>()
                .UsePlatformDetect()
                .LogToTrace()
                .UseReactiveUI(_ => { })
                .With(fontOptions)
                .With(new SkiaOptions {
                    MaxGpuResourceSizeBytes = 256 * 1024 * 1024 // 256 MB (upstream #2410)
                });
            if (OS.IsWindows()) {
                // 不透明编辑窗口直接使用 DWM 重定向表面。保留独立渲染线程和 ANGLE 的软件回退。
                builder.With(new Win32PlatformOptions {
                    CompositionMode = [Win32CompositionMode.RedirectionSurface],
                });
            }
            if (OS.IsLinux() && Core.Util.Preferences.Default.UseWayland) {
                builder.UseWaylandWithFallback();
            }
            return builder.With(new X11PlatformOptions { EnableIme = true });
        }

        public static void Run(string[] args)
            => BuildAvaloniaApp()
                .StartWithClassicDesktopLifetime(
                    args, ShutdownMode.OnMainWindowClose);

        public static void InitLogging() {
            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Verbose()
                .WriteTo.Debug()
                .WriteTo.Logger(lc => lc
                    .MinimumLevel.Information()
                    .WriteTo.File(PathManager.Inst.LogFilePath, rollingInterval: RollingInterval.Day, encoding: Encoding.UTF8))
                .WriteTo.Logger(lc => lc
                    .MinimumLevel.ControlledBy(DeveloperViewModel.Sink.Inst.LevelSwitch)
                    .WriteTo.Sink(DeveloperViewModel.Sink.Inst))
                .CreateLogger();
            Log.Information("Logging initialized.");
        }

        /// <summary>Routes Velopack diagnostics to Serilog when available, else Debug.</summary>
        sealed class SerilogVelopackLogger : IVelopackLogger {
            public void Log(VelopackLogLevel level, string? message, Exception? exception) {
                message ??= string.Empty;
                if (Serilog.Log.Logger == null) {
                    System.Diagnostics.Debug.WriteLine($"[Velopack:{level}] {message}");
                    return;
                }
                switch (level) {
                    case VelopackLogLevel.Trace:
                    case VelopackLogLevel.Debug:
                        Serilog.Log.Debug(exception, "[Velopack] {Message}", message);
                        break;
                    case VelopackLogLevel.Information:
                        Serilog.Log.Information(exception, "[Velopack] {Message}", message);
                        break;
                    case VelopackLogLevel.Warning:
                        Serilog.Log.Warning(exception, "[Velopack] {Message}", message);
                        break;
                    case VelopackLogLevel.Error:
                    case VelopackLogLevel.Critical:
                        Serilog.Log.Error(exception, "[Velopack] {Message}", message);
                        break;
                    default:
                        Serilog.Log.Information(exception, "[Velopack] {Message}", message);
                        break;
                }
            }
        }
    }
}
