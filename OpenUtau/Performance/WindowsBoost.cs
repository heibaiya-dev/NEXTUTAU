using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia.Threading;
using OpenUtau.Core;
using OpenUtau.Core.DiffSinger;
using OpenUtau.Core.Util;
using Serilog;

namespace NextUtau.PerformanceUI {
    /// <summary>仅在主动勾选时请求一次 UAC。助手只为当前编辑器设置软工作集建议，随即退出。</summary>
    internal static class WindowsBoost {
        internal const string Switch = "--astra-foreground-memory";
        private const nuint Target = 128 * 1024 * 1024;
        private static bool subscribed, foreground, requesting, active;
        private static nuint minimum, maximum;
        private static uint flags;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetProcessWorkingSetSizeEx(IntPtr process, out nuint min, out nuint max, out uint options);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetProcessWorkingSetSizeEx(IntPtr process, nuint min, nuint max, uint options);

        internal static void SetForeground(bool value) {
            if (!OperatingSystem.IsWindows()) return;
            if (!subscribed) {
                PerformanceProfile.BoostRequested += Request;
                PerformanceProfile.Changed += level => { if (level != 4) Restore(); };
                subscribed = true;
            }
            foreground = value;
            if (!value) Restore();
        }

        private static void Restore() {
            if (!active) return;
            using var process = Process.GetCurrentProcess();
            if (SetProcessWorkingSetSizeEx(process.Handle, minimum, maximum, flags)) active = false;
            else Log.Warning("Could not restore editor working set: {Error}", Marshal.GetLastWin32Error());
        }

        private static void Request() {
            if (!requesting && !active && PerformanceProfile.Level == 4) _ = RequestAsync();
        }

        private static async Task RequestAsync() {
            requesting = true;
            bool applied = false;
            try {
                using var self = Process.GetCurrentProcess();
                string? exe = Environment.ProcessPath;
                if (exe == null || !Path.GetFileName(exe).Equals("NEXTUTAU.exe", StringComparison.OrdinalIgnoreCase) ||
                    !GetProcessWorkingSetSizeEx(self.Handle, out minimum, out maximum, out flags)) return;
                var start = new ProcessStartInfo(exe) {
                    UseShellExecute = true, Verb = "runas", WorkingDirectory = AppContext.BaseDirectory,
                    ArgumentList = { Switch, self.Id.ToString(CultureInfo.InvariantCulture),
                        self.StartTime.ToFileTimeUtc().ToString(CultureInfo.InvariantCulture) },
                };
                // 等待用户选择期间不阻塞 Avalonia。仅启动自带、参数固定的同一程序。
                applied = await Task.Run(async () => {
                    using var helper = Process.Start(start);
                    if (helper == null) return false;
                    await helper.WaitForExitAsync().ConfigureAwait(false);
                    return helper.ExitCode == 0;
                });
            } catch (Exception e) when (e is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException) {
                Log.Information("AstraBoost memory hint unavailable: {Reason}", e.Message);
            } finally {
                Dispatcher.UIThread.Post(() => {
                    requesting = false;
                    active = applied;
                    if (!foreground || PerformanceProfile.Level != 4) Restore();
                    bool zh = (Preferences.Default.Language is { Length: > 0 } language
                        ? language : CultureInfo.CurrentUICulture.Name).StartsWith("zh", StringComparison.OrdinalIgnoreCase);
                    string message = active
                        ? zh ? "已为当前编辑器申请前台内存驻留，切至后台时恢复。" : "Editor working set boosted until the app loses focus."
                        : zh ? "未启用管理员增强，仍可正常使用性能档位。" : "Admin boost is off. Your performance profile still works.";
                    DocManager.Inst.ExecuteCmd(new ToastNotification("MainWindow", message, message));
                }, DispatcherPriority.Background);
            }
        }

        /// <summary>验证程序路径、会话与创建时间，并持有同一进程句柄，避免 PID 重用。绝不设置硬性驻留。</summary>
        internal static int RunHelper(string[] args) {
            if (args is not [Switch, var id, var time] || !int.TryParse(id, out int pid) ||
                !long.TryParse(time, out long created) || pid <= 0 || pid == Environment.ProcessId) return 1;
            try {
                using var self = Process.GetCurrentProcess();
                using var target = Process.GetProcessById(pid);
                var handle = target.Handle;
                if (target.SessionId != self.SessionId || target.StartTime.ToFileTimeUtc() != created ||
                    !string.Equals(target.MainModule?.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase) ||
                    !GetProcessWorkingSetSizeEx(handle, out nuint low, out nuint high, out uint options) ||
                    (options & 0x05) != 0 || low >= Target) return 1;
                // 0x02 / 0x08 禁用硬性上下限；系统有压力时仍可回收，绝不锁页或改动系统策略。
                return SetProcessWorkingSetSizeEx(handle, Target, Math.Max(high, 2 * Target), 0x0a) ? 0 : 1;
            } catch (Exception) {
                return 1;
            }
        }
    }
}
