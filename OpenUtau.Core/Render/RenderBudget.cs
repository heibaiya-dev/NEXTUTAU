using System;
using System.Runtime.InteropServices;

namespace OpenUtau.Core.Render {
    /// <summary>按整机负载调节发放速度。外部重采样器常在等磁盘，不按逻辑核数封顶。</summary>
    internal sealed class RenderBudget {
        const long MiB = 1024 * 1024;
        const long UnitBytes = 32 * MiB;
        const int ExternalUnits = 3;
        readonly int compute;
        long memoryUnits;
        long sampledAt;
        ulong lastIdle, lastTotal;
        int target;
        internal int BuiltIn { get; private set; }
        internal int External { get; private set; }
        // 乐句还可能持有声学张量、频谱和原生缓冲，不能按单个音素的成本估算。
        internal int PhraseCapacity => memoryUnits < 16 ? 1 : BuiltIn;

        internal RenderBudget() : this(Environment.ProcessorCount) { }

        internal RenderBudget(int cores) {
            compute = Math.Max(1, cores - Math.Max(1, cores / 10));
        }

        [StructLayout(LayoutKind.Sequential)]
        struct MemoryStatus {
            public uint Length, Load;
            public ulong Total, Available, CommitLimit, CommitAvailable, Virtual, VirtualAvailable, Extended;
        }

        [DllImport("kernel32.dll")]
        static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);
        [DllImport("kernel32.dll")]
        static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

        internal void Refresh(int busy) {
            long now = Environment.TickCount64;
            if (target > 0 && now - sampledAt < 300) return;
            bool restart = target == 0 || now - sampledAt > 2500;
            sampledAt = now;
            double usage = -1;
            long headroom = long.MaxValue;
            if (OperatingSystem.IsWindows()) {
                if (GetSystemTimes(out ulong idle, out ulong kernel, out ulong user)) {
                    ulong total = kernel + user;
                    if (!restart && total > lastTotal && idle >= lastIdle) {
                        usage = 1 - (double)(idle - lastIdle) / (total - lastTotal);
                    }
                    lastIdle = idle;
                    lastTotal = total;
                }
                var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
                if (GlobalMemoryStatusEx(ref memory)) {
                    // 同时保留物理内存和提交空间，避免在页面文件即将耗尽时继续创建进程。
                    long reserve = Math.Clamp((long)memory.Total / 10, 1024 * MiB, 4096 * MiB);
                    headroom = Math.Min((long)memory.Available, (long)memory.CommitAvailable) - reserve;
                }
            }
            Adjust(restart, busy, usage, headroom);
        }

        internal void Adjust(bool restart, int busy, double usage, long headroom) {
            if (restart || target == 0) target = compute;
            // 无法获取内存采样时退回本地计算预算，不根据 CPU 空闲无限增发。
            if (headroom == long.MaxValue) target = Math.Min(target, compute);
            // 慢减快增，中间区保持不动。只有真正用完当前配额才扩容，不积攒空闲额度。
            if (usage >= 0.97) target -= Math.Max(1, target / 5);
            else if (usage >= 0.92) target -= Math.Max(1, target / 12);
            else if (headroom != long.MaxValue && usage is >= 0 and < 0.83 && busy >= target) target += Math.Max(1, target / 3);
            else if (usage < 0) target = Math.Min(target, compute);
            // 两类工作共享一次采样的余量，启动中的子进程可能还没分配工作集。
            memoryUnits = Math.Max(0, headroom / UnitBytes);
            int memoryLimit = (int)Math.Clamp(memoryUnits / ExternalUnits, 1, int.MaxValue);
            target = Math.Clamp(target, 1, Math.Max(compute, memoryLimit));
            BuiltIn = Math.Min(Math.Min(target, compute), (int)Math.Clamp(memoryUnits, 1, int.MaxValue));
            External = Math.Min(target, memoryLimit);
        }

        /// <summary>混合批次既要遵守总负载目标，也要按 32/96 MiB 共同扣减内存。极低余量时只串行推进。</summary>
        internal bool CanStart(int builtInBusy, int externalBusy, bool external) {
            int busy = builtInBusy + externalBusy;
            if (busy == 0) return true;
            if (busy >= target || (external ? externalBusy >= External : builtInBusy >= BuiltIn)) return false;
            long cost = builtInBusy + (long)externalBusy * ExternalUnits + (external ? ExternalUnits : 1);
            return cost <= memoryUnits;
        }
    }
}
