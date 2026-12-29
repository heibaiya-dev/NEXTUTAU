using System;
using System.Runtime.InteropServices;
using OpenUtau.Core.DiffSinger;
using Serilog;

namespace OpenUtau.App.Performance {
    /// <summary>读取驱动的当前事件位，不用标称频率或一段历史计数推测硬件故障。</summary>
    internal sealed class WindowsLimitProbe {
        internal enum Cause { None, EcoQoS, GpuThermalPolicy, GpuPower, HardwareThermal, PowerBrake, AppClocks }
        internal readonly record struct Sample(Cause Reason, uint Clock = 0, uint Load = 0) {
            internal string Explain(bool zh) {
                string text = (Reason, zh) switch {
                    (Cause.EcoQoS, true) => "Windows 启用了当前进程的执行速度限制（EcoQoS）。",
                    (Cause.EcoQoS, false) => "Windows has enabled execution-speed throttling (EcoQoS) for this process.",
                    (Cause.GpuThermalPolicy, true) => "NVIDIA 驱动报告软件温控限频（SW Thermal Slowdown）。",
                    (Cause.GpuThermalPolicy, false) => "The NVIDIA driver reports SW Thermal Slowdown.",
                    (Cause.GpuPower, true) => "显卡达到驱动设置的功耗上限。",
                    (Cause.GpuPower, false) => "The GPU has reached its software power cap.",
                    (Cause.HardwareThermal, true) => "显卡已触发硬件温度保护，请检查散热。",
                    (Cause.HardwareThermal, false) => "GPU thermal protection is active. Check cooling.",
                    (Cause.PowerBrake, true) => "显卡触发硬件供电保护，请检查供电。",
                    (Cause.PowerBrake, false) => "GPU power brake is active. Check the power supply.",
                    (Cause.AppClocks, true) => "驱动报告应用时钟上限。",
                    (Cause.AppClocks, false) => "The driver reports an application clock limit.",
                    _ => string.Empty,
                };
                return Clock == 0 ? text : $"{text}\nGPU {Load}%  ·  {Clock:N0} MHz";
            }
        }

        // NVML: Idle、Sync Boost、Display Clock 并不表示正在限制本应用。
        internal static Cause Classify(ulong reasons, uint load) {
            if (load <= 50) return Cause.None;
            if ((reasons & 0x40) != 0) return Cause.HardwareThermal;
            if ((reasons & 0x80) != 0) return Cause.PowerBrake;
            if ((reasons & 0x20) != 0) return Cause.GpuThermalPolicy;
            if ((reasons & 0x04) != 0) return Cause.GpuPower;
            if ((reasons & 0x02) != 0) return Cause.AppClocks;
            return Cause.None;
        }

        bool unavailable;
        [StructLayout(LayoutKind.Sequential)]
        struct Utilization { public uint Gpu, Memory; }
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("nvml.dll")] static extern int nvmlInit_v2();
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("nvml.dll")] static extern int nvmlShutdown();
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("nvml.dll")] static extern int nvmlDeviceGetCount_v2(out uint count);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("nvml.dll")] static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("nvml.dll")] static extern int nvmlDeviceGetCurrentClocksThrottleReasons(IntPtr device, out ulong reasons);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("nvml.dll")] static extern int nvmlDeviceGetUtilizationRates(IntPtr device, out Utilization rates);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("nvml.dll")] static extern int nvmlDeviceGetClockInfo(IntPtr device, uint type, out uint mhz);

        internal Sample Read() {
            if (WindowsForegroundHints.IsPowerThrottled()) return new(Cause.EcoQoS);
            if (unavailable || !PerformanceProfile.RecentNvidiaWork) return default;
            try {
                if (nvmlInit_v2() != 0) {
                    unavailable = true;
                    return default;
                }
                try {
                    // NVML 编号与 DirectML 编号不等价。多 NVIDIA 卡不能靠索引猜是哪块卡。
                    if (nvmlDeviceGetCount_v2(out var count) != 0 || count != 1 ||
                        nvmlDeviceGetHandleByIndex_v2(0, out var device) != 0 ||
                        nvmlDeviceGetUtilizationRates(device, out var rates) != 0 ||
                        nvmlDeviceGetCurrentClocksThrottleReasons(device, out var reasons) != 0) return default;
                    var cause = Classify(reasons, rates.Gpu);
                    if (cause == Cause.None) return default;
                    if (nvmlDeviceGetClockInfo(device, 0, out uint mhz) != 0) mhz = 0;
                    return new(cause, mhz, rates.Gpu);
                } finally {
                    nvmlShutdown();
                }
            } catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) {
                unavailable = true;
                Log.Debug(e, "NVML monitoring unavailable.");
                return default;
            }
        }
    }
}
