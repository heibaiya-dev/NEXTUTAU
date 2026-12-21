using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Classic.Hifisampler;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Classic.Helios;

/// <summary>Classic voicebank renderer. No resampler, wavtool or Python service is required.</summary>
public sealed class HeliosRenderer : IRenderer {
    public const string Version = "2.0";
    static readonly HashSet<string> supported = [
        Ustx.DYN, Ustx.PITD, Ustx.CLR, Ustx.CLRY, Ustx.XSY, Ustx.SHFT,
        Ustx.VEL, Ustx.VOL, Ustx.ATK, Ustx.DEC, Ustx.MODP, Ustx.ALT, Ustx.DIR,
        Ustx.GENC, Ustx.TENC, Ustx.BREC, Ustx.VOIC, Ustx.OPEC, Ustx.GRWC,
        HeliosControls.Nat, HeliosControls.Leg, HeliosControls.Art, HeliosControls.Neural,
    ];

    public USingerType SingerType => USingerType.Classic;
    public bool SupportsRenderPitch => false;
    public override string ToString() => Renderers.HELIOS;
    public bool SupportsExpression(UExpressionDescriptor descriptor) => supported.Contains(descriptor.abbr);
    public RenderPitchResult LoadRenderedPitch(RenderPhrase phrase) => null!;

    public UExpressionDescriptor[] GetSuggestedExpressions(USinger singer, URenderSettings renderSettings) => [
        new("Helios natural pitch", HeliosControls.Nat, 0, 100, 35) { type = UExpressionType.Curve },
        new("Helios legato", HeliosControls.Leg, 0, 100, 65) { type = UExpressionType.Curve },
        new("Helios articulation", HeliosControls.Art, 0, 100, 75) { type = UExpressionType.Curve },
        new("Helios neural transition", HeliosControls.Neural, 0, 100, 55) { type = UExpressionType.Curve }
    ];

    public RenderResult Layout(RenderPhrase phrase) => new() {
        positionMs = phrase.positionMs,
        leadingMs = phrase.leadingMs,
        estimatedLengthMs = phrase.durationMs + phrase.leadingMs
    };

    public Task<RenderResult> Render(RenderPhrase phrase, Progress progress, int trackNo,
            CancellationTokenSource cancellation, bool isPreRender = false, RenderPhraseEvents? renderEvents = null) {
        var token = cancellation.Token;
        return Task.Run(async () => {
            var result = Layout(phrase);
            string info = $"Track {trackNo + 1}: Helios {Version} {string.Join(" ", phrase.phones.Select(p => p.phoneme))}";
            progress.Complete(0, info);
            try {
                token.ThrowIfCancellationRequested();
                double start = result.positionMs - result.leadingMs;
                int count = Math.Max(1, checked((int)Math.Round(result.estimatedLengthMs * HeliosSource.Rate / 1000)));
                var units = phrase.phones.Select(p => HeliosUnit.FromPhone(p, start)).ToArray();
                string path = HeliosCache.PhrasePath(phrase.hash, units);
                phrase.AddCacheFile(path);
                var samples = HeliosCache.Read(path, count);
                if (samples == null) {
                    // 纯直通音素和已有 Helios 缓存都不依赖运行库，保持原样。
                    if (HeliosRuntime.Unavailable && units.Any(u => !u.Direct))
                    {
                        return await HeliosRuntime.RenderAcoustic(phrase, progress, trackNo, cancellation,
                            isPreRender, renderEvents).ConfigureAwait(false);
                    }
                    var controls = HeliosControls.SamplePhrase(phrase, HeliosEngine.FrameCount(count));
                    var engine = new HeliosEngine(count, controls, token);
                    try
                    {
                        samples = engine.Render(units, file => HeliosCache.Source(file, token), (mel, f0) =>
                        {
                            var vocoder = HifiVocoder.Instance;
                            new HifiSamplerConfig().Validate(vocoder.Config);
                            return vocoder.Synthesize(mel, f0);
                        });
                    }
                    catch (Exception error) when (Onnx.IsNativeLoadFailure(error))
                    {
                        return await HeliosRuntime.RenderAcoustic(phrase, progress, trackNo, cancellation,
                            isPreRender, renderEvents, error).ConfigureAwait(false);
                    }
                    token.ThrowIfCancellationRequested();
                    if (units.Any(u => !u.Direct)) HeliosRuntime.ReportCpuFallback();
                    HeliosCache.Write(path, samples, token);
                }
                token.ThrowIfCancellationRequested();
                result.samples = samples;
                Renderers.ApplyDynamics(phrase, result);
                progress.Complete(phrase.phones.Length, info);
            } catch (OperationCanceledException) when (token.IsCancellationRequested) {
                // Host discards unrendered results and schedules the edited phrase.
            }
            return result;
        });
    }
}
