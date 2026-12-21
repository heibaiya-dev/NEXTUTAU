using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Classic.Hifisampler;
using OpenUtau.Core;
using OpenUtau.Core.Analysis;
using OpenUtau.Core.DiffSinger;
using OpenUtau.Core.Render;
using Serilog;

namespace OpenUtau.Classic.Helios;

/// <summary>原生绑定失败后不能在同一进程反复重试静态构造器。只切换当前会话的未缓存乐句。</summary>
internal static class HeliosRuntime
{
    private static readonly WorldlineRenderer acoustic = new(version: 10);
    private static int unavailable;
    internal static bool Unavailable => Volatile.Read(ref unavailable) != 0;

    private static int cpuReported;

    /// <summary>备用运行库仍使用原有模型。只在真正产出乐句后报告一次。</summary>
    internal static void ReportCpuFallback()
    {
        if (!OnnxNative.UsingCpuFallback || Interlocked.Exchange(ref cpuReported, 1) != 0) return;
        DocManager.Inst.PostOnUIThread?.Invoke(() => DocManager.Inst.ExecuteCmd(
            new ToastNotification("MainWindow", "Helios: using backup CPU runtime.", "errors.helios.cpu")
            { type = "Information", durationSec = 7 }));
    }

    /// <summary>
    /// WORLDLINE-R 的第 10 版使用 WORLD 声码器，不调用 HNSEP 或神经声码器。
    /// 它自行处理响度、进度和独立的 wdl-v10 缓存，不写入 Helios 的乐句文件。
    /// </summary>
    internal static Task<RenderResult> RenderAcoustic(RenderPhrase phrase, Progress progress, int trackNo,
        CancellationTokenSource cancellation, bool isPreRender, RenderPhraseEvents? renderEvents, Exception? failure = null)
    {
        cancellation.Token.ThrowIfCancellationRequested();
        ValidatePackages();
        cancellation.Token.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref unavailable, 1) == 0)
        {
            Log.Warning(failure, "Helios: native ONNX Runtime unavailable, rendering uncached phrases with WORLDLINE-R until restart.");
            const string message = "Helios: ONNX Runtime unavailable. Using WORLDLINE-R for uncached phrases.";
            DocManager.Inst.PostOnUIThread?.Invoke(() => DocManager.Inst.ExecuteCmd(
                new ToastNotification("MainWindow", message, "errors.helios.worldline", failure) { durationSec = 12 }));
        }
        return acoustic.Render(phrase, progress, trackNo, cancellation, isPreRender, renderEvents);
    }

    /// <summary>即使本机运行库不可用，仍提示缺少的模型包和不兼容的采样参数。</summary>
    private static void ValidatePackages()
    {
        string separator = PackageManager.Inst.GetInstalledPath(Hnsep.PackageId)
            ?? throw new MissingPackageException(Hnsep.PackageId);
        string config = Path.Combine(separator, "hnsep.yaml");
        if (!File.Exists(config)) throw new MissingPackageException(Hnsep.PackageId);
        HnsepConfig hnsep = Yaml.DefaultDeserializer.Deserialize<HnsepConfig>(File.ReadAllText(config))
            ?? throw new InvalidDataException("Helios: invalid hnsep.yaml.");
        if (hnsep.sample_rate != HeliosSource.Rate || hnsep.n_fft <= 0 || hnsep.hop_length <= 0)
        {
            throw new InvalidDataException("Helios: incompatible HNSEP configuration.");
        }
        RequireModel(separator, hnsep.model, Hnsep.PackageId);
        string folder = PackageManager.Inst.GetInstalledPath(HifiVocoder.PackageId)
            ?? throw new MissingPackageException(HifiVocoder.PackageId);
        config = Path.Combine(folder, "vocoder.yaml");
        if (!File.Exists(config)) throw new MissingPackageException(HifiVocoder.PackageId);
        DsVocoderConfig vocoder = Yaml.DefaultDeserializer.Deserialize<DsVocoderConfig>(File.ReadAllText(config))
            ?? throw new InvalidDataException("Helios: invalid vocoder.yaml.");
        new HifiSamplerConfig().Validate(vocoder);
        RequireModel(folder, vocoder.model, HifiVocoder.PackageId);
    }

    private static void RequireModel(string folder, string name, string package)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new MissingPackageException(package);
        FileInfo model = new(Path.Combine(folder, name));
        if (!model.Exists || model.Length == 0) throw new MissingPackageException(package);
    }
}
