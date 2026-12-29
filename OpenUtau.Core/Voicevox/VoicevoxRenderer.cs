using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using K4os.Hash.xxHash;
using NAudio.Wave;
using Newtonsoft.Json;
using OpenUtau.Core.Format;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using Serilog;
using ThirdParty;

/*
 * This source code is partially based on the VOICEVOX engine.
 * https://github.com/VOICEVOX/voicevox_engine/blob/master/LGPL_LICENSE
 */

namespace OpenUtau.Core.Voicevox {
    public class VoicevoxRenderer : IRenderer {
        const string VOLC = VoicevoxUtils.VOLC;
        const string SMOC = VoicevoxUtils.SMOC;
        const string REPM = VoicevoxUtils.REPM;
        const string PITD = Format.Ustx.PITD;

        static readonly HashSet<string> supportedExp = new HashSet<string>(){
            Format.Ustx.DYN,
            PITD,
            Format.Ustx.CLR,
            Format.Ustx.VOL,
            Format.Ustx.DIR,
            Format.Ustx.SHFT,
            VOLC,
            SMOC,
            REPM,
        };

        // Keep engine operations ordered, but never queue cached audio behind them.
        static readonly SemaphoreSlim serverGate = new(1, 1);

        public USingerType SingerType => USingerType.Voicevox;

        public bool SupportsRenderPitch => true;

        public bool SupportsPhonemeEnvelope => false;

        public bool SupportsExpression(UExpressionDescriptor descriptor) {
            return supportedExp.Contains(descriptor.abbr);
        }

        public RenderResult Layout(RenderPhrase phrase) {
            double frameMs = 1000.0 / VoicevoxUtils.fps;
            int headFrames = (int)Math.Round(VoicevoxUtils.headS * VoicevoxUtils.fps);
            const int AlignmentFrames = 1;

            double correctionMs = (headFrames + AlignmentFrames) * frameMs;

            return new RenderResult() {
                leadingMs = phrase.leadingMs,
                positionMs = phrase.positionMs - correctionMs,
                estimatedLengthMs = phrase.durationMs + phrase.leadingMs,
            };
        }

        public Task<RenderResult> Render(RenderPhrase phrase, Progress progress, int trackNo, CancellationTokenSource cancellation, bool isPreRender, RenderPhraseEvents? renderEvents = null) {
            return Task.Run(async () => {
                if (phrase.singer is not VoicevoxSinger singer || singer.voicevoxConfig == null || cancellation.IsCancellationRequested) {
                    return new RenderResult();
                }
                var token = cancellation.Token;
                string progressInfo = $"Track {trackNo + 1}: {this} \"{string.Join(" ", phrase.phones.Select(p => p.phoneme))}\"";
                progress.Complete(0, progressInfo);
                ulong toneHash = HashPhraseGroups(phrase);
                var wavPath = Path.Join(PathManager.Inst.CachePath, $"vv-{phrase.DryHash:x16}_{toneHash:x16}.wav");
                phrase.AddCacheFile(wavPath);
                var result = Layout(phrase);
                if (!File.Exists(wavPath)) {
                    try {
                        await serverGate.WaitAsync(token).ConfigureAwait(false);
                        try {
                            // Another render may have finished the same dry phrase while we waited.
                            if (!File.Exists(wavPath)) {
                                if (VoicevoxUtils.dic == null) {
                                    VoicevoxUtils.Loaddic(singer);
                                }
                                var bytes = await SynthesizeAsync(phrase, singer, result, token).ConfigureAwait(false);
                                using var stream = new MemoryStream(bytes, writable: false);
                                using var reader = new WaveFileReader(stream);
                                result.samples = Wave.GetMonoSamples(reader);
                                // Publish only a complete, decodable WAV. No disk readback on a miss.
                                await SaveWaveAsync(wavPath, bytes, token).ConfigureAwait(false);
                            }
                        } finally {
                            serverGate.Release();
                        }
                    } catch (OperationCanceledException) when (token.IsCancellationRequested) {
                        return new RenderResult();
                    } catch (MessageCustomizableException) {
                        // BuildVNotes has already built a message for the user.
                        throw;
                    } catch (VoicevoxException e) {
                        throw new MessageCustomizableException("Failed to create the audio.", e.Message, e);
                    } catch (Exception e) {
                        Log.Error(e, "Failed to create the audio.");
                    }
                    if (token.IsCancellationRequested) return new RenderResult();
                }
                progress.Complete(phrase.phones.Length, progressInfo);
                if (result.samples == null && File.Exists(wavPath)) {
                    result.samples = Wave.ReadMonoWav(wavPath);
                }
                Renderers.ApplyDynamics(phrase, result);
                return result;
            });
        }

        static async Task SaveWaveAsync(string wavPath, byte[] bytes, CancellationToken token) {
            string tempPath = $"{wavPath}.{Guid.NewGuid():N}.tmp";
            try {
                await File.WriteAllBytesAsync(tempPath, bytes, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                File.Move(tempPath, wavPath, overwrite: true);
            } finally {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
        }

        async Task<byte[]> SynthesizeAsync(RenderPhrase phrase, VoicevoxSinger singer, RenderResult result, CancellationToken token) {
            var vsParams = await PhraseToVoicevoxSynthParamsAsync(phrase, singer, false, token).ConfigureAwait(false);
            int totalFrames = vsParams.phonemes.Sum(p => p.frame_length);
            int head = vsParams.phonemes[0].frame_length;
            int tail = vsParams.phonemes[^1].frame_length;
            double frameMs = 1000d / VoicevoxUtils.fps;
            var phone = phrase.phones[0];
            if (!phone.direct) {
                vsParams.f0 = VoicevoxUtils.SampleCurve(phrase, phrase.pitches, 0, frameMs, totalFrames, head, tail, 0,
                    x => MusicMath.ToneToFreq(x * 0.01)).ToList();
            } else {
                UndoToneShift(vsParams.f0, phone.toneShift);
            }

            var volumeCurve = phrase.curves.FirstOrDefault(c => c.Item1 == VOLC);
            var volumes = volumeCurve == null ? null : VoicevoxUtils.SampleCurve(phrase, volumeCurve.Item2, 0,
                frameMs, totalFrames, head, tail, -10, x => x * 0.01);
            for (int i = 0; i < vsParams.volume.Count; i++) {
                vsParams.volume[i] = i < head || i >= vsParams.volume.Count - tail
                    ? 0 : vsParams.volume[i] * (volumes == null ? phone.volume : volumes[i]);
            }
            result.positionMs = phrase.positionMs - phrase.timeAxis.TickPosToMsPos((head / VoicevoxUtils.fps) * 1000d);

            int speakerID = 0;
            foreach (var style in singer.voicevoxConfig.styles) {
                if (style.name.Equals(phrase.singer.Subbanks[1].Suffix) && style.type.Equals("frame_decode")) {
                    speakerID = style.id;
                }
                if ((style.name.Equals(phone.suffix) && style.type.Equals("frame_decode")) ||
                        (style.name + "_" + style.type).Equals(phone.suffix)) {
                    speakerID = style.id;
                }
            }
            string id = speakerID.ToString();
            await VoicevoxUtils.InitializedSpeakerAsync(id, false, token).ConfigureAwait(false);
            var query = new VoicevoxURL {
                method = "POST", path = "/frame_synthesis", accept = "audio/wav",
                query = new Dictionary<string, string> { { "speaker", id } },
                body = JsonConvert.SerializeObject(vsParams),
            };
            return await VoicevoxClient.Inst.SendWaveRequestAsync(query, token).ConfigureAwait(false);
        }

        static void UndoToneShift(List<double> f0, int shift) {
            if (shift == 0) return;
            double factor = Math.Pow(2, (shift * -1) / 12d);
            for (int i = 0; i < f0.Count; i++) f0[i] *= factor;
        }

        // The pitch operation adjusts slurs but never consumes volume.
        async Task<VoicevoxSynthParams> PhraseToVoicevoxSynthParamsAsync(RenderPhrase phrase, VoicevoxSinger singer, bool pitchOnly, CancellationToken token) {
            string baseSingerID = VoicevoxUtils.getBaseSingerID(singer);
            await VoicevoxUtils.InitializedSpeakerAsync(baseSingerID, true, token).ConfigureAwait(false);
            VoicevoxNote[] vNotes = BuildVNotes(phrase);
            var score = VoicevoxUtils.NoteGroupsToVQuery(vNotes, phrase.timeAxis);
            var server = await VoicevoxUtils.VoicevoxVoiceBaseAsync(score, baseSingerID, token).ConfigureAwait(false);
            var frames = server;
            if (!IsPhonemeNoteCountMatch(phrase)) {
                frames = PhonemeToVoicevoxSynthParams(phrase);
                int total = frames.phonemes.Sum(p => p.frame_length);
                bool sameCount = frames.phonemes.Count == server.phonemes.Count;
                // Both follow-up queries use the server's phoneme labels when the
                // counts match. If timing also matches, it already returned both curves.
                if (sameCount && server.f0.Count == total && (pitchOnly || server.volume.Count == total) &&
                        frames.volumeScale == server.volumeScale && frames.outputSamplingRate == server.outputSamplingRate &&
                        frames.outputStereo == server.outputStereo &&
                        frames.phonemes.Select(p => p.frame_length).SequenceEqual(server.phonemes.Select(p => p.frame_length))) {
                    frames.f0 = server.f0;
                    frames.volume = server.volume;
                } else {
                    var userPhones = frames.phonemes;
                    if (sameCount) {
                        for (int i = 0; i < userPhones.Count; i++) {
                            server.phonemes[i].frame_length = userPhones[i].frame_length;
                        }
                        frames.phonemes = server.phonemes;
                    }
                    frames.f0 = Enumerable.Repeat(0.0, total).ToList();
                    frames.volume = Enumerable.Repeat(0.0, total).ToList();
                    frames.f0 = await VoicevoxUtils.QueryToF0Async(score, frames, baseSingerID, token).ConfigureAwait(false);
                    if (!pitchOnly) {
                        frames.volume = await VoicevoxUtils.QueryToVolumeAsync(score, frames, baseSingerID, token).ConfigureAwait(false);
                    }
                    frames.phonemes = userPhones;
                }
            }
            if (pitchOnly) {
                VoicevoxUtils.AdjustF0ForSlur(VoicevoxUtils.NoteGroupsToVQuery(vNotes, phrase.timeAxis, true), frames.f0);
            }
            return frames;
        }

        private VoicevoxNote[] BuildVNotes(RenderPhrase phrase) {
            var vNotes = new VoicevoxNote[phrase.notes.Length];
            try {
                for (int i = 0; i < phrase.notes.Length; i++) {
                    var note = phrase.notes[i];
                    vNotes[i] = new VoicevoxNote() {
                        lyric = VoicevoxUtils.QueryLyric(note.lyric),
                        positionMs = note.positionMs,
                        durationMs = note.durationMs,
                        tone = note.tone + phrase.phones[0].toneShift
                    };
                }
            } catch (Exception e) {
                var phonemeText = string.Join(" ", phrase.phones.Select(p => p.phoneme));
                throw new MessageCustomizableException(
                    $"Failed to create a voice base. One or more phonemes may not be supported by the VOICEVOX engine.\n{phonemeText}",
                    $"An error occurred while creating a voice base from the current phrase. This may be caused by unsupported phonemes, invalid input, or a mismatch between phonemes and hiragana.\nPhonemes: {phonemeText}\nDetails: {e.Message}",
                    new VoicevoxException());
            }

            return vNotes;
        }

        private bool IsPhonemeNoteCountMatch(RenderPhrase phrase) {
            return phrase.phones.Length == phrase.notes.Count(note => !VoicevoxUtils.IsSyllableVowelExtensionNote(note.lyric)) && phrase.phones.All(p => VoicevoxUtils.phoneme_List.kanas.ContainsKey(p.phoneme));
        }

        private VoicevoxSynthParams PhonemeToVoicevoxSynthParams(RenderPhrase phrase) {
            VoicevoxSynthParams vsParams = new VoicevoxSynthParams();
            int headFrames = (int)Math.Round((VoicevoxUtils.headS * VoicevoxUtils.fps), MidpointRounding.AwayFromZero);
            int tailFrames = (int)Math.Round((VoicevoxUtils.tailS * VoicevoxUtils.fps), MidpointRounding.AwayFromZero);
            try {
                vsParams.phonemes.Add(new Phonemes() {
                    phoneme = "pau",
                    frame_length = headFrames
                });
                //Holds the end frame of the previous phoneme so that phonemes stay contiguous.
                int cursor = phrase.phones.Length > 0
                    ? (int)Math.Round((phrase.phones[0].positionMs / 1000.0) * VoicevoxUtils.fps, MidpointRounding.AwayFromZero)
                    : 0;
                for (int i = 0; i < phrase.phones.Length; i++) {
                    double endMs = phrase.phones[i].positionMs + phrase.phones[i].durationMs;

                    int startFrame = cursor;
                    int endFrame = VoicevoxUtils.ToEndFrame(
                        startFrame,
                        endMs,
                        VoicevoxUtils.IsPlosive(phrase.phones[i].phoneme),
                        VoicevoxUtils.minFrames);

                    int length = endFrame - startFrame;
                    cursor = endFrame;

                    vsParams.phonemes.Add(new Phonemes() {
                        phoneme = phrase.phones[i].phoneme,
                        frame_length = length
                    });
                }
                vsParams.phonemes.Add(new Phonemes() {
                    phoneme = "pau",
                    frame_length = tailFrames
                });
            } catch (Exception e) {
                throw new VoicevoxException("Failed to create a voice base.", e);
            }
            return vsParams;
        }

        public UExpressionDescriptor[] GetSuggestedExpressions(USinger singer, URenderSettings renderSettings) {
            //under development
            var result = new List<UExpressionDescriptor> {
                //volumes
                new UExpressionDescriptor{
                    name="input volume (curve)",
                    abbr=VOLC,
                    type=UExpressionType.Curve,
                    min=0,
                    max=200,
                    defaultValue=100,
                    isFlag = false,
                },
                //expressiveness
                new UExpressionDescriptor {
                    name = "pitch smoothened (curve)",
                    abbr = SMOC,
                    type = UExpressionType.Curve,
                    min = 0,
                    max = 10,
                    defaultValue = 0,
                    isFlag = false
                },
                //phoneme replace mode
                //new UExpressionDescriptor{
                //    name = "phoneme replace mode",
                //    abbr = REPM,
                //    type = UExpressionType.Options,
                //    options = new string[] { VoicevoxUtils.REPLACE, VoicevoxUtils.OVERWRITE},
                //    isFlag = false,
                //},
            };

            return result.ToArray();
        }

        public override string ToString() => Renderers.VOICEVOX;

        RenderPitchResult IRenderer.LoadRenderedPitch(RenderPhrase phrase) {
            try {
                var singer = phrase.singer as VoicevoxSinger;
                if (singer != null) {
                    VoicevoxSynthParams vsParams;
                    serverGate.Wait();
                    try {
                        vsParams = PhraseToVoicevoxSynthParamsAsync(phrase, singer, true, CancellationToken.None).GetAwaiter().GetResult();
                    } finally {
                        serverGate.Release();
                    }
                    double frameMs = (1000d / VoicevoxUtils.fps);
                    int vvTotalFrames = vsParams.phonemes.Sum(p => p.frame_length);
                    List<double> f0 = vsParams.f0;
                    UndoToneShift(f0, phrase.phones[0].toneShift);

                    var exprCurve = phrase.curves.FirstOrDefault(curve => curve.Item1.Equals(SMOC));
                    if (exprCurve != null) {
                        List<int> exprs = VoicevoxUtils.SampleCurve(phrase, exprCurve.Item2, 0, frameMs, vvTotalFrames, vsParams.phonemes[0].frame_length, vsParams.phonemes[^1].frame_length, -(VoicevoxUtils.headS + 10), x => x).Select(x => (int)x).ToList();
                        var f0S = new F0Smoother(f0);
                        f0S.SmoothenWidthList = exprs;
                        f0 = f0S.GetSmoothenedF0List(f0);
                    }

                    var result = new RenderPitchResult {
                        tones = new float[f0.Count],
                        ticks = new float[vvTotalFrames],
                        // The pau padding before and after the phrase is silence; without this mask its
                        // pitch would be written past the phrase end, over the next phrase.
                        voiced = PaddingVoicedMask(vsParams.phonemes.Select(p => p.frame_length).ToList()),
                    };
                    var layout = Layout(phrase);
                    var t = layout.positionMs - layout.leadingMs;
                    for (int i = 0; i < result.tones.Length; i++) {
                        result.tones[i] = (float)MusicMath.FreqToTone(f0[i]);
                        t += frameMs;
                        result.ticks[i] = phrase.timeAxis.MsPosToTickPos(t) - phrase.position;
                    }
                    return result;
                }
            } catch (Exception e) {
                throw new VoicevoxException("Failed to create pitch data.", e);
            }
            return null;
        }

        /// <summary>
        /// Per-frame voiced flags for a phoneme list that starts and ends with a pau padding:
        /// false for the frames of the first and the last phoneme, true for the rest.
        /// </summary>
        internal static bool[] PaddingVoicedMask(IReadOnlyList<int> phonemeFrameLengths) {
            var mask = new bool[phonemeFrameLengths.Sum()];
            int offset = 0;
            for (int i = 0; i < phonemeFrameLengths.Count; i++) {
                int length = phonemeFrameLengths[i];
                bool padding = i == 0 || i == phonemeFrameLengths.Count - 1;
                Array.Fill(mask, !padding, offset, length);
                offset += length;
            }
            return mask;
        }

        ulong HashPhraseGroups(RenderPhrase phrase) {
            using (var stream = new MemoryStream()) {
                using (var writer = new BinaryWriter(stream)) {
                    writer.Write(phrase.preEffectHash);
                    writer.Write(phrase.phones[0].tone);
                    writer.Write(phrase.phones[0].direct);
                    // DryHash does not cover the SHFT expression, so it has to be mixed in here.
                    writer.Write(phrase.phones[0].toneShift);
                    foreach (var phone in phrase.phones) {
                        writer.Write(phone.tone);
                    }
                    writer.Write(phrase.phones[0].volume);
                    return XXH64.DigestOf(stream.GetBuffer().AsSpan(0, (int)stream.Length));
                }
            }
        }

    }
}
