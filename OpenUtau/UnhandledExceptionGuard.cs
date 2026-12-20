using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Threading;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.App {
    /// <summary>
    /// Recoverable UI and task errors stay inside the editor. Fatal paths save synchronously and
    /// start a separate viewer that does not need a working dispatcher in the damaged process.
    /// </summary>
    static class UnhandledExceptionGuard {
        static int installedEarly;
        static int installedUi;
        static int dialogOpen;

        public static void InstallEarly() {
            if (Interlocked.Exchange(ref installedEarly, 1) != 0) {
                return;
            }
            AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
            TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        }

        public static void InstallUiThreadHandlers() {
            if (Interlocked.Exchange(ref installedUi, 1) != 0) {
                return;
            }
            Dispatcher.UIThread.UnhandledException += OnDispatcherUnhandledException;
        }

        public static void ReportFatal(Exception ex, string reason = "application") {
            if (IsCancellation(ex) || !CrashReport.TryBeginFatal()) {
                return;
            }
            var recovery = SaveProject();
            string report = ex.GetType().Name;
            try {
                CrashReport.MarkOnnxSessionCreateFinished();
                report = CrashReport.CaptureFatal(ex, reason, recovery);
                Log.Fatal("Application terminated unexpectedly ({Reason}, {ExceptionType})", reason, ex.GetType().Name);
            } catch { }
            bool? dark = null;
            try {
                if (Application.Current is { } app && Dispatcher.UIThread.CheckAccess() && app.RequestedThemeVariant is { } theme) {
                    dark = theme == ThemeVariant.Dark;
                }
            } catch { }
            var notice = new CrashNotice(report, recovery, dark);
            try {
                CrashViewer.Launch(notice);
            } catch {
                ShowFallback(notice);
            } finally {
                try { Log.CloseAndFlush(); } catch { }
                // Normal shutdown prompts may hang on the failed dispatcher or clear RecoveryPath.
                Environment.Exit(1);
            }
        }

        static CrashRecovery SaveProject() {
            CrashRecovery recovery;
            try {
                if (Volatile.Read(ref installedUi) == 0) {
                    return new(CrashSaveState.NoProject);
                }
                var manager = DocManager.Inst;
                var project = manager.Project;
                // DocManager starts with a placeholder even on the welcome screen.
                if (project == null || (manager.Revision.Value == 0 && string.IsNullOrEmpty(project.FilePath)
                        && project.parts.Count == 0 && project.tracks.Count <= 1)) {
                    return new(CrashSaveState.NoProject);
                }
                recovery = CrashRecovery.SaveProject(project, PathManager.Inst.BackupsPath);
            } catch (Exception e) {
                return new(CrashSaveState.Failed, Failure: e.GetType().Name);
            }
            if (recovery.FilePath is { } path) {
                try {
                    Preferences.Default.RecoveryPath = path;
                    Preferences.Save();
                } catch {
                    // The file remains recoverable manually even if preferences cannot be written.
                }
            }
            return recovery;
        }

        static void OnDispatcherUnhandledException(object? sender, DispatcherUnhandledExceptionEventArgs e) {
            e.Handled = true;
            if (IsCancellation(e.Exception)) {
                return;
            }
            if (IsNonRecoverable(e.Exception)) {
                ReportFatal(e.Exception, "ui-nonrecoverable");
                return;
            }
            Log.Error(e.Exception, "Unhandled UI thread exception");
            ShowUserDialog(e.Exception);
        }

        static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e) {
            e.SetObserved();
            if (IsCancellation(e.Exception)) {
                return;
            }
            Log.Error(e.Exception, "Unobserved task exception");
            ShowUserDialog(e.Exception);
        }

        static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e) {
            var ex = e.ExceptionObject as Exception
                ?? new Exception("Unknown unhandled exception");
            if (IsCancellation(ex)) {
                return;
            }
            if (e.IsTerminating || IsNonRecoverable(ex)) {
                ReportFatal(ex, e.IsTerminating ? "domain-terminating" : "domain-nonrecoverable");
            } else {
                Log.Error(ex, "Unhandled nonterminating domain exception");
                ShowUserDialog(ex);
            }
        }

        internal static bool IsCancellation(Exception ex) => ex is OperationCanceledException
            || (ex is AggregateException group && group.InnerExceptions.Count > 0
                && group.InnerExceptions.All(IsCancellation));

        internal static bool IsNonRecoverable(Exception ex) {
            for (Exception? cur = ex; cur != null; cur = cur.InnerException) {
                if (cur is AggregateException group) {
                    return group.InnerExceptions.Any(IsNonRecoverable);
                }
                if (cur is AccessViolationException
                    or SEHException
                    or StackOverflowException
                    or OutOfMemoryException
                    or InvalidProgramException
                    or BadImageFormatException) {
                    return true;
                }
            }
            return false;
        }

        static void ShowUserDialog(Exception ex) {
            if (Interlocked.CompareExchange(ref dialogOpen, 1, 0) != 0) {
                return;
            }
            void Show() {
                try {
                    string message = ThemeManager.GetString("errors.unhandled.message");
                    if (string.IsNullOrWhiteSpace(message) || message.StartsWith("errors.", StringComparison.Ordinal)) {
                        message = "An unexpected error occurred. The application will try to continue. Save your work if you can.";
                    }
                    var parent = TryGetActiveWindow();
                    if (parent != null) {
                        _ = MessageBox.ShowError(parent, ex, message).ContinueWith(
                            _ => Interlocked.Exchange(ref dialogOpen, 0));
                        return;
                    }
                    ShowNativeDialog(message, "NEXTUTAU");
                } catch (Exception showEx) {
                    Log.Error(showEx, "Failed to show unhandled-exception dialog");
                    ShowNativeDialog(ex.GetType().Name, "NEXTUTAU");
                }
                Interlocked.Exchange(ref dialogOpen, 0);
            }

            try {
                if (Dispatcher.UIThread.CheckAccess()) {
                    Show();
                } else {
                    Dispatcher.UIThread.Post(Show);
                }
            } catch {
                Interlocked.Exchange(ref dialogOpen, 0);
                ShowNativeDialog(ex.GetType().Name, "NEXTUTAU");
            }
        }

        static Window? TryGetActiveWindow() {
            try {
                if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) {
                    return desktop.Windows.FirstOrDefault(w => w.IsActive)
                        ?? desktop.MainWindow
                        ?? desktop.Windows.FirstOrDefault();
                }
            } catch {
                // Application may already be tearing down.
            }
            return null;
        }

        internal static void ShowFallback(CrashNotice notice) {
            ShowNativeDialog($"{notice.RecoveryMessage}\n\n{notice.Report}", "崩溃了！");
        }

        static void ShowNativeDialog(string body, string title) {
            try {
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) {
                    MessageBoxW(IntPtr.Zero, Truncate(body, 1500), title, 0x00000010u);
                } else {
                    Console.Error.WriteLine(body);
                }
            } catch {
                // Last resort — nothing else we can do.
            }
        }

        static string Truncate(string text, int max) {
            if (string.IsNullOrEmpty(text) || text.Length <= max) {
                return text;
            }
            return text.Substring(0, max - 3) + "...";
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        static extern int MessageBoxW(IntPtr hWnd, string lpText, string lpCaption, uint uType);
    }
}
