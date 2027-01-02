using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenUtau.Core.Format;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core.DiffSinger {
    public class DiffSingerRenderer : IRenderer {
        const string VELC = DiffSingerUtils.VELC;
        const string ENE = DiffSingerUtils.ENE;
        const string PEXP = DiffSingerUtils.PEXP;
        const string VoiceColorHeader = DiffSingerUtils.VoiceColorHeader;

        static readonly HashSet<string> supportedExp = new HashSet<string>(){
            Format.Ustx.DYN,
            Format.Ustx.PITD,
            Format.Ustx.GENC,
            Format.Ustx.CLR,
            Format.Ustx.BREC,
            Format.Ustx.VOIC,
            Format.Ustx.TENC,
            Format.Ustx.OPEC,
            VELC,
            ENE,
            PEXP,
            Format.Ustx.SHFC,
            DiffSingerUtils.VPIT,
            DiffSingerUtils.AF0Z,
        };

        private static readonly Dictionary<string, Func<float, float, float>> varianceDeltaFunctions =
            DiffSingerUtils.VarianceDeltaFunctions;

        // 同一份声学输入只允许一个写入者。用固定数量的锁，避免每次编辑都永久保留一个缓存键。
        static readonly SemaphoreSlim[] renderLocks = Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
        internal static int ModelConcurrency => Environment.ProcessorCount >= 16 ? 3 : 2;
        static readonly SemaphoreSlim modelSlots = new(ModelConcurrency, ModelConcurrency);

        public USingerType SingerType => USingerType.DiffSinger;

        public bool SupportsRenderPitch => true;

        public bool SupportsRealCurve => true;

        public bool SupportsPhonemeEnvelope => false;

        public bool IsVoiceColorCurve(string abbr, out int subBankId) {
            subBankId = 0;
            if (abbr.StartsWith(VoiceColorHeader) && int.TryParse(abbr.Substring(2), out subBankId)) {;
                subBankId -= 1;
                return true;
            } else {
                return false;
            }
        }

        public bool SupportsExpression(UExpressionDescriptor descriptor) {
            return supportedExp.Contains(descriptor.abbr) ||
                (descriptor.abbr.StartsWith(VoiceColorHeader) && int.TryParse(descriptor.abbr.Substring(2), out int _));
        }

        //Calculate the Timing layout of the RenderPhrase, 
        //including the position of the phrase, 
        //the length of the head consonant, and the estimated total length
        public RenderResult Layout(RenderPhrase phrase) {
            var singer = phrase.singer as DiffSingerSinger;
            if (singer == null) {
                throw new InvalidDataException("Singer is not DiffSingerSinger.");
            }
            float headMs = DiffSingerUtils.GetHeadMs(phrase);
            float tailMs = DiffSingerUtils.GetTailMs(phrase);
            return new RenderResult() {
                leadingMs = headMs,
                positionMs = phrase.positionMs,
                estimatedLengthMs = headMs + phrase.durationMs + tailMs,
            };
        }

        public (double HeadMs, double TailMs) PhrasePadding(USinger singer, IEnumerable<UPhoneme> phonemes) {
            var dsSinger = singer as DiffSingerSinger;
            if (dsSinger == null) {
                return (0, 0);
            }
            double frameMs = dsSinger.dsConfig.frameMs();
            return (DiffSingerUtils.GetHeadMs(frameMs), DiffSingerUtils.GetTailMs(frameMs));
        }

        /// <summary>
        /// Merging is opt-in (prefs / DiffSinger dock): it changes how the model
        /// sees a passage, so it stays off unless the user enables it.
        /// </summary>
        public bool ShouldMergePhrases(UProject project, UTrack track, UPhoneme prev, UPhoneme next) {
            return Preferences.Default.DiffSingerMergeOverlappingPhrases
                && IRenderer.GapOverlapsPadding(this, track, prev, next);
        }

        public Task<RenderResult> Render(RenderPhrase phrase, Progress progress, int trackNo, CancellationTokenSource cancellation, bool isPreRender, RenderPhraseEvents? renderEvents = null) {
            return Task.Run(async () => {
                if (cancellation.IsCancellationRequested) return new RenderResult();
                var result = Layout(phrase);
                var singer = (DiffSingerSinger)phrase.singer;
                var cache = new DiffSingerWaveCache(phrase, singer);
                phrase.AddCacheFile(cache.WavPath);
                string progressInfo = $"Track {trackNo + 1}: {this} depth={cache.Depth:f2} steps={cache.Steps} \"{string.Join(" ", phrase.phones.Select(p => p.phoneme))}\"";
                int progressDone = 0;
                var token = cancellation.Token;
                var gate = renderLocks[phrase.AcousticInputHash % (ulong)renderLocks.Length];
                try {
                    await gate.WaitAsync(token).ConfigureAwait(false);
                    try {
                        token.ThrowIfCancellationRequested();
                        result.samples = cache.Read(phrase);
                        if (result.samples != null) {
                            if (renderEvents != null && cache.ReadCurves() is { } curves) {
                                renderEvents.ReportRealCurves(BuildRenderedRealCurves(phrase, curves));
                            }
                        } else {
                            VarianceResult? variance = null;
                            await modelSlots.WaitAsync(token).ConfigureAwait(false);
                            try {
                                singer.BeginRender(token);
                                try {
                                    // 首句并行建图留下的 CPU 专用预测器可提前处理下一句，绝不在设备锁外运行 GPU。
                                    if (Volatile.Read(ref singer.variancePredictor) is { CpuOnly: true } predictor) {
                                        variance = predictor.Process(phrase, token, cache.VarianceSteps);
                                    }
                                    using var device = Onnx.EnterDmlScope(token);
                                    token.ThrowIfCancellationRequested();
                                    result.samples = InvokeDiffsinger(phrase, cache, cancellation, progress, progressInfo,
                                        trackNo, out progressDone, renderEvents, out var waveformSamples, ref variance);
                                    result.waveformSamples = waveformSamples;
                                } finally {
                                    singer.EndRender();
                                }
                            } finally {
                                modelSlots.Release();
                            }
                            token.ThrowIfCancellationRequested();
                            if (result.samples != null) cache.Write(result.samples, variance);
                        }
                    } finally {
                        gate.Release();
                    }
                } catch (OperationCanceledException) when (token.IsCancellationRequested) {
                    return new RenderResult();
                }
                Renderers.ApplyDynamics(phrase, result);
                if (result.waveformSamples != null && !ReferenceEquals(result.waveformSamples, result.samples)) {
                    Renderers.ApplyDynamics(phrase, new RenderResult {
                        samples = result.waveformSamples,
                        leadingMs = result.leadingMs,
                        positionMs = result.positionMs,
                        estimatedLengthMs = result.estimatedLengthMs,
                    });
                }
                int phones = phrase.phones.Length;
                if (progressDone < phones) progress.Complete(phones - progressDone, progressInfo);
                return result;
            });
        }
        /*result format: 
        result.samples: Rendered audio, float[]
        leadingMs、positionMs、estimatedLengthMs: timeaxis layout in Ms, double
         */

        float[] InvokeDiffsinger(RenderPhrase phrase, DiffSingerWaveCache cache, CancellationTokenSource cancellation,
                Progress progress, string progressInfo, int trackNo, out int progressDone, RenderPhraseEvents? renderEvents,
                out float[]? waveformSamples, ref VarianceResult? prediction) {
            double depth = cache.Depth;
            int steps = cache.Steps;
            waveformSamples = null;
            progressDone = 0;
            int done = 0;
            int phones = phrase.phones.Length;
            int stepVariance = phones / 3;
            int stepAcoustic = (phones - stepVariance) / 2;
            int stepVocoder = phones - stepVariance - stepAcoustic;
            void Advance(int n) {
                if (n <= 0) {
                    return;
                }
                progress.Complete(n, progressInfo);
                done += n;
            }

            var singer = phrase.singer as DiffSingerSinger;
            //Check if dsconfig.yaml is correct
            if(String.IsNullOrEmpty(singer.dsConfig.vocoder) ||
                String.IsNullOrEmpty(singer.dsConfig.acoustic) ||
                String.IsNullOrEmpty(singer.dsConfig.phonemes)){
                if(singer.Errors.Count > 0) {
                    throw new Exception(singer.Errors[0]);
                }
                throw new Exception("Invalid dsconfig.yaml. Please ensure that dsconfig.yaml contains keys \"vocoder\", \"acoustic\" and \"phonemes\".");
            }

            if (!singer.IsVocoderLoaded) {
                ReportDiffSingerStage(progress, trackNo, "progress.diffsinger.loading.vocoder");
            }
            prediction ??= DiffSingerStartup.Prepare(singer, phrase, cancellation.Token, cache.VarianceSteps);
            var vocoder = singer.getVocoder();
            //mel specification validity checks
            //num_mel_bins must be a sane vocoder value. This is a hard-coded
            //upper bound (see DsVocoderConfig.MaxMelBins): voicebank authors
            //cannot override it. Not checking this lets a malformed vocoder
            //smuggle in a non-vocoder onnx model that requires an unusually
            //large mel tensor for inputs.
            if (vocoder.num_mel_bins < 1 || vocoder.num_mel_bins > DsVocoderConfig.MaxMelBins) {
                throw new Exception(
                    $"Vocoder num_mel_bins must be between 1 and {DsVocoderConfig.MaxMelBins}, but got {vocoder.num_mel_bins}");
            }
            if (singer.dsConfig.num_mel_bins < 1 || singer.dsConfig.num_mel_bins > DsVocoderConfig.MaxMelBins) {
                throw new Exception(
                    $"Acoustic model num_mel_bins must be between 1 and {DsVocoderConfig.MaxMelBins}, but got {singer.dsConfig.num_mel_bins}");
            }
            //mel base must be 10 or e
            if (vocoder.mel_base != "10" && vocoder.mel_base != "e") {
                throw new Exception(
                    $"Mel base must be \"10\" or \"e\", but got \"{vocoder.mel_base}\" from vocoder");
            }
            if (singer.dsConfig.mel_base != "10" && singer.dsConfig.mel_base != "e") {
                throw new Exception(
                    $"Mel base must be \"10\" or \"e\", but got \"{singer.dsConfig.mel_base}\" from acoustic model");
            }
            //mel scale must be slaney or htk
            if (vocoder.mel_scale != "slaney" && vocoder.mel_scale != "htk") {
                throw new Exception(
                    $"Mel scale must be \"slaney\" or \"htk\", but got \"{vocoder.mel_scale}\" from vocoder");
            }
            if (singer.dsConfig.mel_scale != "slaney" && singer.dsConfig.mel_scale != "htk") {
                throw new Exception(
                    $"Mel scale must be \"slaney\" or \"htk\", but got \"{singer.dsConfig.mel_scale}\" from acoustic model");
            }
            //mel specification matching checks
            if(vocoder.sample_rate != singer.dsConfig.sample_rate) {
                throw new Exception(
                    $"Vocoder and acoustic model has mismatching sample rate ({vocoder.sample_rate} != {singer.dsConfig.sample_rate})");
            }
            if(vocoder.hop_size != singer.dsConfig.hop_size){
                throw new Exception(
                    $"Vocoder and acoustic model has mismatching hop size ({vocoder.hop_size} != {singer.dsConfig.hop_size})");
            }
            if(vocoder.win_size != singer.dsConfig.win_size){
                throw new Exception(
                    $"Vocoder and acoustic model has mismatching win size ({vocoder.win_size} != {singer.dsConfig.win_size})");
            }
            if(vocoder.fft_size != singer.dsConfig.fft_size){
                throw new Exception(
                    $"Vocoder and acoustic model has mismatching FFT size ({vocoder.fft_size} != {singer.dsConfig.fft_size})");
            }
            if (vocoder.num_mel_bins != singer.dsConfig.num_mel_bins) {
                throw new Exception(
                    $"Vocoder and acoustic model has mismatching mel bins ({vocoder.num_mel_bins} != {singer.dsConfig.num_mel_bins})");
            }
            if (Math.Abs(vocoder.mel_fmin - singer.dsConfig.mel_fmin) > 1e-5) {
                throw new Exception(
                    $"Vocoder and acoustic model has mismatching fmin ({vocoder.mel_fmin} != {singer.dsConfig.mel_fmin})");
            }
            if (Math.Abs(vocoder.mel_fmax - singer.dsConfig.mel_fmax) > 1e-5) {
                throw new Exception(
                    $"Vocoder and acoustic model has mismatching fmax ({vocoder.mel_fmax} != {singer.dsConfig.mel_fmax})");
            }
            // mismatching mel base can be transformed
            // if (vocoder.mel_base != singer.dsConfig.mel_base) {
            //     throw new Exception(
            //         $"Vocoder and acoustic model has mismatching mel base ({vocoder.mel_base} != {singer.dsConfig.mel_base})");
            // }
            if (vocoder.mel_scale != singer.dsConfig.mel_scale) {
                throw new Exception(
                    $"Vocoder and acoustic model has mismatching mel scale ({vocoder.mel_scale} != {singer.dsConfig.mel_scale})");
            }

            if (!singer.IsAcousticSessionLoaded) {
                ReportDiffSingerStage(progress, trackNo, "progress.diffsinger.loading.acoustic");
            }
            var acousticModel = singer.getAcousticSession();
            var frameMs = vocoder.frameMs();
            int headFrames = DiffSingerUtils.headFrames;
            int tailFrames = DiffSingerUtils.tailFrames;
            //acoustic
            //mel = session.run(['mel'], {'tokens': tokens, 'durations': durations, 'f0': f0, 'speedup': speedup})[0]
            //tokens: phoneme index in the phoneme set
            //durations: phoneme duration in frames
            //f0: pitch curve in Hz by frame
            //speedup: Diffusion render speedup, int
            var segments = DiffSingerUtils.PaddedSegments(phrase, frameMs, headFrames, tailFrames);
            var tokensArr = segments.Select(s => (long)singer.PhonemeTokenize(s.Phoneme)).ToArray();
            var durations = DiffSingerUtils.DurationsMsToFrames(segments.Select(s => s.DurationMs), frameMs);
            int totalFrames = durations.Sum();
            long[]? tokensB = null;
            float[]? frameBlendWeights = null;
            if (acousticModel.InputNames.Contains("tokens_b") || acousticModel.InputNames.Contains("blend")) {
                int? TryBlendToken(string p) => singer.TryPhonemeTokenize(p, out int tok) ? tok : null;
                var indexes = segments.Select(s => s.PhoneIndex).ToArray();
                tokensB = DiffSingerPhonemeBlend.BuildTokensB(tokensArr, phrase.phones, indexes, TryBlendToken);
                var weights = DiffSingerPhonemeBlend.BuildTokenBlendWeights(tokensArr, phrase.phones, indexes, TryBlendToken);
                frameBlendWeights = DiffSingerPhonemeBlend.ExpandToFrames(weights, durations);
            }
            float[] SamplePitch(float[] curve) => DiffSingerUtils.SampleCurveAs<float>(phrase, curve, 0,
                frameMs, totalFrames, headFrames, tailFrames, static x => (float)MusicMath.ToneToFreq(x * 0.01));
            void Shift(float[] values, float[] cents) {
                if (!cents.AsSpan().ContainsAnyExcept(0f)) return;
                var shift = DiffSingerUtils.SampleCurve(phrase, cents, 0, frameMs, totalFrames,
                    headFrames, tailFrames, static x => x);
                for (int i = 0; i < values.Length; i++) {
                    if (shift[i] != 0) values[i] *= (float)Math.Pow(2, shift[i] / 1200);
                }
            }
            // 默认音高只插值、换算一次。清辅音与 AF0Z 补丁只写声学副本。
            var vocoderF0 = SamplePitch(phrase.pitches);
            var acousticF0 = cache.FlatPitch ? SamplePitch(phrase.pitchesBeforeBend) : (float[])vocoderF0.Clone();
            DiffSingerUnvoicedConsonantPatch.ApplyAcousticF0(phrase, durations, frameMs, acousticF0);
            if (cache.ZeroF0 && phrase.acousticF0Zero.AsSpan().ContainsAnyExcept(0f)) {
                DiffSingerUtils.ApplyAcousticF0ZeroAmount(acousticF0, DiffSingerUtils.SampleCurve(phrase,
                    phrase.acousticF0Zero, 0, frameMs, totalFrames, headFrames, tailFrames, static x => x));
            }
            if (vocoder.pitch_controllable) Shift(acousticF0, phrase.toneShift);
            Shift(vocoderF0, phrase.vocoderPitch);

            var acousticInputs = new List<NamedOnnxValue>(acousticModel.InputNames.Count) {
                NamedOnnxValue.CreateFromTensor("tokens", new DenseTensor<long>(tokensArr, [1, tokensArr.Length])),
                NamedOnnxValue.CreateFromTensor("durations", new DenseTensor<long>(
                    Array.ConvertAll(durations, static x => (long)x), [1, durations.Length])),
                NamedOnnxValue.CreateFromTensor("f0", new DenseTensor<float>(acousticF0, [1, totalFrames])),
            };

            // sampling acceleration related
            if (singer.dsConfig.useContinuousAcceleration) {
                if (singer.dsConfig.useVariableDepth) {
                    acousticInputs.Add(NamedOnnxValue.CreateFromTensor("depth",
                        new DenseTensor<float>(new float[] {(float)depth}, new int[] { 1 }, false)));
                }
                acousticInputs.Add(NamedOnnxValue.CreateFromTensor("steps",
                    new DenseTensor<long>(new long[] { steps }, new int[] { 1 }, false)));
            } else {
                long speedup;
                if (singer.dsConfig.useVariableDepth) {
                    long int64Depth = (long)Math.Round(depth * DiffSingerUtils.LegacyTimesteps);
                    speedup = Math.Max(1, int64Depth / steps);
                    int64Depth = int64Depth / speedup * speedup;  // make sure depth can be divided by speedup
                    acousticInputs.Add(NamedOnnxValue.CreateFromTensor("depth",
                        new DenseTensor<long>(new long[] { int64Depth }, new int[] { 1 }, false)));
                } else {
                    speedup = DiffSingerUtils.LegacySpeedup(steps);
                }
                acousticInputs.Add(NamedOnnxValue.CreateFromTensor("speedup",
                    new DenseTensor<long>(new long[] { speedup }, new int[] { 1 }, false)));
            }
            //Language id
            if(singer.dsConfig.use_lang_id){
                var langIdByPhone = segments.Select(s => s.PhoneIndex < 0 ? 0L : (long)singer.languageIds
                    .GetValueOrDefault(DiffSingerUtils.PhonemeLanguage(s.Phoneme), 0)).ToArray();
                var langIdTensor = new DenseTensor<long>(langIdByPhone, [1, langIdByPhone.Length]);
                acousticInputs.Add(NamedOnnxValue.CreateFromTensor("languages", langIdTensor));
            }
            //speaker
            if(singer.dsConfig.speakers != null) {
                var speakerEmbedManager = singer.getSpeakerEmbedManager();
                var spkEmbedTensor = speakerEmbedManager.PhraseSpeakerEmbedByFrame(phrase, durations, frameMs, totalFrames, headFrames, tailFrames);
                acousticInputs.Add(NamedOnnxValue.CreateFromTensor("spk_embed", spkEmbedTensor));
            }
            //gender
            //Definition of GENC: 100 = 12 semitones of formant shift, positive GENC means shift down
            if (singer.dsConfig.useKeyShiftEmbed) {
                var range = singer.dsConfig.augmentationArgs.randomPitchShifting.range;
                var positiveScale = (range[1]==0) ? 0 : (12/range[1]/100);
                var negativeScale = (range[0]==0) ? 0 : (-12/range[0]/100);
                float[] gender = DiffSingerUtils.SampleCurve(phrase, phrase.gender,
                    0, frameMs, totalFrames, headFrames, tailFrames,
                    x=> (x<0)?(-x * positiveScale):(-x * negativeScale))
                    .Select(f => (float)f).ToArray();
                var genderTensor = new DenseTensor<float>(gender, new int[] { gender.Length })
                    .Reshape(new int[] { 1, gender.Length });
                acousticInputs.Add(NamedOnnxValue.CreateFromTensor("gender", genderTensor));
            }

            //velocity
            //Definition of VELC: logarithmic scale, Default value 100 = original speed,
            //each 100 increase means speed x2
            if (singer.dsConfig.useSpeedEmbed) {
                var velocityCurve = phrase.curves.FirstOrDefault(curve => curve.Item1 == VELC);
                float[] velocity;
                if (velocityCurve != null) {
                    velocity = DiffSingerUtils.SampleCurve(phrase, velocityCurve.Item2,
                        1, frameMs, totalFrames, headFrames, tailFrames,
                        x => Math.Pow(2, (x - 100) / 100))
                        .Select(f => (float)f).ToArray();
                } else {
                    velocity = Enumerable.Repeat(1f, totalFrames).ToArray();
                }
                var velocityTensor = new DenseTensor<float>(velocity, new int[] { velocity.Length })
                    .Reshape(new int[] { 1, velocity.Length });
                acousticInputs.Add(NamedOnnxValue.CreateFromTensor("velocity", velocityTensor));
            }

            //Variance: Energy, Breathiness, Voicing and Tension
            if(
                singer.dsConfig.useBreathinessEmbed
                || singer.dsConfig.useEnergyEmbed
                || singer.dsConfig.useVoicingEmbed
                || singer.dsConfig.useTensionEmbed
                || singer.dsConfig.useMouthOpeningEmbed) {
                if(!singer.HasVariancePredictor){
                    throw new Exception(
                        "This singer has no variance predictor but its acoustic model requires one.");
                }
                if (!singer.IsVariancePredictorLoaded) {
                    ReportDiffSingerStage(progress, trackNo, "progress.diffsinger.loading.variance");
                }
                VarianceResult varianceResult;
                lock(singer.SessionLock){
                    if(cancellation.IsCancellationRequested) {
                        progressDone = done;
                        return null;
                    }
                    varianceResult = prediction ?? singer.getVariancePredictor()!.Process(phrase, cancellation.Token, cache.VarianceSteps);
                    prediction = varianceResult;
                }
                Advance(stepVariance);
                renderEvents?.ReportRealCurves(BuildRenderedRealCurves(phrase, varianceResult));
                // 预测曲线可能直接引用重录历史。只在本句独占的用户曲线数组上叠加并构造张量。
                void AddVariance(string name, string abbr, float[]? predicted, float[]? curve) {
                    if (predicted is not { Length: > 0 }) {
                        throw new KeyNotFoundException(
                            $"The parameter \"{name}\" required by acoustic model is not found in variance predictions.");
                    }
                    var baseline = DiffSingerUtils.ResamplePaddedCurve(predicted, totalFrames,
                        varianceResult.headFrames, varianceResult.tailFrames, headFrames, tailFrames,
                        varianceResult.frameMs, frameMs);
                    var values = DiffSingerUtils.SampleCurveAs<float>(phrase, curve ?? Array.Empty<float>(), abbr == Format.Ustx.OPEC ? 50 : 0,
                        frameMs, totalFrames, headFrames, tailFrames, static x => (float)x);
                    if (abbr == Format.Ustx.TENC || abbr == Format.Ustx.OPEC) {
                        values = PhonemeVarianceRemap.ApplyIfEnabled(phrase, values, abbr, frameMs, headFrames, tailFrames);
                    }
                    for (int i = 0; i < totalFrames; ++i) {
                        values[i] = DiffSingerUtils.ApplyVarianceDelta(abbr, baseline[i], values[i]);
                    }
                    if (abbr == Format.Ustx.OPEC) {
                        PhonemeVarianceRemap.AttenuateCombinedMouthOpening(phrase, values, frameMs, headFrames, tailFrames);
                    }
                    acousticInputs.Add(NamedOnnxValue.CreateFromTensor(name, new DenseTensor<float>(values, [1, totalFrames])));
                }
                if (singer.dsConfig.useEnergyEmbed) {
                    AddVariance("energy", ENE, varianceResult.energy, phrase.curves.FirstOrDefault(c => c.Item1 == ENE)?.Item2);
                }
                if (singer.dsConfig.useBreathinessEmbed) {
                    AddVariance("breathiness", Format.Ustx.BREC, varianceResult.breathiness, phrase.breathiness);
                }
                if (singer.dsConfig.useVoicingEmbed) {
                    AddVariance("voicing", Format.Ustx.VOIC, varianceResult.voicing, phrase.voicing);
                }
                if (singer.dsConfig.useTensionEmbed) {
                    AddVariance("tension", Format.Ustx.TENC, varianceResult.tension, phrase.tension);
                }
                if (singer.dsConfig.useMouthOpeningEmbed) {
                    AddVariance("mouth_opening", Format.Ustx.OPEC, varianceResult.mouthOpening, phrase.mouthOpening);
                }
            } else {
                Advance(stepVariance);
            }
            ulong? acousticRetakeKey = null;
            AcousticRetakeState? previousAcoustic = null;
            bool[]? acousticRetakeMask = null;
            Tensor<float>? gtMel = null;
            Tensor<float>? mel = null;
            bool skipVocoderReuseSamples = false;
            Dictionary<string, float[]>? acousticConditions = null;
            int hopSize = vocoder.hop_size;
            int sampleRate = vocoder.sample_rate;
            bool supportsAcousticRetake = DiffSingerAcousticRetake.Supports(acousticModel, singer.dsConfig);
            bool useAcousticLocalRetake =
                Preferences.Default.DiffSingerTensorCache &&
                Preferences.Default.DiffSingerAcousticLocalRetake &&
                supportsAcousticRetake;
            uint noiseSeed = unchecked((uint)phrase.AcousticInputHash) | 1u;
            bool forceAcousticRetake = false;
            if (supportsAcousticRetake &&
                DiffSingerAcousticRetake.TryConsumeForceRetake(
                    phrase, durations, totalFrames, (float)frameMs,
                    out var forceMask, out uint forceNonce)) {
                forceAcousticRetake = true;
                acousticRetakeMask = forceMask;
                noiseSeed ^= forceNonce;
                if (noiseSeed == 0) {
                    noiseSeed = 1u;
                }
            }
            if (useAcousticLocalRetake || forceAcousticRetake) {
                acousticConditions = DiffSingerAcousticRetake.CaptureConditions(acousticInputs);
                acousticRetakeKey = DiffSingerAcousticRetake.BuildScopeKey(
                    singer.acousticHash, acousticInputs, phrase.position, phrase.end, tokensB, frameBlendWeights, vocoder.hash);
                if (DiffSingerAcousticRetake.TryGetState(acousticRetakeKey.Value, out var cachedAcoustic) &&
                    cachedAcoustic.totalFrames == totalFrames &&
                    cachedAcoustic.melBins == singer.dsConfig.num_mel_bins &&
                    Math.Abs(cachedAcoustic.frameMs - (float)frameMs) < 1e-4f) {
                    if (forceAcousticRetake) {
                        previousAcoustic = cachedAcoustic;
                        if (acousticRetakeMask != null &&
                            acousticRetakeMask.Any(x => x) &&
                            !acousticRetakeMask.All(x => x)) {
                            gtMel = DiffSingerAcousticRetake.RestoreMel(cachedAcoustic);
                        } else {
                            // Full force retake — regenerate entire phrase with new noise.
                            acousticRetakeMask = Enumerable.Repeat(true, totalFrames).ToArray();
                            previousAcoustic = null;
                            gtMel = null;
                        }
                    } else {
                        acousticRetakeMask = DiffSingerAcousticRetake.BuildRetakeMask(
                            cachedAcoustic, acousticConditions, totalFrames, (float)frameMs);
                        if (acousticRetakeMask != null &&
                            !acousticRetakeMask.Any(x => x) &&
                            cachedAcoustic.melDims is [1, var frames, var bins] &&
                            frames == totalFrames && bins == cachedAcoustic.melBins) {
                            // Conditions unchanged — reuse previous mel; skip vocoder only when F0 matches
                            // (VPIT / vocoder pitch must still re-run the vocoder).
                            mel = DiffSingerAcousticRetake.RestoreMel(cachedAcoustic);
                            previousAcoustic = cachedAcoustic;
                            ulong vocoderF0Hash = DiffSingerAcousticRetake.HashVocoderF0(vocoderF0);
                            if (cachedAcoustic.rawSamples != null &&
                                cachedAcoustic.hopSize == hopSize &&
                                cachedAcoustic.vocoderF0Hash == vocoderF0Hash) {
                                skipVocoderReuseSamples = true;
                            }
                        } else if (acousticRetakeMask != null &&
                            acousticRetakeMask.Any(x => x) &&
                            !acousticRetakeMask.All(x => x)) {
                            previousAcoustic = cachedAcoustic;
                            gtMel = DiffSingerAcousticRetake.RestoreMel(cachedAcoustic);
                        }
                    }
                } else if (forceAcousticRetake) {
                    acousticRetakeMask = Enumerable.Repeat(true, totalFrames).ToArray();
                }
            }
            if (mel is null) {
                DiffSingerOnnxExtras.FillMissingInputs(acousticModel, acousticInputs, new DiffSingerOnnxFillContext {
                    TotalFrames = totalFrames,
                    MelBins = singer.dsConfig.num_mel_bins,
                    HiddenSize = singer.dsConfig.hiddenSize,
                    Tokens = tokensArr,
                    TokensB = tokensB,
                    BlendWeights = frameBlendWeights,
                    BlendLength = totalFrames,
                    GtMel = gtMel,
                    RetakeMask = acousticRetakeMask,
                    NoiseStage = DiffSingerNoise.StageAcoustic,
                    NoiseSeed = noiseSeed,
                });
                Onnx.VerifyInputNames(acousticModel, acousticInputs);
                var acousticCache = Preferences.Default.DiffSingerTensorCache && !forceAcousticRetake
                    ? new DiffSingerCache(singer.acousticHash, acousticInputs)
                    : null;
                mel = DiffSingerInference.Run(singer, null, acousticModel, acousticInputs, acousticCache,
                    phrase, totalFrames, cancellation.Token, DiffSingerInference.ReadMel);
                if (gtMel != null && acousticRetakeMask != null) {
                    mel = DiffSingerAcousticRetake.HardComposeMel(gtMel, mel, acousticRetakeMask);
                }
            }
            Advance(stepAcoustic);
            // Keep pre-transform mel for state (restore must not double-apply mel_base).
            Tensor<float>? melForState = acousticRetakeKey.HasValue
                ? !skipVocoderReuseSamples && vocoder.mel_base != singer.dsConfig.mel_base ? mel.Clone() : mel
                : null;
            float[] samples;
            if (skipVocoderReuseSamples &&
                previousAcoustic?.rawSamples != null) {
                samples = (float[])previousAcoustic.rawSamples.Clone();
            } else {
                //mel transforms for different mel base
                if (vocoder.mel_base != singer.dsConfig.mel_base) {
                    float k;
                    if (vocoder.mel_base == "e" && singer.dsConfig.mel_base == "10") {
                        k = 2.30259f;
                    }
                    else if (vocoder.mel_base == "10" && singer.dsConfig.mel_base == "e") {
                        k = 0.434294f;
                    } else {
                        // this should never happen
                        throw new Exception("This should never happen");
                    }
                    DiffSingerInference.ScaleMel(mel, k);
                }
                //vocoder
                //waveform = session.run(['waveform'], {'mel': mel, 'f0': f0})[0]
                var vocoderInputs = new List<NamedOnnxValue>();
                vocoderInputs.Add(NamedOnnxValue.CreateFromTensor("mel", mel));
                vocoderInputs.Add(NamedOnnxValue.CreateFromTensor("f0",
                    new DenseTensor<float>(vocoderF0, new int[] { vocoderF0.Length })
                    .Reshape(new int[] { 1, vocoderF0.Length })));
                var vocoderCache = Preferences.Default.DiffSingerTensorCache
                    ? new DiffSingerCache(vocoder.hash, vocoderInputs)
                    : null;
                samples = DiffSingerInference.Run(singer, vocoder, vocoder.session, vocoderInputs, vocoderCache,
                    phrase, totalFrames, cancellation.Token, DiffSingerInference.ReadSamples);
            }
            Advance(stepVocoder);
            // Play/export: continuous vocoder output after mel inpaint (no sample splice).
            // Piano-roll waveform: optional HardCompose so only the retake region redraws.
            if (previousAcoustic?.rawSamples != null &&
                acousticRetakeMask != null &&
                acousticRetakeMask.Any(x => x) &&
                !acousticRetakeMask.All(x => x) &&
                previousAcoustic.hopSize == hopSize &&
                previousAcoustic.rawSamples.Length == samples.Length) {
                waveformSamples = DiffSingerAcousticRetake.HardComposeSamples(
                    previousAcoustic.rawSamples,
                    samples,
                    acousticRetakeMask,
                    hopSize,
                    DiffSingerAcousticRetake.DefaultCrossfadeSamples(hopSize, sampleRate));
            }
            if (acousticRetakeKey.HasValue && !skipVocoderReuseSamples) {
                DiffSingerAcousticRetake.SetState(
                    acousticRetakeKey.Value,
                    DiffSingerAcousticRetake.CaptureState(
                        acousticConditions!,
                        melForState!,
                        totalFrames,
                        singer.dsConfig.num_mel_bins,
                        (float)frameMs,
                        samples,
                        sampleRate,
                        hopSize,
                        DiffSingerAcousticRetake.HashVocoderF0(vocoderF0)),
                    phrase.position,
                    phrase.end);
            }
            // OpenUtau playback/export is fixed at 44.1 kHz; resample vocoder output if needed.
            // Keep acoustic-retake cache/compose above at the vocoder native rate.
            if (vocoder.sample_rate != 44100) {
                samples = ResampleTo44100(samples, vocoder.sample_rate);
                if (waveformSamples != null) {
                    waveformSamples = ResampleTo44100(waveformSamples, vocoder.sample_rate);
                }
            }
            progressDone = done;
            return samples;
        }

        static float[] ResampleTo44100(float[] samples, int sourceSampleRate) {
            var signal = new NWaves.Signals.DiscreteSignal(sourceSampleRate, samples);
            signal = NWaves.Operations.Operation.Resample(signal, 44100);
            return signal.Samples;
        }

        public RenderPitchResult LoadRenderedPitch(RenderPhrase phrase) {
            return LoadRenderedPitch(phrase, pitchSteps: null);
        }

        public RenderPitchResult LoadRenderedPitch(RenderPhrase phrase, double? pitchSteps, bool fastRealtime = false) {
            DiffSingerSinger singer = (DiffSingerSinger) phrase.singer;
            if (!singer.HasPitchPredictor) {
                throw new Exception("This singer has no pitch predictor.");
            }
            using var dmlScope = Onnx.EnterDmlScope();
            // Use the reference inside SessionLock so a concurrent FreeMemory cannot dispose it first.
            lock (singer.SessionLock) {
                return singer.getPitchPredictor()!.Process(phrase, pitchSteps, fastRealtime);
            }
        }

        public RenderPitchResult? LoadRenderedPitch(RenderPhrase phrase, HashSet<int> selectedNotePositions) {
            // Manual Ctrl+R / menu: new diffusion noise each time so repeated presses retake pitch.
            uint seed = (uint)Random.Shared.Next(1, int.MaxValue);
            return LoadRenderedPitch(phrase, selectedNotePositions, pitchSteps: null, fastRealtime: false, noiseSeed: seed, pitchSinger: null);
        }

        /// <summary>
        /// Generate pitch with another DiffSinger bank's pitch model (phonemes remapped as needed).
        /// </summary>
        internal RenderPitchResult? LoadRenderedPitchFromSource(
            RenderPhrase phrase, HashSet<int> selectedNotePositions, DiffSingerSinger pitchSinger, uint? seed = null,
            CancellationToken token = default) {
            return LoadRenderedPitch(
                phrase, selectedNotePositions, pitchSteps: null, fastRealtime: false,
                noiseSeed: seed ?? (uint)Random.Shared.Next(1, int.MaxValue), pitchSinger: pitchSinger, token: token);
        }

        /// <summary>让同一轮手动重录的乐句共享种子，沿用预测器现有的选区掩码和上下文。</summary>
        internal RenderPitchResult? LoadPitchTake(RenderPhrase phrase, HashSet<int> positions, uint seed) =>
            LoadRenderedPitch(phrase, positions, pitchSteps: null, fastRealtime: false, noiseSeed: seed, pitchSinger: null);

        /// <summary>Live pitch: partial retake for changed notes with fast sampling settings.</summary>
        internal RenderPitchResult? LoadRenderedPitchLive(
            RenderPhrase phrase, HashSet<int> selectedNotePositions, double pitchSteps, bool fastRealtime) {
            return LoadRenderedPitch(phrase, selectedNotePositions, pitchSteps, fastRealtime, noiseSeed: null, pitchSinger: null);
        }

        RenderPitchResult? LoadRenderedPitch(
            RenderPhrase phrase,
            HashSet<int> selectedNotePositions,
            double? pitchSteps,
            bool fastRealtime,
            uint? noiseSeed,
            DiffSingerSinger? pitchSinger,
            CancellationToken token = default) {
            DiffSingerSinger singer = pitchSinger ?? (DiffSingerSinger)phrase.singer;
            if (!singer.HasPitchPredictor) {
                throw new Exception("This singer has no pitch predictor.");
            }
            using var dmlScope = Onnx.EnterDmlScope(token);
            // Retake only makes sense for notes that own frames in the pitch
            // timeline. A failed note is still in phrase.notes (as pitch context),
            // but it is excluded from the model's note sequence, so selecting it
            // must not produce an all-false retake mask.
            var includedNotes = DiffSingerUtils.NotesForPitch(phrase);
            var noteRelativePositions = includedNotes.Select(note => note.position).ToArray();
            var includedRetakeIndexes = DiffSingerRetake.MapSelectedPositionsToNoteIndexes(
                phrase.position, noteRelativePositions, selectedNotePositions);
            // Use the reference inside SessionLock so a concurrent FreeMemory cannot dispose it first.
            // 冷启动或同一声库正在渲染时，过期 Live 任务不能一直占着后台队列等锁。
            while (!Monitor.TryEnter(singer.SessionLock, 25)) token.ThrowIfCancellationRequested();
            try {
                token.ThrowIfCancellationRequested();
                var pitchPredictor = singer.getPitchPredictor()!;
                // Always remap when using a configured pitch-source bank so Classic/Enunu/Voicevox
                // aliases and cross-DiffSinger language tags resolve into the pitch vocab.
                Func<string, string>? remap = pitchSinger != null
                    ? DiffSingerPhonemeMapper.ForPitch(pitchPredictor).Map
                    : null;
                if (selectedNotePositions == null || selectedNotePositions.Count == 0
                    || includedRetakeIndexes.Count == includedNotes.Length) {
                    return pitchPredictor.Process(
                        phrase, token, pitchSteps, fastRealtime, noiseSeed: noiseSeed, remapPhoneme: remap);
                }
                if (includedRetakeIndexes.Count == 0) {
                    // Only notes without a pitch timeline segment are selected.
                    return null;
                }
                var retakeNoteIndexes = new HashSet<int>();
                for (int i = 0; i < includedNotes.Length; ++i) {
                    if (includedRetakeIndexes.Contains(i)) {
                        retakeNoteIndexes.Add(Array.IndexOf(phrase.notes, includedNotes[i]));
                    }
                }
                var frameMs = pitchPredictor.FrameMs;
                int headFrames = DiffSingerUtils.headFrames;
                int tailFrames = DiffSingerUtils.tailFrames;
                var ph_dur = DiffSingerUtils.PaddedPhoneDurations(phrase, frameMs, headFrames, tailFrames);
                int totalFrames = ph_dur.Sum();
                var existingPitch = DiffSingerUtils.SampleCurve(phrase, phrase.pitches, 0, frameMs, totalFrames, headFrames, tailFrames,
                    x => x * 0.01).Select(f => (float)f).ToArray();
                return pitchPredictor.Process(
                    phrase, token, pitchSteps, fastRealtime,
                    retakeNoteIndexes: retakeNoteIndexes, existingPitch: existingPitch, noiseSeed: noiseSeed,
                    remapPhoneme: remap);
            } finally {
                Monitor.Exit(singer.SessionLock);
            }
        }

        public void ScheduleRealCurveRefresh(UProject project, UVoicePart part, UCommand command) {
            DiffSingerRealCurveScheduler.TrySchedule(project, part, command);
        }

        public List<RenderRealCurveResult> LoadRenderedRealCurves(RenderPhrase phrase) {
            if (!Preferences.Default.DiffSingerTensorCache) {
                throw new Exception("Please enable DiffSinger tensor cache and re-render the phrase to display correct base curves.");
            }
            DiffSingerSinger singer = (DiffSingerSinger) phrase.singer;
            if (!singer.HasVariancePredictor) {
                return new List<RenderRealCurveResult>(0);
            }
            var cache = new DiffSingerWaveCache(phrase, singer);
            if (!DiffSingerAcousticRetake.HasPendingForceRetake(phrase) && File.Exists(cache.WavPath) &&
                    cache.ReadCurves() is { } curves) {
                return BuildRenderedRealCurves(phrase, curves);
            }
            using var dmlScope = Onnx.EnterDmlScope();
            // Use the reference inside SessionLock so a concurrent FreeMemory cannot dispose it first.
            lock (singer.SessionLock) {
                var result = singer.getVariancePredictor()!.Process(phrase);
                return BuildRenderedRealCurves(phrase, result);
            }
        }

        internal static bool ShouldRefreshRealCurvesOnCurveEdit(string abbr) {
            return abbr == ENE ||
                abbr == Format.Ustx.BREC ||
                abbr == Format.Ustx.VOIC ||
                abbr == Format.Ustx.TENC ||
                abbr == Format.Ustx.OPEC;
        }

        public static bool TryBuildAcousticF0PatchPreview(RenderPhrase phrase, out float frameMs, out float[] acousticF0Hz) {
            return DiffSingerUnvoicedConsonantPatch.TryBuildAcousticF0Preview(phrase, out frameMs, out acousticF0Hz);
        }

        private List<RenderRealCurveResult> BuildRenderedRealCurves(RenderPhrase phrase, VarianceResult result) {
            var frameMs = result.frameMs;
            var headFrames = result.headFrames;
            var tailFrames = result.tailFrames;
            var startMs = phrase.positionMs - headFrames * frameMs;
            var realCurves = new (string, float[], float[], Func<float, float>)[] {
                (
                    ENE, result.energy ?? Array.Empty<float>(),
                    phrase.curves.FirstOrDefault(curve => curve.Item1 == ENE)?.Item2
                    ?? Array.Empty<float>(),
                    x => Math.Clamp(x, -96f, 0f) / 96f + 1f
                ),
                (
                    Format.Ustx.BREC, result.breathiness ?? Array.Empty<float>(), phrase.breathiness,
                    x => Math.Clamp(x, -96f, 0f) / 96f + 1f
                ),
                (
                    Format.Ustx.VOIC, result.voicing ?? Array.Empty<float>(), phrase.voicing,
                    x => Math.Clamp(x, -96f, 0f) / 96f + 1f
                ),
                (
                    Format.Ustx.TENC, result.tension ?? Array.Empty<float>(), phrase.tension,
                    x => Math.Clamp(x, -10f, 10f) / 20f + 0.5f
                ),
                (
                    Format.Ustx.OPEC, result.mouthOpening ?? Array.Empty<float>(), phrase.mouthOpening,
                    x => Math.Clamp(x, 0f, 1f)
                ),
            }.Select(t => {
                var abbr = t.Item1;
                var realCurve = t.Item2;
                if (realCurve.Length == 0) {
                    return new RenderRealCurveResult {
                        abbr = abbr,
                        ticks = Array.Empty<float>(),
                        values = Array.Empty<float>(),
                    };
                }
                var deltaCurve = DiffSingerUtils.SampleCurveAs<float>(phrase, t.Item3,
                    abbr == Format.Ustx.OPEC ? 50 : 0, frameMs, realCurve.Length,
                    headFrames, tailFrames, static x => (float)x);
                if (abbr == Format.Ustx.TENC || abbr == Format.Ustx.OPEC) {
                    deltaCurve = PhonemeVarianceRemap.ApplyIfEnabled(
                        phrase, deltaCurve, abbr, frameMs, headFrames, tailFrames);
                }
                var apply = varianceDeltaFunctions[abbr];
                for (int i = 0; i < realCurve.Length; i++) deltaCurve[i] = apply(realCurve[i], deltaCurve[i]);
                if (abbr == Format.Ustx.OPEC) {
                    PhonemeVarianceRemap.AttenuateCombinedMouthOpening(
                        phrase, deltaCurve, frameMs, headFrames, tailFrames);
                }
                var tickScratch = phrase.FrameTicks(startMs, frameMs, realCurve.Length);
                var ticks = new float[realCurve.Length];
                for (int i = 0; i < realCurve.Length; i++) {
                    ticks[i] = tickScratch[i] - phrase.position;
                    deltaCurve[i] = t.Item4(deltaCurve[i]);
                }
                return new RenderRealCurveResult { abbr = abbr, ticks = ticks, values = deltaCurve };
            }).ToList();
            return realCurves;
        }

        public UExpressionDescriptor[] GetSuggestedExpressions(USinger singer, URenderSettings renderSettings) {
            var result = new List<UExpressionDescriptor>();
            var dsSinger = singer as DiffSingerSinger;

            //velocity
            if (dsSinger == null || dsSinger.dsConfig.useSpeedEmbed) {
                result.Add(new UExpressionDescriptor {
                    name = "velocity (curve)",
                    abbr = VELC,
                    type = UExpressionType.Curve,
                    min = 0,
                    max = 200,
                    defaultValue = 100,
                    isFlag = false,
                });
            }
            //energy
            if (dsSinger == null || dsSinger.dsConfig.useEnergyEmbed) {
                result.Add(new UExpressionDescriptor {
                    name = "energy (curve)",
                    abbr = ENE,
                    type = UExpressionType.Curve,
                    min = -100,
                    max = 100,
                    defaultValue = 0,
                    isFlag = false,
                });
            }
            //expressiveness (read yaml flag only — do not load ONNX on UI suggestion sync)
            if (dsSinger == null || dsSinger.PitchPredictorUsesExpr) {
                result.Add(new UExpressionDescriptor {
                    name = "pitch expressiveness (curve)",
                    abbr = PEXP,
                    type = UExpressionType.Curve,
                    min = 0,
                    max = 100,
                    defaultValue = 100,
                    isFlag = false,
                });
            }
            // vocoder pitch (Melodyne-style; always available for DiffSinger)
            result.Add(new UExpressionDescriptor {
                name = "vocoder pitch (curve)",
                abbr = DiffSingerUtils.VPIT,
                type = UExpressionType.Curve,
                min = -1200,
                max = 1200,
                defaultValue = 0,
                isFlag = false,
            });
            // acoustic F0 zero (opt-in via prefs; DiffSinger-only)
            if (Preferences.Default.DiffSingerAcousticF0ZeroEnabled) {
                result.Add(new UExpressionDescriptor {
                    name = "acoustic f0 zero (curve)",
                    abbr = DiffSingerUtils.AF0Z,
                    type = UExpressionType.Curve,
                    min = 0,
                    max = 100,
                    defaultValue = 0,
                    isFlag = false,
                });
            }
            //speakers
            if (dsSinger != null && dsSinger.dsConfig.speakers != null) {
                float voiceColorCeiling = Preferences.GetVoiceColorCurveMax();
                // Prefer keeps a single "ceiling"; negative values flip the curve below 0
                // so descriptor.min <= descriptor.max always holds for Clamp/sliders.
                float voiceColorMin = Math.Min(0f, voiceColorCeiling);
                float voiceColorMax = Math.Max(0f, voiceColorCeiling);
                result.AddRange(Enumerable.Zip(
                    dsSinger.Subbanks,
                    Enumerable.Range(1, dsSinger.Subbanks.Count),
                    (subbank, index) => new UExpressionDescriptor {
                        name = $"voice color {subbank.Color}",
                        abbr = VoiceColorHeader + index.ToString("D2"),
                        type = UExpressionType.Curve,
                        min = voiceColorMin,
                        max = voiceColorMax,
                        defaultValue = 0,
                        isFlag = false,
                    }));
            }

            return result.ToArray();
        }

        static void ReportDiffSingerStage(Progress progress, int trackNo, string translateKey) {
            progress?.Info($"Track {trackNo + 1}: DIFFSINGER — <translate:{translateKey}>");
        }

        public override string ToString() => Renderers.DIFFSINGER;
    }
}
