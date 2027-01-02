using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using OpenUtau.Classic;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;

namespace OpenUtau.Core.Render {
    /// <summary>Binary contract used by external singer renderers.</summary>
    [AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
    public sealed class RendererAttribute(string name, USingerType singerType) : Attribute {
        public string Name { get; } = name;
        public USingerType SingerType { get; } = singerType;
    }

    public static class Renderers {
        public const string CLASSIC = "CLASSIC";
        public const string WORLDLINE_R = "WORLDLINE-R";
        public const string WORLDLINE_R2 = "WORLDLINE-R2";
        public const string WORLDLINE_R11 = "WORLDLINE-R1.1";
        public const string ENUNU = "ENUNU";
        public const string VOGEN = "VOGEN";
        public const string DIFFSINGER = "DIFFSINGER";
        public const string VOICEVOX = "VOICEVOX";

        static readonly string[] classicRenderers = [WORLDLINE_R, WORLDLINE_R11, CLASSIC];
        static readonly string[] enunuRenderers = new[] { ENUNU };
        static readonly string[] vogenRenderers = new[] { VOGEN };
        static readonly string[] diffSingerRenderers = new[] { DIFFSINGER };
        static readonly string[] voicevoxRenderers = new[] { VOICEVOX };
        static readonly string[] noRenderers = new string[0];

        public static string[] GetSupportedRenderers(USingerType singerType) {
            switch (singerType) {
                case USingerType.Classic:
                    return [.. classicRenderers, .. ToolsManager.Inst.NativeRendererIds];
                case USingerType.Enunu:
                    return enunuRenderers;
                case USingerType.Vogen:
                    return vogenRenderers;
                case USingerType.DiffSinger:
                    return diffSingerRenderers;
                case USingerType.Voicevox:
                    return voicevoxRenderers;
                default:
                    return SingerManager.Inst.PluginHost?.GetRendererIds(singerType) ?? noRenderers;
            }
        }

        public static List<string> getRendererOptions() {
            return GetSupportedRenderers(USingerType.Classic).ToList();
        }

        public static string GetDefaultRenderer(USingerType singerType) {
            var options = GetSupportedRenderers(singerType);
            return singerType == USingerType.Classic && options.Contains(Preferences.Default.DefaultRenderer)
                ? Preferences.Default.DefaultRenderer : options.FirstOrDefault() ?? string.Empty;
        }

        /// <summary>
        /// <see cref="IRenderer.ExpressionGraphSlot"/> of a renderer id; an unknown id is its own slot.
        /// </summary>
        public static string GetExpressionGraphSlot(string renderer) =>
            GetOrCreate(renderer)?.ExpressionGraphSlot ?? renderer;

        public static IRenderer CreateRenderer(string renderer) {
            if (NativeTool.IsSharedObject(renderer)) {
                return ToolsManager.Inst.GetNativeRenderer(renderer)!;
            } else if (renderer == CLASSIC) {
                return new ClassicRenderer();
            } else if (renderer == WORLDLINE_R2) {
                return new WorldlineRenderer(version: 20);
            } else if (renderer == WORLDLINE_R11) {
                // Before the prefix match below, which maps any WORLDLINE-* to R1.
                return new WorldlineRenderer(version: 11);
            } else if (renderer?.StartsWith(WORLDLINE_R.Substring(0, 9)) ?? false) {
                return new WorldlineRenderer(version: 10);
            } else if (renderer == ENUNU) {
                return new Enunu.EnunuRenderer();
            } else if (renderer == VOGEN) {
                return new Vogen.VogenRenderer();
            } else if (renderer == DIFFSINGER) {
                return new DiffSinger.DiffSingerRenderer();
            } else if (renderer == VOICEVOX) {
                return new Voicevox.VoicevoxRenderer();
            }
            return string.IsNullOrEmpty(renderer) ? null : SingerManager.Inst.PluginHost?.GetRenderer(renderer);
        }

        // One instance per renderer id. Renderers are stateless or globally
        // serialized (the static lockObj fields), so sharing an instance across
        // tracks is behaviourally identical to today while an undo/redo that
        // toggles the renderer no longer re-creates the pipeline object.
        static readonly ConcurrentDictionary<string, IRenderer> rendererCache =
            new ConcurrentDictionary<string, IRenderer>();

        public static IRenderer GetOrCreate(string renderer) {
            // Native tools can be installed or removed during a session, including after a cache miss.
            if (NativeTool.IsSharedObject(renderer)) return CreateRenderer(renderer);
            return rendererCache.GetOrAdd(renderer ?? string.Empty, CreateRenderer);
        }

        readonly static ConcurrentDictionary<string, object> cacheLockMap
            = new ConcurrentDictionary<string, object>();

        public static object GetCacheLock(string key) {
            return cacheLockMap.GetOrAdd(key, _ => new object());
        }

        public static void ApplyDynamics(RenderPhrase phrase, RenderResult result) {
            const int interval = 5;
            if (phrase.dynamics == null || result.samples is not { Length: > 0 } samples) {
                return;
            }
            int startTick = phrase.position - phrase.leading;
            double startMs = result.positionMs - result.leadingMs;
            int startSample = 0;
            for (int i = 0; i < phrase.dynamics.Length && startSample < samples.Length; ++i) {
                int endTick = startTick + interval;
                double endMs = phrase.timeAxis.TickPosToMsPos(endTick);
                int endSample = Math.Clamp((int)((endMs - startMs) / 1000 * 44100), 0, samples.Length);
                float a = phrase.dynamics[i];
                float b = (i + 1) == phrase.dynamics.Length ? phrase.dynamics[i] : phrase.dynamics[i + 1];
                if (endSample > startSample && (a != 1f || b != 1f)) {
                    ApplyGain(samples.AsSpan(startSample, endSample - startSample), a, b);
                }
                startTick = endTick;
                startSample = endSample;
            }
        }

        /// <summary>恒定增益省去插值。渐变仍先乘再除，与逐样本参考实现保持相同的舍入顺序。</summary>
        private static void ApplyGain(Span<float> samples, float start, float end) {
            int i = 0;
            if (Vector.IsHardwareAccelerated) {
                int last = samples.Length - Vector<float>.Count;
                var gain = new Vector<float>(start);
                if (start == end) {
                    for (; i <= last; i += Vector<float>.Count) {
                        (new Vector<float>(samples[i..]) * gain).CopyTo(samples[i..]);
                    }
                } else {
                    var delta = new Vector<float>(end - start);
                    var length = new Vector<float>(samples.Length);
                    for (; i <= last; i += Vector<float>.Count) {
                        var offsets = new Vector<float>(i) + Vector<float>.Indices;
                        var gains = gain + delta * offsets / length;
                        (new Vector<float>(samples[i..]) * gains).CopyTo(samples[i..]);
                    }
                }
            }
            for (; i < samples.Length; i++) {
                samples[i] *= start + (end - start) * i / samples.Length;
            }
        }

        public static IReadOnlyList<IResampler> GetSupportedResamplers(IWavtool? wavtool) {
            if (wavtool is SharpWavtool) {
                return ToolsManager.Inst.Resamplers;
            } else {
                return ToolsManager.Inst.Resamplers
                    .Where(r => !(r is WorldlineResampler))
                    .ToArray();
            }
        }

        public static IReadOnlyList<IWavtool> GetSupportedWavtools(IResampler? resampler) {
            return ToolsManager.Inst.Wavtools;
        }
    }
}
