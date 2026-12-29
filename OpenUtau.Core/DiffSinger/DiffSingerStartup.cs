using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Render;

namespace OpenUtau.Core.DiffSinger {
    /// <summary>在首句内重叠独立模型的准备，不预渲染假乐句，不改动模型、步数或缓存键。</summary>
    internal static class DiffSingerStartup {
        /// <summary>调用方已持有生命周期锁。所有显卡操作都留在原线程，只并行不需要歌手锁的 CPU 工作。</summary>
        internal static VarianceResult? Prepare(DiffSingerSinger singer, RenderPhrase phrase, CancellationToken token, int steps) {
            token.ThrowIfCancellationRequested();
            if (PerformanceProfile.Level == 0 || Environment.ProcessorCount < 3) return null;
            bool pipeline = PerformanceProfile.Level == 4 && Environment.ProcessorCount >= 6 && Onnx.IsDmlRunner();
            if (!pipeline && !Onnx.IsCpuRunner()) return null;
            var memory = GC.GetGCMemoryInfo();
            if (memory.TotalAvailableMemoryBytes is > 0 and < 1_500_000_000 ||
                memory.HighMemoryLoadThresholdBytes > 0 && memory.MemoryLoadBytes >= memory.HighMemoryLoadThresholdBytes) return null;

            lock (singer.SessionLock) {
                if (singer.acousticSession != null) return null;
                var config = singer.dsConfig;
                bool predict = config.useEnergyEmbed || config.useBreathinessEmbed || config.useTensionEmbed ||
                    config.useVoicingEmbed || config.useMouthOpeningEmbed;
                if (pipeline || Onnx.HasAutoDiffSingerGpu) {
                    if (PerformanceProfile.Level < 2 || !predict || singer.variancePredictor != null || !singer.HasVariancePredictor) return null;
                    return PrepareWithGpu(singer, phrase, token, steps);
                }
                if (Onnx.NeedsProcessWideInferenceGate()) return null;
                string path = Path.Combine(singer.Location, config.acoustic);
                var load = Task.Run(() => {
                    token.ThrowIfCancellationRequested();
                    var session = DiffSingerInference.Load(path, out ulong hash, cpuOnly: true);
                    return (session, hash);
                });
                VarianceResult? prediction = null;
                try {
                    singer.getVocoder();
                    token.ThrowIfCancellationRequested();
                    if (predict && singer.HasVariancePredictor) {
                        prediction = singer.getVariancePredictor()!.Process(phrase, token, steps);
                    }
                } catch {
                    // 不让后台任务越过生命周期锁，也不以第二个异常覆盖原始失败。
                    try { load.GetAwaiter().GetResult().session.Dispose(); } catch (Exception) { }
                    throw;
                }
                var (session, hash) = load.GetAwaiter().GetResult();
                singer.acousticHash = hash;
                singer.acousticSession = session;
                token.ThrowIfCancellationRequested();
                return prediction;
            }
        }

        /// <summary>CPU 参数预测与 DirectML 建图重叠，后续乐句可在上一句声学推理时提前预测。</summary>
        private static VarianceResult PrepareWithGpu(DiffSingerSinger singer, RenderPhrase phrase, CancellationToken token, int steps) {
            string directory = Path.Join(singer.Location, "dsvariance");
            var prediction = Task.Run(() => {
                token.ThrowIfCancellationRequested();
                var model = new DsVariance(directory, cpuOnly: true);
                try {
                    var result = model.Process(phrase, token, steps);
                    return (model, result);
                } catch {
                    model.Dispose();
                    throw;
                }
            });
            try {
                singer.getVocoder();
                token.ThrowIfCancellationRequested();
                singer.getAcousticSession();
            } catch {
                try { prediction.GetAwaiter().GetResult().model.Dispose(); } catch (Exception) { }
                throw;
            }
            var (predictor, curves) = prediction.GetAwaiter().GetResult();
            Volatile.Write(ref singer.variancePredictor, predictor);
            token.ThrowIfCancellationRequested();
            return curves;
        }
    }
}
