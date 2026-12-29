using System;
using System.Runtime.InteropServices;
using Serilog;

namespace OpenUtau.App.Performance {
    /// <summary>只请求当前进程的执行速度与 WDDM 调度优先级，不更改显卡时钟或系统电源方案。</summary>
    internal sealed class WindowsForegroundHints {
        const int ProcessPowerThrottling = 4;
        const uint ExecutionSpeed = 1;
        const int AboveNormal = 3;
        static readonly IntPtr CurrentProcess = new(-1);
        PowerThrottling? savedPower;
        int? savedGpu;

        [StructLayout(LayoutKind.Sequential)]
        struct PowerThrottling {
            public uint Version;
            public uint ControlMask;
            public uint StateMask;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetProcessInformation(IntPtr process, int infoClass, ref PowerThrottling info, int size);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetProcessInformation(IntPtr process, int infoClass, ref PowerThrottling info, int size);
        [DllImport("gdi32.dll")]
        static extern int D3DKMTGetProcessSchedulingPriorityClass(IntPtr process, out int priority);
        [DllImport("gdi32.dll")]
        static extern int D3DKMTSetProcessSchedulingPriorityClass(IntPtr process, int priority);

        internal static bool IsPowerThrottled() {
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 16299)) return false;
            var state = new PowerThrottling { Version = 1 };
            return GetProcessInformation(CurrentProcess, ProcessPowerThrottling, ref state, Marshal.SizeOf<PowerThrottling>()) &&
                (state.StateMask & ExecutionSpeed) != 0;
        }

        internal bool Applied => savedPower.HasValue || savedGpu.HasValue;

        public void SetBoosted(bool enabled) {
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 16299)) return;
            try {
                int size = Marshal.SizeOf<PowerThrottling>();
                if (enabled && !savedPower.HasValue) {
                    var current = new PowerThrottling { Version = 1 };
                    if (GetProcessInformation(CurrentProcess, ProcessPowerThrottling, ref current, size)) {
                        // 显式退出 EcoQoS，保留系统对其他位（如计时器分辨率）的策略。
                        var boost = current;
                        boost.ControlMask |= ExecutionSpeed;
                        boost.StateMask &= ~ExecutionSpeed;
                        if (SetProcessInformation(CurrentProcess, ProcessPowerThrottling, ref boost, size)) {
                            savedPower = current;
                        }
                    }
                } else if (!enabled && savedPower is { } original &&
                        SetProcessInformation(CurrentProcess, ProcessPowerThrottling, ref original, size)) {
                    savedPower = null;
                }
                if (enabled && !savedGpu.HasValue &&
                        D3DKMTGetProcessSchedulingPriorityClass(CurrentProcess, out int priority) >= 0 &&
                        priority < AboveNormal && D3DKMTSetProcessSchedulingPriorityClass(CurrentProcess, AboveNormal) >= 0) {
                    savedGpu = priority;
                } else if (!enabled && savedGpu is int previous &&
                        D3DKMTSetProcessSchedulingPriorityClass(CurrentProcess, previous) >= 0) {
                    savedGpu = null;
                }
            } catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException) {
                Log.Debug(e, "Foreground scheduling hints unavailable.");
            }
        }
    }
}
