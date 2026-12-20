using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using OpenUtau.App.Views;
using OpenUtau.Core.Util;

namespace OpenUtau.App {
    internal sealed record CrashNotice(string Report, CrashRecovery Recovery, bool? Dark = null) {
        [System.Text.Json.Serialization.JsonIgnore]
        public string RecoveryMessage => Recovery.State switch {
            CrashSaveState.Saved when !string.IsNullOrWhiteSpace(Recovery.FilePath) =>
                $"文件已自动保存至\n{Recovery.FilePath}",
            CrashSaveState.NoProject => "没有打开的工程，未创建恢复文件。",
            CrashSaveState.NativeCrash => "上次运行意外中断，未能创建崩溃副本。重启后可在首页查看已有的自动保存。",
            _ => "工程自动保存失败，未创建恢复文件。重启后请检查已有的自动保存。",
        };
    }

    /// <summary>The viewer runs without the editor, plug-ins, audio, updater or exception handlers.</summary>
    internal static class CrashViewer {
        internal const string ViewerSwitch = "--crash-viewer";
        internal const string RestartSwitch = "--restart-after-crash";

        internal static ProcessStartInfo StartInfo(string executable, string assembly, string mode, string value) {
            var start = new ProcessStartInfo(executable) {
                UseShellExecute = false,
                WorkingDirectory = AppContext.BaseDirectory,
            };
            if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase)) {
                start.ArgumentList.Add(assembly);
            }
            start.ArgumentList.Add(mode);
            start.ArgumentList.Add(value);
            return start;
        }

        static void Start(string mode, string value) {
            var info = StartInfo(Environment.ProcessPath ?? throw new InvalidOperationException(),
                typeof(Program).Assembly.Location, mode, value);
            using var process = Process.Start(info) ?? throw new InvalidOperationException();
        }

        // Pass an opaque random identifier, never a report, project path, original arguments or
        // credentials on the command line. The child cannot be directed to read an arbitrary file.
        static string NoticePath(string directory, Guid id) => Path.Combine(directory, $"nextutau-{id:N}.crash");

        internal static Guid WriteNotice(string directory, CrashNotice notice) {
            var id = Guid.NewGuid();
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }
            var path = NoticePath(directory, id);
            var stream = new FileStream(path, options);
            try {
                using (stream) {
                    JsonSerializer.Serialize(stream, notice);
                }
                return id;
            } catch {
                File.Delete(path);
                throw;
            }
        }

        internal static CrashNotice? ReadNotice(string directory, string token) {
            if (!Guid.TryParseExact(token, "N", out var id)) {
                return null;
            }
            try {
                using var stream = new FileStream(NoticePath(directory, id), FileMode.Open, FileAccess.Read,
                    FileShare.None, 4096, FileOptions.DeleteOnClose);
                var notice = stream.Length <= 1024 * 1024 ? JsonSerializer.Deserialize<CrashNotice>(stream) : null;
                return notice is { Report.Length: > 0, Recovery: not null } ? notice : null;
            } catch {
                return null;
            }
        }

        public static void Launch(CrashNotice notice) {
            string directory = Path.GetTempPath();
            var id = WriteNotice(directory, notice);
            try {
                Start(ViewerSwitch, id.ToString("N"));
            } catch {
                File.Delete(NoticePath(directory, id));
                throw;
            }
        }

        public static void Restart() => Start(RestartSwitch, Environment.ProcessId.ToString());

        public static void WaitForViewer(string[] args) {
            if (args is not [RestartSwitch, var value] || !int.TryParse(value, out int id) || id == Environment.ProcessId) {
                return;
            }
            try {
                using var viewer = Process.GetProcessById(id);
                viewer.WaitForExit(10000);
            } catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) {
                // The viewer already exited or cannot be inspected. Keep the editor's instance check.
            }
        }

        public static void Run(CrashNotice notice) {
            try {
                var builder = AppBuilder.Configure(() => new CrashApplication(notice))
                    .UsePlatformDetect()
                    .With(new Win32PlatformOptions { RenderingMode = [Win32RenderingMode.Software] });
                if (OperatingSystem.IsLinux() && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"))) {
                    builder.UseWaylandWithFallback();
                }
                builder.StartWithClassicDesktopLifetime(Array.Empty<string>(), ShutdownMode.OnMainWindowClose);
            } catch {
                // Never re-enter the crash handler after a fault in the viewer itself.
                UnhandledExceptionGuard.ShowFallback(notice);
            }
        }

        sealed class CrashApplication(CrashNotice notice) : Application {
            public override void Initialize() {
                Styles.Add(new FluentTheme());
                if (notice.Dark is bool dark) {
                    RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
                }
            }

            public override void OnFrameworkInitializationCompleted() {
                if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) {
                    desktop.MainWindow = new CrashWindow(notice);
                }
                base.OnFrameworkInitializationCompleted();
            }
        }
    }
}
