using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Api;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Voicevox {
    [Phonemizer("Voicevox Japanese Phonemizer", "Japanese", language: "VOICEVOX")]
    public class VoicevoxPhonemizer : MachineLearningPhonemizer {

        protected VoicevoxSinger? singer;
        VoicevoxConfig? config;

        public override void SetSinger(USinger singer) {
            this.singer = singer as VoicevoxSinger;
        }

        public override void SetUp(Note[][] groups, UProject project, UTrack track) {
            if (singer == null) {
                throw new VoicevoxException("Singer is not a VOICEVOX singer.");
            }
            if (singer.voicevoxConfig == null) {
                // The engine may have been started after OpenUtau. VoicevoxClient's cooldown keeps this cheap while it is down.
                singer.Reload();
            }
            config = singer.voicevoxConfig
                ?? throw new VoicevoxException("Could not connect to the VOICEVOX engine. Please start the engine.");
            // Splits the part into phrases at rests and calls ProcessPart for each,
            // the same way the renderer queries the engine per phrase.
            base.SetUp(groups, project, track);
        }

        protected override void ProcessPart(Note[][] phrase) {
            var config = this.config ?? throw new VoicevoxException("VOICEVOX singer is not loaded.");
            VoicevoxNote[] vNotes = new VoicevoxNote[phrase.Length];
            for (int i = 0; i < phrase.Length; i++) {
                var note = phrase[i][0];
                double startMs = timeAxis.TickPosToMsPos(note.position);
                vNotes[i] = new VoicevoxNote() {
                    lyric = VoicevoxUtils.QueryLyric(note.lyric),
                    positionMs = startMs,
                    durationMs = timeAxis.TickPosToMsPos(note.position + note.duration) - startMs,
                    tone = note.tone + (note.phonemeAttributes.FirstOrDefault().toneShift ?? 0)
                };
            }
            VoicevoxQueryMain vqMain = VoicevoxUtils.NoteGroupsToVQuery(vNotes, timeAxis);
            // Resolve the same final style before querying. Intermediate matches
            // used to synthesize a whole score whose response was then discarded.
            string singerID = VoicevoxUtils.defaultID;
            if (config.base_singer_style != null) {
                foreach (var s in config.base_singer_style) {
                    if (!s.name.Equals(config.base_singer_name)) {
                        singerID = VoicevoxUtils.defaultID;
                        break;
                    }
                    singerID = s.styles.id.ToString();
                    if (s.styles.name.Equals(config.base_singer_style_name)) break;
                }
            }
            var list = config.base_singer_style is { Count: 0 }
                ? new List<Phonemes>() : VoicevoxUtils.VoicevoxVoiceBase(vqMain, singerID).phonemes;
            int cursor = 0;
            foreach (var note in vqMain.notes) {
                if (note.vqnindex < 0) {
                    if (cursor < list.Count) cursor++;
                    continue;
                }
                var noteGroup = phrase[note.vqnindex];
                int notePos = noteGroup[0].position;
                // Positions are relative to the start of the note.
                var phonemes = new List<Tuple<string, int>>();
                while (cursor < list.Count) {
                    var current = list[cursor++];
                    if (VoicevoxUtils.phoneme_List.vowels.Contains(current.phoneme)) {
                        phonemes.Add(Tuple.Create(current.phoneme, 0));
                        break;
                    } else if (VoicevoxUtils.phoneme_List.consonants.Contains(current.phoneme)) {
                        double consonantMs = (current.frame_length / VoicevoxUtils.fps) * 1000;
                        int consonantStart = timeAxis.MsPosToTickPos(timeAxis.TickPosToMsPos(notePos) - consonantMs);
                        phonemes.Add(Tuple.Create(current.phoneme, consonantStart - notePos));
                    }
                }
                partResult[notePos] = phonemes;
            }
        }
    }
}
