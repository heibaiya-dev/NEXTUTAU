using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.App.Views;
using OpenUtau.Core;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using NextUtau.PerformanceUI;
using OpenUtau.Core.DiffSinger;
using Serilog;

namespace OpenUtau.App.Performance {
    /// <summary>
    /// Applies the selected profile only while an application window is foregrounded.
    /// It touches this process and the UI thread only; the original values are restored
    /// whenever the app goes into the background or closes.
    /// </summary>
    internal sealed class WindowsPerformanceScheduler : IDisposable {
        public static WindowsPerformanceScheduler Inst { get; } = new();

        readonly HashSet<Window> hookedWindows = new();
        readonly WindowsForegroundHints foregroundHints = new();
        readonly WindowsLimitProbe probe = new();
        readonly DispatcherTimer monitor = new() { Interval = TimeSpan.FromMilliseconds(650) };
        bool probing;
        int consecutive;
        WindowsLimitProbe.Cause previous;
        int generation;
        bool initialized;
        bool disposed;
        bool foreground;
        bool schedulingApplied;
        bool? boostForeground;
        bool processPriorityCaptured;
        bool uiThreadPriorityCaptured;
        ProcessPriorityClass originalProcessPriority;
        ThreadPriority originalUiThreadPriority;
        int level = 1;
        Window? owner;

        WindowsPerformanceScheduler() { }

        public void InitializeAfterPathSetup() {
            if (initialized || disposed) {
                return;
            }
            initialized = true;
            level = ClampLevel(PerformanceProfile.Level);
            if (!OperatingSystem.IsWindows()) {
                return;
            }

            // The callback is intentionally notified once before the first window is shown.
            // WindowsBoost can use this to initialise its own foreground/request state.
            NotifyWindowsBoost(false);
            PerformanceProfile.Changed += OnProfileChanged;
            monitor.Tick += CheckLimit;
            Window.WindowOpenedEvent.AddClassHandler<Window>(
                (window, _) => OnWindowOpened(window, EventArgs.Empty));
        }

        public void Attach(Window mainWindow) {
            if (disposed) {
                return;
            }
            if (!initialized) {
                InitializeAfterPathSetup();
            }
            owner = mainWindow;
            if (OperatingSystem.IsWindows()) {
                HookWindow(mainWindow);
                RefreshForeground();
            }
        }

        void OnWindowOpened(Window window, EventArgs _) {
            if (!initialized || disposed || !OperatingSystem.IsWindows() || !IsApplicationWindow(window)) {
                return;
            }
            HookWindow(window);
        }

        bool IsApplicationWindow(Window window) {
            if (ReferenceEquals(window, owner)) {
                return true;
            }
            if (Avalonia.Application.Current?.ApplicationLifetime
                is not IClassicDesktopStyleApplicationLifetime desktop) {
                return false;
            }
            return desktop.Windows.Contains(window);
        }

        void HookWindow(Window window) {
            if (!hookedWindows.Add(window)) {
                return;
            }
            window.Activated += OnWindowStateChanged;
            window.Deactivated += OnWindowStateChanged;
            window.Closed += OnWindowClosed;
        }

        void OnWindowClosed(object? sender, EventArgs _) {
            if (sender is Window window) {
                bool isOwner = ReferenceEquals(window, owner);
                UnhookWindow(window);
                if (isOwner) {
                    Dispose();
                    return;
                }
            }
            QueueRefreshForeground();
        }

        void UnhookWindow(Window window) {
            if (!hookedWindows.Remove(window)) {
                return;
            }
            window.Activated -= OnWindowStateChanged;
            window.Deactivated -= OnWindowStateChanged;
            window.Closed -= OnWindowClosed;
        }

        void OnWindowStateChanged(object? sender, EventArgs _) => QueueRefreshForeground();

        void QueueRefreshForeground() {
            if (!initialized || disposed || !OperatingSystem.IsWindows()) {
                return;
            }
            Dispatcher.UIThread.Post(RefreshForeground, DispatcherPriority.Background);
        }

        void RefreshForeground() {
            if (!initialized || disposed || !OperatingSystem.IsWindows()) {
                return;
            }
            bool active = AnyApplicationWindowActive();
            if (active) {
                foreground = true;
                NotifyWindowsBoost(true);
                ApplyScheduling();
            } else if (foreground || schedulingApplied) {
                foreground = false;
                NotifyWindowsBoost(false);
                RestoreScheduling();
            } else {
                // Keep the callback state explicit even if the initial main window is not active.
                NotifyWindowsBoost(false);
            }
        }

        bool AnyApplicationWindowActive() {
            if (Avalonia.Application.Current?.ApplicationLifetime
                is not IClassicDesktopStyleApplicationLifetime desktop) {
                return owner?.IsActive == true;
            }
            return desktop.Windows.Any(window => window.IsVisible && window.IsActive);
        }

        void OnProfileChanged(int changedLevel) {
            level = ClampLevel(changedLevel);
            if (!OperatingSystem.IsWindows() || disposed) {
                return;
            }
            void ApplyIfForeground() {
                if (initialized && foreground) {
                    ApplyScheduling();
                }
            }
            if (Dispatcher.UIThread.CheckAccess()) {
                ApplyIfForeground();
            } else {
                Dispatcher.UIThread.Post(ApplyIfForeground, DispatcherPriority.Background);
            }
        }

        // 一次会话只问一次。窗口关闭或选「不了」均不申请额外调度，也不影响当前渲染。
        async void CheckLimit(object? sender, EventArgs e) {
            if (probing || disposed || !foreground || !WindowsPerformanceLimitSession.CanPrompt) return;
            if (!PerformanceProfile.IsRendering) {
                consecutive = 0;
                return;
            }
            probing = true;
            int version = generation;
            try {
                var sample = await Task.Run(probe.Read);
                if (disposed || !foreground || version != generation || !PerformanceProfile.IsRendering) return;
                consecutive = sample.Reason == previous ? consecutive + 1 : 1;
                previous = sample.Reason;
                if (previous == WindowsLimitProbe.Cause.None || consecutive < 3) return;
                var parent = hookedWindows.FirstOrDefault(w => w.IsActive && w.IsVisible);
                if (parent == null) return;
                bool accepted = await WindowsPerformanceLimitSession.PromptOnceAsync(() => {
                    monitor.Stop();
                    Log.Information("Render performance limit: {Limit}", sample.Explain(false));
                    return new PerformanceLimitDialog(sample).ShowDialog<bool>(parent);
                });
                if (disposed || !accepted) return;
                if (foreground && level > 0) {
                    foregroundHints.SetBoosted(true);
                    bool zh = PerformanceUiText.IsChinese;
                    string message = foregroundHints.Applied
                        ? zh ? "已应用前台调度请求，显卡频率仍由驱动控制。" : "Foreground hints applied. GPU clocks remain driver-controlled."
                        : zh ? "系统未接受额外调度请求，保持原有策略。" : "Scheduling request unavailable. Existing settings retained.";
                    DocManager.Inst.ExecuteCmd(new ToastNotification("MainWindow", message, message));
                }
            } catch (Exception error) {
                monitor.Stop();
                Log.Warning(error, "Performance monitoring unavailable.");
            } finally {
                probing = false;
            }
        }

        void SetMonitoring(bool enabled) {
            if (!enabled) {
                generation++;
                consecutive = 0;
            }
            monitor.IsEnabled = enabled && WindowsPerformanceLimitSession.CanPrompt;
            foregroundHints.SetBoosted(enabled && WindowsPerformanceLimitSession.Choice == true);
        }

        void ApplyScheduling() {
            if (!OperatingSystem.IsWindows() || disposed || !foreground) {
                return;
            }
            if (level == 1) {
                if (schedulingApplied) RestoreScheduling();
                SetMonitoring(true);
                return;
            }
            CaptureOriginalScheduling();
            SetMonitoring(level > 0);
            // Prioritize interaction first. Reserve the process-wide boost for heavier render work.
            var targetProcessPriority = level switch {
                0 => ProcessPriorityClass.BelowNormal,
                2 => originalProcessPriority,
                _ => ProcessPriorityClass.AboveNormal,
            };
            var targetUiPriority = level switch {
                0 => originalUiThreadPriority,
                4 => ThreadPriority.Highest,
                _ => ThreadPriority.AboveNormal,
            };

            try {
                using var process = Process.GetCurrentProcess();
                if (processPriorityCaptured && process.PriorityClass != targetProcessPriority) {
                    process.PriorityClass = targetProcessPriority;
                }
            } catch (Exception error) when (error is InvalidOperationException
                    or System.ComponentModel.Win32Exception or NotSupportedException or ArgumentException) {
                Log.Debug(error, "Could not set NEXTUTAU process priority.");
            }

            try {
                if (uiThreadPriorityCaptured && Thread.CurrentThread.Priority != targetUiPriority) {
                    Thread.CurrentThread.Priority = targetUiPriority;
                }
            } catch (Exception error) when (error is InvalidOperationException
                    or ThreadStateException or ArgumentException) {
                Log.Debug(error, "Could not set NEXTUTAU UI thread priority.");
            }
            schedulingApplied = true;
        }

        void CaptureOriginalScheduling() {
            if (!processPriorityCaptured) {
                try {
                    using var process = Process.GetCurrentProcess();
                    originalProcessPriority = process.PriorityClass;
                    processPriorityCaptured = true;
                } catch (Exception error) when (error is InvalidOperationException
                        or System.ComponentModel.Win32Exception or NotSupportedException or ArgumentException) {
                    Log.Debug(error, "Could not read NEXTUTAU process priority.");
                }
            }
            if (!uiThreadPriorityCaptured) {
                try {
                    originalUiThreadPriority = Thread.CurrentThread.Priority;
                    uiThreadPriorityCaptured = true;
                } catch (Exception error) when (error is InvalidOperationException
                        or ThreadStateException or ArgumentException) {
                    Log.Debug(error, "Could not read NEXTUTAU UI thread priority.");
                }
            }
        }

        void RestoreScheduling() {
            if (!OperatingSystem.IsWindows()) {
                return;
            }
            SetMonitoring(false);
            try {
                if (processPriorityCaptured) {
                    using var process = Process.GetCurrentProcess();
                    process.PriorityClass = originalProcessPriority;
                    processPriorityCaptured = false;
                }
            } catch (Exception error) when (error is InvalidOperationException
                    or System.ComponentModel.Win32Exception or NotSupportedException or ArgumentException) {
                Log.Debug(error, "Could not restore NEXTUTAU process priority.");
            }
            try {
                if (uiThreadPriorityCaptured) {
                    Thread.CurrentThread.Priority = originalUiThreadPriority;
                    uiThreadPriorityCaptured = false;
                }
            } catch (Exception error) when (error is InvalidOperationException
                    or ThreadStateException or ArgumentException) {
                Log.Debug(error, "Could not restore NEXTUTAU UI thread priority.");
            }
            schedulingApplied = false;
        }

        void NotifyWindowsBoost(bool isForeground, bool force = false) {
            if (!OperatingSystem.IsWindows() || (!force && boostForeground == isForeground)) {
                return;
            }
            try {
                WindowsBoost.SetForeground(isForeground);
                boostForeground = isForeground;
            } catch (Exception error) {
                // A notification bridge must never prevent the editor from starting or closing.
                boostForeground = null;
                Log.Warning(error, "Windows performance foreground notification failed.");
            }
        }

        static int ClampLevel(int value) => Math.Clamp(value, 0, 4);

        public void Dispose() {
            if (disposed) {
                return;
            }
            disposed = true;
            if (OperatingSystem.IsWindows()) {
                foreground = false;
                NotifyWindowsBoost(false, force: true);
                RestoreScheduling();
                PerformanceProfile.Changed -= OnProfileChanged;
            }
            foreach (var window in hookedWindows.ToArray()) {
                UnhookWindow(window);
            }
            hookedWindows.Clear();
            owner = null;
        }
    }

    /// <summary>
    /// Keeps the limit prompt choice in memory for the lifetime of this process. It is
    /// deliberately independent of a scheduler instance and is never written to preferences.
    /// It therefore intentionally survives scheduler disposal; process exit clears the state.
    /// </summary>
    internal static class WindowsPerformanceLimitSession {
        enum State { Unasked, Prompting, KeepCurrentLimit, ReleaseForegroundLimit }

        static readonly object gate = new();
        static State state;

        internal static bool CanPrompt {
            get {
                lock (gate) return state == State.Unasked;
            }
        }

        internal static bool? Choice {
            get {
                lock (gate) {
                    return state switch {
                        State.KeepCurrentLimit => false,
                        State.ReleaseForegroundLimit => true,
                        _ => null,
                    };
                }
            }
        }

        internal static async Task<bool> PromptOnceAsync(Func<Task<bool>> show) {
            if (!TryReservePrompt()) return false;
            bool accepted = false;
            try {
                accepted = await show();
                return accepted;
            } finally {
                // A failed or cancelled dialog is not consent. Never leave a prompt pending.
                Complete(accepted);
            }
        }

        internal static bool TryReservePrompt() {
            lock (gate) {
                if (state != State.Unasked) return false;
                // Reserve before awaiting the dialog so another scheduler instance cannot ask again.
                state = State.Prompting;
                return true;
            }
        }

        internal static void Complete(bool releaseForegroundLimit) {
            lock (gate) {
                if (state == State.Prompting) {
                    state = releaseForegroundLimit
                        ? State.ReleaseForegroundLimit
                        : State.KeepCurrentLimit;
                }
            }
        }

        // Tests model a new process because the real state intentionally dies with this process.
        internal static void ResetForTests() {
            lock (gate) state = State.Unasked;
        }
    }
}
