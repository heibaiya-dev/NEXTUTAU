using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using NumSharp;
using OpenUtau.Core.Format;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using Serilog;

namespace OpenUtau.Core.Vogen {
    public class VogenRenderer : IRenderer {
        const int fs = 44100;
        const int fftSize = 2048;
        const float headMs = 500;
        const float tailMs = 500;
        const float frameMs = 10;
        const int headFrames = (int)(headMs / frameMs);
        const int tailFrames = (int)(tailMs / frameMs);

        // A duplicate waits for the producer of its wav, not for every other phrase.
        static readonly SemaphoreSlim[] phraseGates = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
        // Only CPU session use and eviction are serialized. WORLD can synthesize the
        // preceding phrase while ONNX runs, and a cache hit needs neither stage.
        static readonly SemaphoreSlim inferenceGate = new(1, 1);
        static readonly Dictionary<string, InferenceSession> pitchSessions = new();
        static readonly List<(byte[] Model, InferenceSession Session)> singerSessions = new(2);

        static readonly HashSet<string> supportedExp = new HashSet<string>(){
            Format.Ustx.DYN,
            Format.Ustx.PITD,
            Format.Ustx.GENC,
            Format.Ustx.BREC,
            Format.Ustx.SHFC,
            Format.Ustx.TENC,
            Format.Ustx.VOIC,
        };

        public USingerType SingerType => USingerType.Vogen;

        public bool SupportsRenderPitch => true;

        public bool SupportsExpression(UExpressionDescriptor descriptor) {
            return supportedExp.Contains(descriptor.abbr);
        }

        public RenderResult Layout(RenderPhrase phrase) {
            return new RenderResult() {
                leadingMs = headMs,
                positionMs = phrase.positionMs,
                estimatedLengthMs = headMs + phrase.durationMs + tailMs,
            };
        }

        public Task<RenderResult> Render(RenderPhrase phrase, Progress progress, int trackNo, CancellationTokenSource cancellation, bool isPreRender = false, RenderPhraseEvents? renderEvents = null) {
            return Task.Run(async () => {
                var token = cancellation.Token;
                var hash = phrase.DryHash;
                var gate = phraseGates[(int)(hash % (uint)phraseGates.Length)];
                var result = Layout(phrase);
                string progressInfo = $"Track {trackNo + 1}: {this} \"{string.Join(" ", phrase.phones.Select(p => p.phoneme))}\"";
                await gate.WaitAsync(token).ConfigureAwait(false);
                try {
                    token.ThrowIfCancellationRequested();
                    var wavPath = Path.Join(PathManager.Inst.CachePath, $"vog-f32-{hash:x16}.wav");
                    phrase.AddCacheFile(wavPath);
                    progress.Complete(0, progressInfo);
                    if (File.Exists(wavPath)) {
                        try {
                            result.samples = Wave.ReadMonoWav(wavPath);
                        } catch (Exception e) {
                            Log.Error(e, "Failed to read cached Vogen audio.");
                        }
                    }
                    if (result.samples == null) {
                        string language = phrase.phones.Any(p => p.phoneme.StartsWith("yue:", StringComparison.Ordinal))
                            ? "yue" : "man";
                        string model = await ModelAssets.EnsureAsync($"Vogen/Data/f0.{language}.onnx", null, token).ConfigureAwait(false);
                        (double[] F0, float[] Predicted, double[] Mgc, double[] Bap) features;
                        await inferenceGate.WaitAsync(token).ConfigureAwait(false);
                        try {
                            features = Infer(phrase, model, token);
                        } finally {
                            inferenceGate.Release();
                        }
                        token.ThrowIfCancellationRequested();
                        var f0Path = PitchPath(hash);
                        lock (Renderers.GetCacheLock(f0Path)) {
                            np.Save(features.Predicted, f0Path);
                        }
                        result.samples = Synthesize(phrase, features.F0, features.Mgc, features.Bap, token);
                        token.ThrowIfCancellationRequested();
                        Wave.WriteMonoFloatWav(wavPath, result.samples);
                    }
                } finally {
                    gate.Release();
                }
                Renderers.ApplyDynamics(phrase, result);
                progress.Complete(phrase.phones.Length, progressInfo);
                return result;
            });
        }

        // Called only under inferenceGate. Each installed language model is pinned
        // by ModelAssets; reloading a singer gives its model a new byte[] identity.
        static InferenceSession SingerSession(byte[] model) {
            for (int i = 0; i < singerSessions.Count; i++) {
                var entry = singerSessions[i];
                if (ReferenceEquals(entry.Model, model)) {
                    if (i != 0) {
                        singerSessions.RemoveAt(i);
                        singerSessions.Insert(0, entry);
                    }
                    return entry.Session;
                }
            }
            if (singerSessions.Count == 2) {
                singerSessions[^1].Session.Dispose();
                singerSessions.RemoveAt(singerSessions.Count - 1);
            }
            var session = Onnx.getInferenceSession(model, OnnxRunnerChoice.CPU);
            singerSessions.Insert(0, (model, session));
            return session;
        }

        static (double[] F0, float[] Predicted, double[] Mgc, double[] Bap) Infer(RenderPhrase phrase, string f0Model, CancellationToken token) {
            token.ThrowIfCancellationRequested();
            int noteCount = phrase.notes.Length + 2;
            var notePitches = new float[noteCount];
            var noteDurs = new long[noteCount];
            var noteToCharIndex = new long[noteCount];
            noteDurs[0] = headFrames;
            noteDurs[^1] = tailFrames;
            for (int i = 1; i < noteCount - 1; i++) {
                notePitches[i] = phrase.notes[i - 1].tone;
                noteDurs[i] = (long)Math.Round(phrase.notes[i - 1].durationMs / frameMs);
                noteToCharIndex[i] = i;
            }
            noteToCharIndex[^1] = noteCount - 1;
            int phoneCount = phrase.phones.Length + 2;
            var phonemes = new string[phoneCount];
            var phDurs = new long[phoneCount];
            phonemes[0] = phonemes[^1] = "";
            phDurs[0] = headFrames;
            phDurs[^1] = tailFrames;
            for (int i = 1; i < phoneCount - 1; i++) {
                phonemes[i] = phrase.phones[i - 1].phoneme;
                phDurs[i] = (long)Math.Round(phrase.phones[i - 1].durationMs / frameMs);
            }
            int frames = checked((int)phDurs.Sum());
            noteDurs[0] += frames - noteDurs.Sum();
            var f0 = SampleCurve(phrase, phrase.pitches, 0, frames, x => MusicMath.ToneToFreq(x * 0.01));
            var shifted = new float[frames];
            if (phrase.toneShift == null) {
                for (int i = 0; i < frames; i++) shifted[i] = (float)f0[i];
            } else {
                var ticks = CurveTicks(phrase, frames);
                for (int i = 0; i < ticks.Length; i++) {
                    int index = CurveIndex(phrase, ticks[i]);
                    if (index < phrase.pitches.Length) {
                        shifted[i + headFrames] = (float)MusicMath.ToneToFreq((phrase.pitches[index] + phrase.toneShift[index]) * 0.01);
                    }
                }
            }
            var inputs = new List<NamedOnnxValue>(5) {
                NamedOnnxValue.CreateFromTensor("notePitches", new DenseTensor<float>(notePitches, new int[] { noteCount })),
                NamedOnnxValue.CreateFromTensor("noteDurs", new DenseTensor<long>(noteDurs, new int[] { noteCount })),
                NamedOnnxValue.CreateFromTensor("noteToCharIndex", new DenseTensor<long>(noteToCharIndex, new int[] { noteCount })),
                NamedOnnxValue.CreateFromTensor("phs", new DenseTensor<string>(phonemes, new int[] { phoneCount })),
                NamedOnnxValue.CreateFromTensor("phDurs", new DenseTensor<long>(phDurs, new int[] { phoneCount })),
            };
            if (!pitchSessions.TryGetValue(f0Model, out var pitchSession)) {
                pitchSession = Onnx.getInferenceSession(f0Model, OnnxRunnerChoice.CPU);
                pitchSessions.Add(f0Model, pitchSession);
            }
            float[] predicted;
            using (var outputs = pitchSession.Run(inputs)) {
                predicted = Values(outputs.First().AsTensor<float>())[..frames].ToArray();
                for (int i = 0; i < frames; ++i) {
                    if (predicted[i] < float.Epsilon) f0[i] = 0;
                }
            }
            token.ThrowIfCancellationRequested();
            inputs.Clear();
            inputs.Add(NamedOnnxValue.CreateFromTensor("phs", new DenseTensor<string>(phonemes, new int[] { 1, phoneCount })));
            inputs.Add(NamedOnnxValue.CreateFromTensor("phDurs", new DenseTensor<long>(phDurs, new int[] { 1, phoneCount })));
            inputs.Add(NamedOnnxValue.CreateFromTensor("f0", new DenseTensor<float>(shifted, new int[] { 1, frames })));
            inputs.Add(NamedOnnxValue.CreateFromTensor("breAmp", new DenseTensor<float>(new float[frames], new int[] { 1, frames })));
            var session = SingerSession(((VogenSinger)phrase.singer).model);
            token.ThrowIfCancellationRequested();
            using (var outputs = session.Run(inputs)) {
                return (f0, predicted, ToDoubles(outputs.First().AsTensor<float>()), ToDoubles(outputs.Last().AsTensor<float>()));
            }
        }

        // Read native buffers only while their ONNX output collection is alive.
        static ReadOnlySpan<float> Values(Tensor<float> tensor) => tensor is DenseTensor<float> dense && !dense.IsReversedStride
            ? dense.Buffer.Span[..checked((int)tensor.Length)] : tensor.ToArray();

        static double[] ToDoubles(Tensor<float> tensor) {
            var values = Values(tensor);
            var result = new double[values.Length];
            for (int i = 0; i < values.Length; ++i) result[i] = values[i];
            return result;
        }

        static float[] Synthesize(RenderPhrase phrase, double[] f0, double[] mgc, double[] bap, CancellationToken token) {
            int frames = f0.Length;
            // WORLD consumes five aperiodicity bands per 44.1 kHz frame. The native
            // entry point receives pointers, not the lengths of these model outputs.
            if (frames == 0 || mgc.Length < frames || mgc.Length % frames != 0 || bap.Length / frames < 5) {
                throw new InvalidDataException("Vogen acoustic features do not match the pitch frame count.");
            }
            var gender = SampleCurve(phrase, phrase.gender, 0.5, frames, x => 0.5 + 0.005 * x);
            var tension = SampleCurve(phrase, phrase.tension, 0.5, frames, x => 0.5 + 0.005 * x);
            var breathiness = SampleCurve(phrase, phrase.breathiness, 0.5, frames, x => 0.5 + 0.005 * x);
            var voicing = SampleCurve(phrase, phrase.voicing, 1.0, frames, x => 0.01 * x);
            token.ThrowIfCancellationRequested();
            // WORLD decodes MGC and BAP internally with the same routines. Avoid
            // materializing and copying two frames x 1025 double matrices in .NET.
            var samples = Worldline.WorldSynthesis(
                f0, mgc, true, mgc.Length / frames, bap, true, fftSize,
                frameMs, fs, gender, tension, breathiness, voicing, token);
            var result = new float[samples.Length];
            for (int i = 0; i < samples.Length; ++i) result[i] = (float)samples[i];
            return result;
        }

        static ReadOnlySpan<int> CurveTicks(RenderPhrase phrase, int frames) =>
            phrase.FrameTicks(phrase.positionMs - phrase.leadingMs, frameMs, frames - headFrames - tailFrames);

        static int CurveIndex(RenderPhrase phrase, int tick) => Math.Max(0, (tick - (phrase.position - phrase.leading)) / 5);

        static double[] SampleCurve(RenderPhrase phrase, float[] curve, double defaultValue, int length, Func<double, double> convert) {
            var result = new double[length];
            if (curve == null) {
                Array.Fill(result, defaultValue);
                return result;
            }
            var ticks = CurveTicks(phrase, length);
            for (int i = 0; i < ticks.Length; i++) {
                int index = CurveIndex(phrase, ticks[i]);
                if (index < curve.Length) {
                    result[i + headFrames] = convert(curve[index]);
                }
            }
            Array.Fill(result, defaultValue, 0, headFrames);
            Array.Fill(result, defaultValue, length - tailFrames, tailFrames);
            return result;
        }

        static string PitchPath(ulong hash) => Path.Join(PathManager.Inst.CachePath, $"vog-f32-{hash:x16}-f0.npy");

        public RenderPitchResult LoadRenderedPitch(RenderPhrase phrase) {
            var f0Path = PitchPath(phrase.DryHash);
            float[] tones;
            lock (Renderers.GetCacheLock(f0Path)) {
                if (!File.Exists(f0Path)) {
                    return null;
                }
                tones = np.Load<float[]>(f0Path);
            }
            var result = new RenderPitchResult { tones = tones, ticks = new float[tones.Length] };
            var layout = Layout(phrase);
            var t = layout.positionMs - layout.leadingMs;
            for (int i = 0; i < tones.Length; i++) {
                tones[i] = (float)MusicMath.FreqToTone(tones[i]);
                t += frameMs;
                result.ticks[i] = phrase.timeAxis.MsPosToTickPos(t) - phrase.position;
            }
            return result;
        }

        public UExpressionDescriptor[] GetSuggestedExpressions(USinger singer, URenderSettings renderSettings) {
            return new UExpressionDescriptor[] { };
        }

        public override string ToString() => Renderers.VOGEN;
    }
}
