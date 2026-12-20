using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using Serilog;

namespace OpenUtau.Core.Util {
    /// <summary>
    /// Writes text crash reports (+ Windows minidumps) when the process is dying.
    /// Native faults (e.g. DirectML AccessViolation) often skip managed catch blocks;
    /// the OS unhandled-exception filter still gets a chance to dump before exit.
    /// </summary>
    public static class CrashReport {
        const string OnnxAttemptFileName = "onnx-last-attempt.txt";
        const string NativeNoticeFileName = "pending-native.txt";
        const int MiniDumpWithThreadInfo = 0x00001000;
        const int MiniDumpWithUnloadedModules = 0x00000020;

        static int nativeFilterInstalled;
        static int fatalStarted;
        static UnhandledExceptionFilterDelegate? keepAliveFilter;

        // Shared by the dispatcher, Main, AppDomain and native filter. A secondary fault during
        // recovery must not overwrite the first report, save a second copy or open another viewer.
        public static bool TryBeginFatal() => Interlocked.CompareExchange(ref fatalStarted, 1, 0) == 0;

        public static void InstallNativeHandlers() {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) {
                return;
            }
            if (Interlocked.Exchange(ref nativeFilterInstalled, 1) != 0) {
                return;
            }
            keepAliveFilter = OnUnhandledNativeException;
            SetUnhandledExceptionFilter(keepAliveFilter);
        }

        /// <summary>
        /// Consumes only explicit crash evidence, never ordinary diagnostic reports. A failed
        /// native ONNX call can leave both files for the same incident. Show the native one once.
        /// </summary>
        public static string? TakePrevious() {
            try {
                return TakePrevious(PathManager.Inst.CrashReportsPath, PathManager.Inst.LogsPath);
            } catch {
                // An inaccessible data directory should not break the bootstrap before the guard.
                return null;
            }
        }

        internal static string? TakePrevious(string reports, string logs) {
            var native = TakeText(Path.Combine(reports, NativeNoticeFileName));
            var attempt = TakeText(Path.Combine(logs, OnnxAttemptFileName));
            if (!string.IsNullOrWhiteSpace(native)) {
                return native;
            }
            if (string.IsNullOrWhiteSpace(attempt)) {
                return null;
            }
            const string reason = "previous-onnx-session-create";
            var text = CreateText(new Exception("The previous process stopped while creating an ONNX session."),
                reason, attempt);
            WriteText(reports, text, reason, false);
            return text;
        }

        static string? TakeText(string path) {
            if (!File.Exists(path)) {
                return null;
            }
            // Claim before presenting. Even if the viewer fails, a new launch cannot loop on it.
            var claimed = path + "." + Guid.NewGuid().ToString("N");
            try {
                File.Move(path, claimed, overwrite: false);
                try {
                    return new FileInfo(claimed).Length <= 256 * 1024 ? File.ReadAllText(claimed) : null;
                } finally {
                    try { File.Delete(claimed); } catch { }
                }
            } catch {
                return null;
            }
        }

        public static void MarkOnnxSessionCreateStarting() {
            string? path = TryGetOnnxAttemptPath();
            if (path == null) {
                return;
            }
            try {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var sb = new StringBuilder();
                sb.AppendLine($"utc={DateTime.UtcNow:o}");
                sb.AppendLine($"pid={Environment.ProcessId}");
                sb.AppendLine($"runner={Preferences.Default.OnnxRunner}");
                sb.AppendLine($"onnxGpu={Preferences.Default.OnnxGpu}");
                sb.AppendLine($"os={RuntimeInformation.OSDescription}");
                sb.AppendLine($"rid={RuntimeInformation.RuntimeIdentifier}");
                File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
                Log.Warning(
                    "ONNX InferenceSession create starting (runner={Runner}, gpu={Gpu}). " +
                    "If the process dies here, a crash report will be built on next launch from {Path}",
                    Preferences.Default.OnnxRunner,
                    Preferences.Default.OnnxGpu,
                    path);
            } catch (Exception e) {
                Log.Debug(e, "Failed to write ONNX attempt breadcrumb");
            }
        }

        public static void MarkOnnxSessionCreateFinished() {
            string? path = TryGetOnnxAttemptPath();
            if (path == null) {
                return;
            }
            try {
                if (File.Exists(path)) {
                    File.Delete(path);
                }
            } catch (Exception e) {
                Log.Debug(e, "Failed to clear ONNX attempt breadcrumb");
            }
        }

        // Do not attach exception.Data, command lines, logs, settings or user profile paths.
        // A provider's message may echo credentials, even across lines. Suppress that entire field.
        internal static string SafeMessage(string message) {
            const string hidden = "[redacted]";
            try {
                return message.Length > 4096 || Regex.IsMatch(message,
                    @"authorization|bearer\s|basic\s|api[\s_-]?key|token|passw(?:or)?d|passphrase|secret|credential|cookie|private[\s_-]?key|access[\s_-]?key|://|\bkey\s*[:=]|\b(?:sk[-_]|ghp_|github_pat_|AIza)|[a-z0-9+/_=-]{32,}",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100))
                    ? hidden : message;
            } catch {
                return hidden;
            }
        }

        internal static string CreateText(Exception? ex, string reason, string? extra = null) {
            var sb = new StringBuilder();
            sb.AppendLine("NEXTUTAU crash report");
            sb.AppendLine($"utc={DateTime.UtcNow:o}");
            sb.AppendLine($"reason={SafeMessage(reason)}");
            sb.AppendLine($"pid={Environment.ProcessId}");
            sb.AppendLine($"version={Assembly.GetEntryAssembly()?.GetName().Version}");
            sb.AppendLine($"os={RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})");
            sb.AppendLine($"runtime={RuntimeInformation.FrameworkDescription} {RuntimeInformation.RuntimeIdentifier}");
            if (!string.IsNullOrWhiteSpace(extra)) {
                sb.AppendLine(SafeMessage(extra));
            }
            // Format the exception ourselves: ToString() can include arbitrary provider payloads.
            for (int i = 0; ex != null && i < 8; i++, ex = ex.InnerException) {
                sb.AppendLine();
                sb.Append($"{ex.GetType().FullName} (0x{ex.HResult:X8})");
                try {
                    sb.AppendLine($": {SafeMessage(ex.Message)}");
                    sb.AppendLine(new StackTrace(ex, fNeedFileInfo: false).ToString());
                } catch {
                    sb.AppendLine();
                }
                if (sb.Length > 64 * 1024) {
                    return sb.ToString(0, 64 * 1024) + "\n[truncated]";
                }
            }
            return sb.ToString();
        }

        /// <summary>Returns the exportable text even when the report directory is unavailable.</summary>
        public static string CaptureFatal(Exception ex, string reason, CrashRecovery recovery) {
            var text = CreateText(ex, reason, $"recovery={recovery.State} {recovery.Failure}".TrimEnd());
            try {
                WriteText(PathManager.Inst.CrashReportsPath, text, reason, false);
            } catch { }
            return text;
        }

        public static string? Write(Exception? ex, string reason, bool writeDump = true,
                string? extra = null, IntPtr exceptionPointers = default) {
            try {
                return WriteText(PathManager.Inst.CrashReportsPath, CreateText(ex, reason, extra),
                    reason, writeDump, exceptionPointers);
            } catch {
                return null;
            }
        }

        internal static string? WriteText(string dir, string text, string reason, bool writeDump,
                IntPtr exceptionPointers = default, bool native = false) {
            try {
                Directory.CreateDirectory(dir);
                string baseName = $"crash-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Sanitize(SafeMessage(reason))}-{Guid.NewGuid():N}";
                string textPath = Path.Combine(dir, baseName + ".txt");
                File.WriteAllText(textPath, text, Encoding.UTF8);
                if (native) {
                    // Write before invoking dbghelp, which may itself fail in a damaged process.
                    try { File.Copy(textPath, Path.Combine(dir, NativeNoticeFileName), overwrite: true); } catch { }
                }
                if (writeDump && RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) {
                    string dumpPath = Path.Combine(dir, baseName + ".dmp");
                    TryWriteMiniDump(dumpPath, exceptionPointers);
                }
                if (writeDump) {
                    // Process is likely dying — flush so the log sink hits disk.
                    try { Log.CloseAndFlush(); } catch { }
                }
                return textPath;
            } catch {
                return null;
            }
        }

        static string? TryGetOnnxAttemptPath() {
            try {
                string logs = PathManager.Inst.LogsPath;
                if (string.IsNullOrWhiteSpace(logs)) {
                    return null;
                }
                return Path.Combine(logs, OnnxAttemptFileName);
            } catch {
                return null;
            }
        }

        static string Sanitize(string reason) {
            foreach (char c in Path.GetInvalidFileNameChars()) {
                reason = reason.Replace(c, '_');
            }
            if (reason.Length > 48) {
                reason = reason.Substring(0, 48);
            }
            return string.IsNullOrWhiteSpace(reason) ? "unknown" : reason;
        }

        static int OnUnhandledNativeException(IntPtr exceptionInfo) {
            if (!TryBeginFatal()) {
                return 0;
            }
            try {
                uint code = 0;
                if (exceptionInfo != IntPtr.Zero) {
                    var pointers = Marshal.PtrToStructure<ExceptionPointers>(exceptionInfo);
                    if (pointers.ExceptionRecord != IntPtr.Zero) {
                        var record = Marshal.PtrToStructure<ExceptionRecord>(pointers.ExceptionRecord);
                        code = record.ExceptionCode;
                    }
                }
                string reason = $"native-0x{code:X8}";
                string text = CreateText(null, reason, $"Native unhandled exception code=0x{code:X8}");
                WriteText(PathManager.Inst.CrashReportsPath, text, reason, true, exceptionInfo, native: true);
            } catch {
                // Best effort only.
            }
            // EXCEPTION_CONTINUE_SEARCH — let the normal crash path proceed after we dumped.
            return 0;
        }

        static void TryWriteMiniDump(string dumpPath, IntPtr exceptionPointers) {
            try {
                using var fs = new FileStream(dumpPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
                using var process = Process.GetCurrentProcess();
                var exceptInfo = new MiniDumpExceptionInformation {
                    ThreadId = GetCurrentThreadId(),
                    ExceptionPointers = exceptionPointers,
                    ClientPointers = 0,
                };
                // Local-only diagnostic. Do not request data segments or the process handle table.
                int dumpType = MiniDumpWithThreadInfo | MiniDumpWithUnloadedModules;
                bool ok;
                unsafe {
                    ok = MiniDumpWriteDump(
                        process.Handle,
                        (uint)process.Id,
                        fs.SafeFileHandle,
                        dumpType,
                        exceptionPointers == IntPtr.Zero ? IntPtr.Zero : (IntPtr)(&exceptInfo),
                        IntPtr.Zero,
                        IntPtr.Zero);
                }
                if (!ok) {
                    try { File.Delete(dumpPath); } catch { }
                }
            } catch {
                try { File.Delete(dumpPath); } catch { }
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct ExceptionPointers {
            public IntPtr ExceptionRecord;
            public IntPtr ContextRecord;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct ExceptionRecord {
            public uint ExceptionCode;
            public uint ExceptionFlags;
            public IntPtr ExceptionRecordPtr;
            public IntPtr ExceptionAddress;
            public uint NumberParameters;
            // EXCEPTION_RECORD has ExceptionInformation[15] — unused here.
        }

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        struct MiniDumpExceptionInformation {
            public uint ThreadId;
            public IntPtr ExceptionPointers;
            public int ClientPointers;
        }

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        delegate int UnhandledExceptionFilterDelegate(IntPtr exceptionInfo);

        [DllImport("kernel32.dll")]
        static extern IntPtr SetUnhandledExceptionFilter(UnhandledExceptionFilterDelegate lpTopLevelExceptionFilter);

        [DllImport("kernel32.dll")]
        static extern uint GetCurrentThreadId();

        [DllImport("dbghelp.dll", SetLastError = true)]
        static extern bool MiniDumpWriteDump(
            IntPtr hProcess,
            uint processId,
            SafeFileHandle hFile,
            int dumpType,
            IntPtr exceptionParam,
            IntPtr userStreamParam,
            IntPtr callbackParam);
    }
}
