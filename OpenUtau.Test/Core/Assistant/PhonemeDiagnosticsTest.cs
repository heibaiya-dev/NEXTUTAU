using System;
using System.Text.Json;
using OpenUtau.Core.Assistant.Tools;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Core.Assistant.Tests {
    public class PhonemeDiagnosticsTest {
        [Fact]
        public void ReadsValidatedAliasesAndPreservesOriginalErrorText() {
            var project = Format.Ustx.Create();
            var track = project.tracks[0];
            track.TrackName = "Lead";
            track.Singer = new AliasSinger();
            var part = AddPart(project, 0, 1920);
            var missing = AddPhoneme(project, part, 480, "missing");
            missing.Validate(new ValidateOptions(), project, track, part, missing.Parent);
            var valid = AddPhoneme(project, part, 0, "a");
            valid.Validate(new ValidateOptions(), project, track, part, valid.Parent);
            var failed = AddPhoneme(project, part, 960, "error");
            failed.ErrorException = new InvalidOperationException("Phonemizer failed.\nSecond line.", new Exception("Root cause."));
            failed.Validate(new ValidateOptions(), project, track, part, failed.Parent);

            using var first = Read(project, """{"limit":1}""");
            Assert.Equal(2, first.RootElement.GetProperty("total_errors").GetInt32());
            Assert.Equal(1, first.RootElement.GetProperty("next_offset").GetInt32());
            var row = Assert.Single(first.RootElement.GetProperty("errors").EnumerateArray());
            Assert.Equal("missing", row.GetProperty("alias").GetString());
            Assert.Equal("original", row.GetProperty("raw_alias").GetString());
            Assert.Equal("Lead", row.GetProperty("track_name").GetString());
            Assert.Equal("lyric", row.GetProperty("lyric").GetString());
            Assert.Equal(1, row.GetProperty("note_index").GetInt32());
            Assert.Equal(2, row.GetProperty("phoneme_index").GetInt32());
            Assert.Equal(2400, row.GetProperty("project_tick").GetInt32());
            Assert.Equal(2, row.GetProperty("bar").GetInt32());
            Assert.Equal(2, row.GetProperty("beat").GetInt32());
            Assert.Equal(missing.ErrorException!.Message, row.GetProperty("message").GetString());

            using var second = Read(project, """{"offset":1,"part":0,"track":0}""");
            row = Assert.Single(second.RootElement.GetProperty("errors").EnumerateArray());
            Assert.Equal(failed.ErrorException.Message, row.GetProperty("message").GetString());
            Assert.Equal("Root cause.", row.GetProperty("cause").GetString());
            Assert.Equal(JsonValueKind.Null, second.RootElement.GetProperty("next_offset").ValueKind);
            Assert.False(valid.Error);
            Assert.Equal(3, part.phonemes.Count);
        }

        [Fact]
        public void DistinguishesPendingAndMissingDataFromAnErrorFreePart() {
            var project = Format.Ustx.Create();
            project.tracks.Add(new UTrack("Other"));
            var pending = AddPart(project, 0, 0);
            var stale = AddPhoneme(project, pending, 0, "stale");
            pending.Validate(new ValidateOptions(), project, project.tracks[0]);
            stale.Error = true;
            Assert.False(pending.PhonemesUpToDate);

            var noPhonemes = AddPart(project, 0, 1920);
            noPhonemes.notes.Add(project.CreateNote(60, 0, 480));
            AddPart(project, 0, 3840); // An empty part does not need phonemes.
            var otherTrack = AddPart(project, 1, 0);
            AddPhoneme(project, otherTrack, 0, "a");

            using var firstTrack = Read(project, """{"track":0}""");
            var root = firstTrack.RootElement;
            Assert.Equal(0, root.GetProperty("total_errors").GetInt32());
            Assert.Equal(0, root.GetProperty("checked_parts").GetInt32());
            Assert.Equal(1, root.GetProperty("pending_parts").GetInt32());
            Assert.Equal(1, root.GetProperty("parts_without_phonemes").GetInt32());
            Assert.Empty(root.GetProperty("errors").EnumerateArray());

            using var checkedPart = Read(project, """{"part":3}""");
            Assert.Equal(1, checkedPart.RootElement.GetProperty("checked_parts").GetInt32());
            Assert.Equal(0, checkedPart.RootElement.GetProperty("pending_parts").GetInt32());
            using var mismatch = JsonDocument.Parse("""{"part":3,"track":0}""");
            Assert.Throws<AssistantToolException>(() => InspectPhonemeErrorsTool.Inspect(project, mismatch.RootElement));
        }

        static JsonDocument Read(UProject project, string json) {
            using var args = JsonDocument.Parse(json);
            return JsonDocument.Parse(InspectPhonemeErrorsTool.Inspect(project, args.RootElement).Detail!);
        }

        static UVoicePart AddPart(UProject project, int track, int position) {
            var part = new UVoicePart { trackNo = track, position = position, name = "Verse" };
            project.parts.Add(part);
            return part;
        }

        static UPhoneme AddPhoneme(UProject project, UVoicePart part, int position, string alias) {
            var note = project.CreateNote(60, position, 480);
            note.ExtendedDuration = note.duration;
            note.lyric = "lyric";
            part.notes.Add(note);
            var phoneme = new UPhoneme { Parent = note, index = 2, position = position, rawPhoneme = "original", phoneme = alias };
            part.phonemes.Add(phoneme);
            return phoneme;
        }

        sealed class AliasSinger : USinger {
            public AliasSinger() { found = loaded = true; }
            public override bool TryGetOto(string phoneme, out UOto oto) {
                oto = phoneme == "a" ? UOto.OfDummy("a") : null;
                return oto != null;
            }
        }
    }
}
