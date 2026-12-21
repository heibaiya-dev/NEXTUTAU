using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;
using Serilog;

namespace OpenUtau.Core {
    /// <summary>
    /// Windows 的 ORT 托管绑定只会初始化一次。在 NativeMethods 静态构造函数失败之前，
    /// 先尝试应用随附的 DirectML 运行库，再尝试相同版本、独立目录的 CPU 运行库。
    /// </summary>
    public static class OnnxNative {
        private const string Library = "onnxruntime.dll";
        private static readonly Lazy<IntPtr> runtime = new(Load);
        private static volatile bool usingCpuFallback;
        internal static bool UsingCpuFallback => usingCpuFallback;

        /// <summary>只注册当前应用包的解析器，不修改 PATH，也不在启动时加载推理引擎。</summary>
        public static void Register() {
            if (!OperatingSystem.IsWindows() || !Directory.Exists(Path.Combine(AppContext.BaseDirectory, "onnx-cpu"))) {
                return;
            }
            try {
                NativeLibrary.SetDllImportResolver(typeof(InferenceSession).Assembly, Resolve);
            } catch (InvalidOperationException e) {
                // 宿主已有自定义解析器时保留其行为。
                Log.Warning(e, "An ONNX Runtime resolver was already registered.");
            }
        }

        private static IntPtr Resolve(string name, Assembly assembly, DllImportSearchPath? searchPath) {
            return string.Equals(name, "onnxruntime", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, Library, StringComparison.OrdinalIgnoreCase) ? runtime.Value : IntPtr.Zero;
        }

        private static IntPtr Load() {
            string root = AppContext.BaseDirectory;
            string primary = Path.Combine(root, Library);
            IntPtr handle = TryLoad(primary, out string firstError);
            if (handle != IntPtr.Zero) return handle;

            string backup = Path.Combine(root, "onnx-cpu", Library);
            handle = TryLoad(backup, out string secondError);
            if (handle == IntPtr.Zero) {
                throw new DllNotFoundException(
                    $"ONNX Runtime ({RuntimeInformation.ProcessArchitecture}) could not load. " +
                    $"{primary}: {firstError}. {backup}: {secondError}. " +
                    "Repair the matching Microsoft Visual C++ v14 Redistributable and restart NEXTUTAU.");
            }
            usingCpuFallback = true;
            Log.Warning("ONNX Runtime could not load {Primary}: {Failure}. Using {Backup} on CPU for this process.",
                primary, firstError, backup);
            return handle;
        }

        /// <summary>仅从目标 DLL 所在目录、应用目录和系统目录解析依赖，避免插件工作目录中的旧副本。</summary>
        private static IntPtr TryLoad(string file, out string error) {
            // 系统和旧便携版可能有同名、仍导出 OrtGetApiBase 的低版本 DLL。
            // 绑定索取的 API 不在该版本内时，不能把这个句柄交给 NativeMethods。
            try {
                Version? binding = typeof(InferenceSession).Assembly.GetName().Version;
                var version = FileVersionInfo.GetVersionInfo(file);
                if (binding != null && version.FileMajorPart > 0 &&
                        (version.FileMajorPart != binding.Major || version.FileMinorPart < binding.Minor)) {
                    error = $"Native version {version.FileVersion} is incompatible with managed binding {binding}";
                    return IntPtr.Zero;
                }
            } catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception) {
                // 版本信息本身是可选的。让加载器返回真实错误码。
            }
            const DllImportSearchPath flags = DllImportSearchPath.UseDllDirectoryForDependencies
                | DllImportSearchPath.ApplicationDirectory | DllImportSearchPath.System32;
            IntPtr handle = LoadLibraryEx(file, IntPtr.Zero, flags);
            if (handle == IntPtr.Zero) {
                int code = Marshal.GetLastPInvokeError();
                error = $"Win32 {code} (0x{(0x80070000u | (uint)code):X8}) {new Win32Exception(code).Message}";
                return IntPtr.Zero;
            }
            // 绑定会缓存原生函数指针；只能释放未使用的模块，选中的句柄保留到进程退出。
            if (!NativeLibrary.TryGetExport(handle, "OrtGetApiBase", out _)) {
                NativeLibrary.Free(handle);
                error = "OrtGetApiBase not found";
                return IntPtr.Zero;
            }
            error = string.Empty;
            return handle;
        }

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("kernel32.dll", EntryPoint = "LoadLibraryExW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryEx(string file, IntPtr reserved, DllImportSearchPath flags);
    }
}
