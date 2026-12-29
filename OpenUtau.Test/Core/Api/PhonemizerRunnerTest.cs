using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Api;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Core.Api {
    [Collection(RenderSingletonCollection.Name)]
    public class PhonemizerRunnerTest {
        sealed class TestPhonemizer : Phonemizer {
            public readonly List<string> Calls = new();
            public bool FailSetup;
            public override void SetSinger(USinger singer) {
                if (FailSetup) throw new InvalidOperationException("setup");
            }
            public override Result Process(Note[] notes, Note? prev, Note? next,
                    Note? prevNeighbour, Note? nextNeighbour, Note[] prevs) {
                string lyric = notes[0].lyric;
                Calls.Add(lyric);
                if (lyric == "silent") return default;
                return new Result {
                    phonemes = [new Phoneme { phoneme = lyric, position = lyric == "b" ? -20 : 0 }],
                };
            }
        }

        [Fact]
        public void ReversePassPreservesOrderEmptyGroupsErrorsAndExtenderPushback() {
            static Phonemizer.Note Note(string lyric, int position) =>
                new() { lyric = lyric, position = position, duration = 90 };
            var project = new UProject();
            var p = new TestPhonemizer();
            var broken = new TestPhonemizer { FailSetup = true };
            var request = new PhonemizerRequest {
                part = new UVoicePart(), singer = new USinger(), timeAxis = project.timeAxis,
                memberTrack = project.tracks[0], phonemizers = [p, broken],
                noteIndexes = [0, 2, 3, 4, 5], notePhonemizerIndices = [0, 0, 0, 1, 0],
                notes = [[Note("a", 100), Note("+", 190)], [Note("b", 280)],
                    [Note("silent", 370)], [Note("x", 460)], [Note("c", 550)]],
            };

            var response = PhonemizerRunner.Phonemize(request);

            Assert.Equal(new[] { "c", "silent", "b", "a" }, p.Calls);
            Assert.Empty(broken.Calls);
            Assert.Same(request.noteIndexes, response.noteIndexes);
            Assert.Empty(response.phonemes[2]);
            Assert.Same(broken.SetUpException, Assert.Single(response.phonemes[3]).error);
            var phones = response.phonemes.SelectMany(group => group).ToArray();
            Assert.Equal(new[] { "a", "b", "error", "c" }, phones.Select(x => x.phoneme));
            Assert.Equal(new[] { 100, 260, 460, 550 }, phones.Select(x => x.position));
            Assert.Equal(90, request.notes[0][0].duration);
            Assert.Equal(70, request.notes[0][1].duration);
            Assert.Equal(90, request.notes[1][0].duration);
        }

        [Fact]
        public void LateResponseCannotReplacePendingPhonemesForTheCurrentNotes() {
            var project = new UProject();
            var part = new UVoicePart { Duration = 480 };
            part.notes.Add(project.CreateNote(60, 0, 480));
            part.Validate(new ValidateOptions { SkipPhoneme = true }, project, project.tracks[0]);
            long timestamp = part.NotesTimestampForExtension;
            Assert.True(part.SetPhonemizerResponse(new PhonemizerResponse {
                part = part, timestamp = timestamp, noteIndexes = [0], phonemes = [[new() { phoneme = "a" }]],
            }));
            Assert.False(part.SetPhonemizerResponse(new PhonemizerResponse { part = part, timestamp = timestamp - 1 }));
            part.Validate(new ValidateOptions { SkipPhonemizer = true }, project, project.tracks[0]);
            Assert.True(part.PhonemesUpToDate);
            Assert.Equal("a", Assert.Single(part.phonemes).rawPhoneme);
        }

        [Fact]
        public void AppliesSparseGroupsAndDeduplicatesIndexesOnlyWithinEachNote() {
            var project = new UProject();
            project.RegisterExpression(new UExpressionDescriptor("velocity", "vel", 0, 200, 100));
            var part = new UVoicePart { position = 480, Duration = 1200 };
            var notes = new[] { 0, 120, 180, 360, 480 }.Select(tick => project.CreateNote(60, tick, 120)).ToArray();
            notes[1].lyric = "+";
            notes[1].phonemizerExpressions.Add(new UExpression("vel"));
            notes[3].phonemeIndexes = [9];
            part.notes.UnionWith(notes);
            part.Validate(new ValidateOptions { SkipPhoneme = true }, project, project.tracks[0]);
            Assert.Same(notes[0], notes[1].Extends);
            Assert.True(notes[2].OverlapError);
            part.SetPhonemizerResponse(new PhonemizerResponse {
                part = part, timestamp = part.NotesTimestampForExtension, noteIndexes = [0, 3, 4],
                phonemes = [[
                    new() { phoneme = "a", position = 470, index = 4,
                        expressions = [new() { abbr = "vel", value = 85 }] },
                    new() { phoneme = "b", position = 500, index = 1 },
                    new() { phoneme = "duplicate", position = 510, index = 4 },
                ], [], [new() { phoneme = "c", position = 960, index = 4 }]],
            });
            var previous = DocManager.Inst.CommandSink;
            var notifications = new List<UCommand>();
            try {
                DocManager.Inst.CommandSink = notifications.Add;
                part.Validate(new ValidateOptions { SkipPhonemizer = true }, project, project.tracks[0]);
            } finally {
                DocManager.Inst.CommandSink = previous;
            }

            Assert.IsType<ArgumentException>(Assert.IsType<ErrorMessageNotification>(Assert.Single(notifications)).e);
            Assert.Equal(new[] { "a", "b", "c" }, part.phonemes.Select(p => p.rawPhoneme));
            Assert.Equal(new[] { -10, 20, 480 }, part.phonemes.Select(p => p.rawPosition));
            Assert.Equal(new[] { notes[0], notes[0], notes[4] }, part.phonemes.Select(p => p.Parent));
            Assert.Equal(new[] { 1, 4 }, notes[0].phonemeIndexes);
            Assert.Equal(new[] { 4 }, notes[4].phonemeIndexes);
            Assert.Empty(notes[3].phonemeIndexes);
            Assert.Empty(notes[1].phonemizerExpressions);
            var expression = Assert.Single(notes[0].phonemizerExpressions);
            Assert.Equal(4, expression.index);
            Assert.Equal(85, expression.value);
        }

        [Theory]
        [InlineData("  read  ", "read", null)]
        [InlineData("read [ r iy d ]", "read", "r iy d")]
        [InlineData("read [", "read [", null)]
        public void RetainsLyricsAndOptionalPhoneticHints(string input, string lyric, string hint) {
            var project = new UProject();
            var note = project.CreateNote(60, 0, 240);
            note.lyric = input;
            var converted = note.ToPhonemizerNote(project.tracks[0], new UVoicePart());
            Assert.Equal(lyric, converted.lyric);
            Assert.Equal(hint, converted.phoneticHint);
        }
    }
}
