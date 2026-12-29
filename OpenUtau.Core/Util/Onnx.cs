using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Microsoft.ML.OnnxRuntime;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core {
    public class GpuInfo {
        public int deviceId;
        public string description = "";

        override public string ToString() {
            return $"[{deviceId}] {description}";
        }
    }

    public enum OnnxRunnerChoice {
        Default,
        CPU,
    }

    public class Onnx {
#if ONNXRUNTIME_CUDA
        // Windows CUDA package (#2624): require Toolkit runtime + driver ≥12.8, else fall back to CPU options.
        private static bool cudaAvailable = OS.IsWindows()
            ? CudaGpuDetector.IsCudaAvailable(12, 8) && CudaGpuDetector.IsCuDnnAvailable() && CudaGpuDetector.IsCudaRuntimeAvailable()
            : OS.IsLinux() && CudaGpuDetector.IsCudaAvailable() && CudaGpuDetector.IsCuDnnAvailable();
#else
        private static bool cudaAvailable = OS.IsLinux() && CudaGpuDetector.IsCudaAvailable() && CudaGpuDetector.IsCuDnnAvailable();
#endif

        // 创建 CPU 会话并不依赖显卡枚举。避免在 Onnx 的类型初始化器里调用本机代码，
        // 否则一次显卡探测失败会使后续每次推理都抛出 TypeInitializationException。
        private static readonly Lazy<Dictionary<int, OrtEpDevice>> deviceList = new(LoadDirectMlDevices);
        private static Dictionary<int, OrtEpDevice> devices => deviceList.Value;

        /// <summary>仅在 Windows 上按需枚举 DirectML 设备，探测失败时仍允许 CPU 路径。</summary>
        private static Dictionary<int, OrtEpDevice> LoadDirectMlDevices()
        {
            if (!OS.IsWindows() || OnnxNative.UsingCpuFallback) return [];
            try
            {
                return initializeDevices();
            }
            catch (Exception error) when (error is OnnxRuntimeException or DllNotFoundException
                or EntryPointNotFoundException or BadImageFormatException || IsNativeLoadFailure(error))
            {
                Log.Warning(error, "Could not enumerate ONNX DirectML devices.");
                return [];
            }
        }

        /// <summary>只识别 ONNX 原生依赖的加载错误。模型、输入、其它 DLL 和取消异常继续上报。</summary>
        public static bool IsNativeLoadFailure(Exception error) => IsNativeLoadFailure(error, false);

        private static bool IsNativeLoadFailure(Exception error, bool nativeInitializer)
        {
            if (error is AggregateException batch)
            {
                if (batch.InnerExceptions.Count == 0) return false;
                foreach (Exception inner in batch.InnerExceptions)
                {
                    if (!IsNativeLoadFailure(inner, nativeInitializer)) return false;
                }
                return true;
            }
            if (error is TypeInitializationException init && init.InnerException != null)
            {
                nativeInitializer |= init.TypeName?.StartsWith("Microsoft.ML.OnnxRuntime.", StringComparison.Ordinal) == true;
                return IsNativeLoadFailure(init.InnerException, nativeInitializer);
            }
            if (error is System.Reflection.TargetInvocationException invocation && invocation.InnerException != null)
            {
                return IsNativeLoadFailure(invocation.InnerException, nativeInitializer);
            }
            return (error is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
                && (nativeInitializer || error.Message.Contains("onnxruntime", StringComparison.OrdinalIgnoreCase));
        }

        private static Dictionary<int, OrtEpDevice> initializeDevices() {
            var env = OrtEnv.Instance();
            var ortDevices = env.GetEpDevices();

            return ortDevices
                .Where(device => device.EpName.Contains("dml", StringComparison.OrdinalIgnoreCase))
                .Select((device, index) => new { index, device })
                .Where(x => !WindowsGpuDetector.IsIndirectDisplayAdapter(x.device.HardwareDevice.Metadata.Entries))
                .ToDictionary(x => x.index, x => x.device);
        }

        // ---- WebGPU plugin execution provider ----------------------------------
        // The native WebGPU EP ships as a plugin library that has to be registered
        // with OrtEnv before its devices show up in GetEpDevices(). It is only
        // packaged for macOS here, so every other platform reports it unavailable.

        /// <summary>EP name reported by the WebGPU plugin library.</summary>
        private const string WebGpuEpName = "WebGpuExecutionProvider";
        /// <summary>Registration name is arbitrary, only used to unregister.</summary>
        private const string WebGpuRegistrationName = "openutau_webgpu";
        /// <summary>Name of the plugin library inside Microsoft.ML.OnnxRuntime.EP.WebGpu.</summary>
        private const string WebGpuLibraryName = "libonnxruntime_providers_webgpu.dylib";

        /// <summary>Minimum ONNX Runtime the plugin library actually works with. The
        /// package advertises "1.24.4 or later", but its binary is built against ORT
        /// API 30: 1.24.x kills the process natively while an InferenceSession is
        /// created, and 1.26.x rejects the library outright, so both are unusable.</summary>
        private const int WebGpuMinMajor = 1;
        private const int WebGpuMinMinor = 30;

        private static readonly object webGpuLock = new object();
        private static bool webGpuInitialized;
        private static bool webGpuReady;
        private static List<OrtEpDevice> webGpuDevices = new List<OrtEpDevice>();

        private static void EnsureWebGpuInitialized() {
            lock (webGpuLock) {
                if (webGpuInitialized) {
                    return;
                }
                webGpuInitialized = true;
                webGpuReady = RegisterWebGpu();
            }
        }

        private static bool RegisterWebGpu() {
            if (!OS.IsMacOS()) {
                return false;
            }
            try {
                var env = OrtEnv.Instance();
                string version = env.GetVersionString();
                if (!OnnxRuntimeVersion.IsAtLeast(version, WebGpuMinMajor, WebGpuMinMinor)) {
                    Log.Warning("WebGPU runner needs ONNX Runtime {Major}.{Minor} or newer, but {Version} is loaded.",
                        WebGpuMinMajor, WebGpuMinMinor, version);
                    return false;
                }
                string? libraryPath = findWebGpuLibrary();
                if (libraryPath == null) {
                    Log.Information("WebGPU runner is not available: {Library} was not found next to the executable.",
                        WebGpuLibraryName);
                    return false;
                }
                env.RegisterExecutionProviderLibrary(WebGpuRegistrationName, libraryPath);
                var found = env.GetEpDevices()
                    .Where(device => string.Equals(device.EpName, WebGpuEpName, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (found.Count == 0) {
                    Log.Warning("WebGPU runner loaded {Library} but it reported no devices.", libraryPath);
                    return false;
                }
                webGpuDevices = found;
                Log.Information("WebGPU runner is ready with {Count} device(s).", found.Count);
                for (int i = 0; i < found.Count; i++) {
                    // Logged in full because a second entry can be the same physical GPU
                    // enumerated twice, and picking it aborts the process (see getGpuInfo).
                    Log.Information("WebGPU device {Index}: {Description} [{Metadata}]", i,
                        describe(found[i]),
                        string.Join(", ", found[i].HardwareDevice.Metadata.Entries.Select(entry => $"{entry.Key}={entry.Value}")));
                }
                return true;
            } catch (Exception e) {
                // Registration validates the plugin ABI, so a mismatched core fails
                // here with a managed exception rather than at session creation.
                Log.Error(e, "Failed to register the WebGPU execution provider.");
                return false;
            }
        }

        /// <summary>Locates the plugin library in the places a framework dependent
        /// build, an app bundle or a flat output directory put it.</summary>
        private static string? findWebGpuLibrary() {
            string baseDir = AppContext.BaseDirectory;
            // The package ships the library with a "lib" prefix on macOS; keep the
            // unprefixed name as a fallback so a packaging change does not silently
            // disable the runner.
            string[] names = { WebGpuLibraryName, "onnxruntime_providers_webgpu.dylib" };
            var candidates = names
                .SelectMany(name => new[] {
                    Path.Combine(baseDir, name),
                    Path.Combine(baseDir, "runtimes", "osx-arm64", "native", name),
                    Path.Combine(baseDir, "..", "Resources", name),
                });
            foreach (var candidate in candidates) {
                try {
                    string full = Path.GetFullPath(candidate);
                    if (File.Exists(full)) {
                        return full;
                    }
                } catch (Exception) {
                    // A malformed path is simply not a candidate.
                }
            }
            return null;
        }

        /// <summary>Whether the WebGPU plugin EP is registered and reported a device.</summary>
        public static bool IsWebGpuAvailable() {
            EnsureWebGpuInitialized();
            return webGpuReady;
        }

        private const string DiffSingerAuto = "Auto (DiffSinger)";
        private static readonly Lazy<OrtEpDevice?> autoDevice = new(FindAutoDevice);

        /// <summary>只自动选择内存充足的独显；未知、共享显存和虚拟适配器都保留 CPU 路径。</summary>
        private static OrtEpDevice? FindAutoDevice() {
            foreach (var device in devices.Values) {
                var info = device.HardwareDevice.Metadata.Entries;
                if (info.TryGetValue("Discrete", out var discrete) && discrete == "1" &&
                    info.TryGetValue("DxgiVideoMemory", out var memory) &&
                    memory.EndsWith(" MB", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(memory.AsSpan(0, memory.Length - 3), out int mb) && mb >= 4000) {
                    return device;
                }
            }
            return null;
        }

        // 自动模式只给 DiffSinger 选择设备，不改变分析器、其它渲染器或手选 CPU 的行为。
        private static OrtEpDevice? AutoDiffSingerDevice =>
            getRunner() == DiffSingerAuto ? autoDevice.Value : null;

        internal static bool HasAutoDiffSingerGpu => AutoDiffSingerDevice != null;

        // 只标记实际创建成功的 NVIDIA 会话。偏好可能已改变，GPU 建图也可能已回退到 CPU。
        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<InferenceSession, object> nvidiaSessions = new();
        internal static bool UsesNvidia(InferenceSession session) => nvidiaSessions.TryGetValue(session, out _);

        internal static bool IsNvidiaDevice(uint vendorId, string? vendor) => vendorId == 0x10DE ||
            (vendorId == 0 && vendor?.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) == true);

        static bool IsNvidiaDevice(OrtEpDevice device) =>
            IsNvidiaDevice(device.HardwareDevice.VendorId, device.HardwareDevice.Vendor);

        public static List<string> getRunnerOptions() {
            if (OS.IsWindows()) {
#if ONNXRUNTIME_CUDA
                return cudaAvailable
                    ? new List<string> { "CPU", "CUDA" }
                    : new List<string> { "CPU" };
#else
                return new List<string> {
                    DiffSingerAuto,
                    "CPU",
                    "DirectML"
                };
#endif
            } else if (OS.IsMacOS()) {
                var options = new List<string> { "CPU" };
                if (IsWebGpuAvailable()) {
                    options.Add("WebGPU");
                }
                return options;
            } else if (cudaAvailable) {
                return new List<string> {
                "CPU",
                "CUDA"
                };
            } else if (OS.IsAndroid()) {
                return new List<string> {
                "CPU",
                "NNAPI"
                };
            }
            return new List<string> {
                "CPU"
            };
        }

        private static string describe(OrtEpDevice device) {
            foreach (var item in device.HardwareDevice.Metadata.Entries) {
                if (item.Key.ToLower() == "description") {
                    return $"{item.Value} ({device.HardwareDevice.Type})";
                }
            }
            return $"{device.EpName} {device.HardwareDevice.Vendor} ({device.HardwareDevice.Type})";
        }

        public static List<GpuInfo> getGpuInfo() {
            if (cudaAvailable) {
                return CudaGpuDetector.GetCudaDevices();
            }

            if (OS.IsAndroid()) {
                return new List<GpuInfo>{new GpuInfo {
                    deviceId = 0, // eliminate exception of taking OnnxGpuOptions[0]
                }};
            }
            if (OS.IsMacOS()) {
                if (!IsWebGpuAvailable()) {
                    return new List<GpuInfo>();
                }
                // Every enumerated device is offered. Which index actually works is not
                // stable across machines (there are reports of the second entry rendering
                // while the first does not), so the picker must not assume index 0 is the
                // good one. A device that cannot be used aborts the process inside the
                // plugin (ep::adapter::CreateTensorFromApiValue -> std::terminate,
                // microsoft/onnxruntime#33557), which no managed fallback can catch, so
                // the list is logged in full - see RegisterWebGpu - to make the next
                // report diagnosable.
                return webGpuDevices
                    .Select((device, index) => new GpuInfo { deviceId = index, description = describe(device) })
                    .ToList();
            }

            List<GpuInfo> gpuList = new List<GpuInfo>();
            // devices already excludes non-DirectML EPs and virtual/indirect adapters; keys are enumeration indexes.
            foreach (var entry in devices) {
                gpuList.Add(new GpuInfo {
                    deviceId = entry.Key,
                    description = describe(entry.Value),
                });
            }
            if (gpuList.Count == 0) {
                gpuList.Add(new GpuInfo {
                    deviceId = 0,
                });
            }
            return gpuList;
        }

        /// <summary>The runner the preference resolves to, always one of <see cref="getRunnerOptions"/>.</summary>
        private static string getRunner() {
            if (OnnxNative.UsingCpuFallback) return "CPU";
            List<string> runnerOptions = getRunnerOptions();
            string runner = Preferences.Default.OnnxRunner;
            if (String.IsNullOrEmpty(runner)) {
                runner = runnerOptions[0];
            }
            if (!runnerOptions.Contains(runner)) {
                // Happens after a runner is dropped, e.g. CoreML on macOS.
                Log.Information("Machine learning runner \"{Runner}\" is no longer available, using CPU.", runner);
                runner = "CPU";
            }
            return runner;
        }

        /// <summary>Whether a session created now runs on CPU, and so allows concurrent inference calls.</summary>
        public static bool IsCpuRunner() {
            return getRunner() is "CPU" or DiffSingerAuto;
        }

        /// <summary>
        /// True when ONNX inference should be treated as process-wide serialized:
        /// any non-CPU runner (DirectML / WebGPU / CUDA / NNAPI), or leftover accelerator
        /// sessions after the preference was switched back to CPU.
        /// Callers that optionally skip a global lock on pure CPU should consult this.
        /// A true result also excludes the concurrent CPU-only DiffSinger run path.
        /// </summary>
        public static bool NeedsProcessWideInferenceGate() {
            if (dmlInUse || webGpuInUse) return true;
            return getRunner() switch {
                "CPU" => false,
                DiffSingerAuto => autoDevice.Value != null,
                _ => true,
            };
        }

        /// <summary>Serializes DirectML session creation, inference and disposal. The Windows
        /// DirectML build of ONNX Runtime kills the process natively when those overlap, and the
        /// package is frozen at 1.24.4, so the ORT-side fixes will never ship as an upgrade.</summary>
        public static readonly object DmlLock = new object();

        /// <summary>Whether sessions created now run on the DirectML execution provider.</summary>
        public static bool IsDmlRunner() {
            return getRunner() == "DirectML";
        }

        public static bool IsCudaRunner() {
            return getRunner() == "CUDA";
        }

        /// <summary>Whether sessions created now run on the WebGPU plugin execution provider.</summary>
        public static bool IsWebGpuRunner() {
            return getRunner() == "WebGPU";
        }

        private readonly struct DmlScope : IDisposable {
            private readonly bool engaged;
            public DmlScope(bool engaged) { this.engaged = engaged; }
            public void Dispose() {
                if (engaged) {
                    System.Threading.Monitor.Exit(DmlLock);
                }
            }
        }

        private static readonly DmlScope NoDmlScope = new DmlScope(false);

        // 更换偏好后已缓存的会话仍可能用旧设备。WebGPU 跨会话并发 Run 同样不安全
        // (microsoft/onnxruntime#32561)，所有参与作用域的加速后端共用同一把锁。
        private static volatile bool dmlInUse;
        private static volatile bool webGpuInUse;

        /// <summary>串行保护加速器的建图、推理和释放。纯 CPU 进程在检查后立即放行。</summary>
        public static IDisposable EnterDmlScope() => EnterDmlScope(default);

        internal static IDisposable EnterDmlScope(System.Threading.CancellationToken token) {
            // 等待中的旧预渲染应及时释放歌手读租约；取得设备锁后再复查后端。
            if (token.CanBeCanceled) {
                token.ThrowIfCancellationRequested();
                while (!System.Threading.Monitor.TryEnter(DmlLock, 25)) token.ThrowIfCancellationRequested();
            } else {
                System.Threading.Monitor.Enter(DmlLock);
            }
            try {
                if (!NeedsProcessWideInferenceGate()) {
                    System.Threading.Monitor.Exit(DmlLock);
                    return NoDmlScope;
                }
                dmlInUse = true;
                return new DmlScope(true);
            } catch {
                System.Threading.Monitor.Exit(DmlLock);
                throw;
            }
        }

        /// <summary>Creates a session with the selected execution provider. A GPU provider
        /// failure falls back to CPU: the DirectML graph compiler rejects some models it cannot
        /// run, and the WebGPU EP can fail to build a pipeline for a model or a device.</summary>
        private static InferenceSession createSession(Func<InferenceSession> withProvider, Func<InferenceSession> cpu,
                bool autoDirectMl = false) {
            if (autoDirectMl || IsDmlRunner()) {
                // Before creating: whatever later runs on that session must keep the lock even if the
                // preference switches to CPU while the session is cached.
                dmlInUse = true;
                lock (DmlLock) {
                    try {
                        return withProvider();
                    } catch (Exception e) when (!IsNativeLoadFailure(e)) {
                        Log.Warning(e, "Failed to create a DirectML inference session, falling back to CPU.");
                        return cpu();
                    }
                }
            }
            if (IsCudaRunner()) {
                try {
                    return withProvider();
                } catch (Exception e) {
                    Log.Warning(e, "Failed to create a CUDA inference session, falling back to CPU.");
                    return cpu();
                }
            }
            if (IsWebGpuRunner()) {
                // The WebGPU EP has no thread safety contract yet (concurrent Run across
                // sessions crashes natively, microsoft/onnxruntime#32561), so only failures
                // that surface as managed exceptions can be caught and degraded here.
                webGpuInUse = true;
                try {
                    return withProvider();
                } catch (Exception e) {
                    Log.Warning(e, "Failed to create a WebGPU inference session, falling back to CPU.");
                    return cpu();
                }
            }
            return withProvider();
        }

        private static OrtEpDevice getWebGpuDevice() {
            EnsureWebGpuInitialized();
            if (webGpuDevices.Count == 0) {
                throw new InvalidOperationException("The WebGPU execution provider has no device.");
            }
            int index = Preferences.Default.OnnxGpu;
            if (index < 0 || index >= webGpuDevices.Count) {
                index = 0;
            }
            return webGpuDevices[index];
        }

        private static SessionOptions getOnnxSessionOptions() {
            SessionOptions options = new SessionOptions();
            try {
                ConfigureSession(options);
                return options;
            } catch {
                options.Dispose();
                throw;
            }
        }

        private static void ConfigureDirectMl(SessionOptions options, OrtEpDevice device) {
            options.EnableMemoryPattern = false;
            options.ExecutionMode = ExecutionMode.ORT_SEQUENTIAL;
            options.AppendExecutionProvider(OrtEnv.Instance(), [device], new Dictionary<string, string>());
        }

        /// <summary>为本次建图配置后端；仅 NVIDIA 适配器可以关联 NVML 的驱动事件。</summary>
        private static bool ConfigureSession(SessionOptions options) {
            string runner = getRunner();
            switch (runner) {
                case "DirectML":
                    if (!TryResolveDirectMlDevice(out var dmlDevice)) {
                        Log.Warning(
                            "DirectML requested but no EP device is available (OnnxGpu={Gpu}); using CPU session options",
                            Preferences.Default.OnnxGpu);
                        break;
                    }
                    ConfigureDirectMl(options, dmlDevice);
                    return IsNvidiaDevice(dmlDevice);
                case "WebGPU":
                    options.AppendExecutionProvider(
                        OrtEnv.Instance(),
                        new List<OrtEpDevice> { getWebGpuDevice() },
                        new Dictionary<string, string> { }
                     );
                    break;
                case "CUDA":
                    options.AppendExecutionProvider_CUDA(
                        CudaGpuDetector.ResolveDeviceId(CudaGpuDetector.GetCudaDevices(), Preferences.Default.OnnxGpu));
                    return OS.IsWindows();
                case "NNAPI":
                    options.AppendExecutionProvider_Nnapi();
                    break;
            }
            return false;
        }

        /// <summary>
        /// Prefs may keep a stale OnnxGpu index (e.g. 1) after GPU count changes or prefs copy.
        /// Fall back to the first available DirectML device instead of throwing KeyNotFoundException.
        /// </summary>
        static bool TryResolveDirectMlDevice(out OrtEpDevice device) {
            device = null!;
            int requested = Preferences.Default.OnnxGpu;
            if (devices.TryGetValue(requested, out device!)) {
                return true;
            }
            if (devices.Count == 0) {
                return false;
            }
            int fallbackId = devices.Keys.Min();
            device = devices[fallbackId];
            Log.Warning(
                "OnnxGpu index {Requested} is not available among DirectML devices [{Available}]; using {Fallback}",
                requested,
                string.Join(", ", devices.Keys.OrderBy(k => k)),
                fallbackId);
            if (Preferences.Default.OnnxGpu != fallbackId) {
                Preferences.Default.OnnxGpu = fallbackId;
                Preferences.Save();
            }
            return true;
        }

        /// <summary>
        /// CUDA EP loads external-data models more reliably from a path than from a byte[].
        /// Cache the bytes under CachePath so repeated loads reuse the same file.
        /// </summary>
        private static string getCachedModelPath(byte[] model) {
            Directory.CreateDirectory(PathManager.Inst.CachePath);
            string hash = Convert.ToHexString(SHA256.HashData(model));
            string modelPath = Path.Combine(PathManager.Inst.CachePath, $"onnx-{hash}.onnx");
            if (File.Exists(modelPath)) {
                return modelPath;
            }
            string tempPath = $"{modelPath}.{Guid.NewGuid():N}.tmp";
            try {
                File.WriteAllBytes(tempPath, model);
                try {
                    File.Move(tempPath, modelPath, false);
                } catch (IOException) when (File.Exists(modelPath)) {
                }
            } finally {
                if (File.Exists(tempPath)) {
                    File.Delete(tempPath);
                }
            }
            return modelPath;
        }

        public static InferenceSession getInferenceSession(byte[] model, OnnxRunnerChoice runnerChoice = OnnxRunnerChoice.Default) {
            if (runnerChoice == OnnxRunnerChoice.CPU) {
                return new InferenceSession(model);
            }
            // CUDA: load from a cached path (external data / EP quirks with in-memory models).
            if (getRunner() == "CUDA") {
                return CreateAcceleratorSession(() => createSession(
                    () => {
                        using var options = getOnnxSessionOptions();
                        return new InferenceSession(getCachedModelPath(model), options);
                    },
                    () => new InferenceSession(model)));
            }
            // The usings hold the SessionOptions alive across the native session creation: the
            // binding passes options.Handle as a raw pointer and never looks at options again,
            // so a GC could otherwise finalize the managed options and free the native ones
            // while the native call is still running.
            return CreateAcceleratorSession(() => createSession(
                () => {
                    using var options = getOnnxSessionOptions();
                    return new InferenceSession(model, options);
                },
                () => new InferenceSession(model)));
        }

        public static InferenceSession getInferenceSession(string modelPath, OnnxRunnerChoice runnerChoice = OnnxRunnerChoice.Default) {
            if (runnerChoice == OnnxRunnerChoice.CPU) {
                return new InferenceSession(modelPath);
            }
            return CreatePathSession(modelPath, null, null);
        }

        /// <summary>自动模式让短音素编码留在 CPU，扩散与声码器才使用独显；不改写设备偏好。</summary>
        internal static InferenceSession CreateDiffSingerSession(string modelPath, Action<SessionOptions> configure,
                bool allowAutoGpu) => CreatePathSession(modelPath, configure, allowAutoGpu ? AutoDiffSingerDevice : null);

        private static InferenceSession CreatePathSession(string modelPath, Action<SessionOptions>? configure,
                OrtEpDevice? autoGpu) {
            InferenceSession Create(bool useProvider) {
                using var options = new SessionOptions();
                bool nvidia = useProvider && autoGpu == null && ConfigureSession(options);
                configure?.Invoke(options);
                if (useProvider && (autoGpu != null && DiffSinger.PerformanceProfile.Level >= 3 ||
                        configure != null && DiffSinger.PerformanceProfile.Level == 4 && IsDmlRunner() && devices.Count != 0)) {
                    // DirectML 负责大卷积；小型形状计算只用一个线程，避免与下一句的 CPU 预测争抢核心。
                    options.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_BASIC;
                    options.IntraOpNumThreads = 1;
                }
                if (useProvider && autoGpu != null) {
                    ConfigureDirectMl(options, autoGpu);
                    nvidia = IsNvidiaDevice(autoGpu);
                    Log.Information("DiffSinger auto: DirectML on {Device}", describe(autoGpu));
                }
                var session = new InferenceSession(modelPath, options);
                if (nvidia) nvidiaSessions.Add(session, new object());
                return session;
            }
            return CreateAcceleratorSession(() => createSession(() => Create(true), () => Create(false), autoGpu != null));
        }

        /// <summary>
        /// Breadcrumb + crash report for accelerator session create. Does not change runner prefs.
        /// Managed failures are rethrown so the render pipeline can show them; native AV still
        /// kills the process, but leaves evidence for CrashReport on the next launch.
        /// </summary>
        static InferenceSession CreateAcceleratorSession(Func<InferenceSession> factory) {
            CrashReport.MarkOnnxSessionCreateStarting();
            try {
                var session = factory();
                CrashReport.MarkOnnxSessionCreateFinished();
                return session;
            } catch (Exception e) {
                CrashReport.MarkOnnxSessionCreateFinished();
                CrashReport.Write(e, "onnx-session-create", writeDump: false);
                Log.Error(e, "ONNX accelerator session create failed");
                throw;
            }
        }

        public static void VerifyInputNames(InferenceSession session, IEnumerable<NamedOnnxValue> inputs) {
            var givenInputNames = inputs.Select(v => v.Name).ToHashSet();
            if (givenInputNames.Count == session.InputNames.Count && givenInputNames.IsSupersetOf(session.InputNames)) return;
            var sessionInputNames = session.InputNames.ToHashSet();
            var missing = sessionInputNames
                .Except(givenInputNames)
                .OrderBy(s => s, StringComparer.InvariantCulture)
                .ToArray();
            if (missing.Length > 0) {
                throw new ArgumentException("Missing input(s) for the inference session: " + string.Join(", ", missing));
            }
            var unexpected = givenInputNames
                .Except(sessionInputNames)
                .OrderBy(s => s, StringComparer.InvariantCulture)
                .ToArray();
            if (unexpected.Length > 0) {
                throw new ArgumentException("Unexpected input(s) for the inference session: " + string.Join(", ", unexpected));
            }
        }
    }
}
