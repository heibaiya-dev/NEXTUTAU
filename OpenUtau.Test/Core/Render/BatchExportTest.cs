using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using NAudio.Wave;
using OpenUtau.Classic;
using OpenUtau.Core.DiffSinger;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.Core {
    [Collection(RenderSingletonCollection.Name)]
    public sealed class BatchExportTest : IDisposable {
        readonly DirectoryInfo root = Directory.CreateTempSubdirectory("nextutau-batch-export-");
        readonly ConcurrentQueue<UCommand> commands = new();
        readonly Action<UCommand> previousSink = DocManager.Inst.CommandSink;
        readonly bool previousSkipMuted = Preferences.Default.SkipRenderingMutedTracks;

        public BatchExportTest() {
            DocManager.Inst.CommandSink = commands.Enqueue;
        }

        public void Dispose() {
            DocManager.Inst.CommandSink = previousSink;
            Preferences.Default.SkipRenderingMutedTracks = previousSkipMuted;
            root.Delete(true);
        }

        string FileInBatch(string name) => Path.Combine(root.FullName, $"mix_{name}.wav");
        string Prefix => Path.Combine(root.FullName, "mix.wav");

        static UProject Song(params string[] names) {
            var project = Format.Ustx.Create();
            project.tracks.Clear();
            for (int i = 0; i < names.Length; ++i) {
                var track = new UTrack(names[i]) { TrackNo = i };
                track.RendererSettings.Renderer = SineRenderer.Instance;
                project.tracks.Add(track);
                var part = new UVoicePart { trackNo = i };
                part.notes.Add(project.CreateNote(60 + i, 0, i == 0 ? 480 : 960 + 60 * (i - 1)));
                part.renderPhrases.Add(Assert.Single(RenderPhrase.FromPart(project, track, part)));
                project.parts.Add(part);
            }
            return project;
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task StemsMatchDistinctReferenceAudioEvenWithHolesAndReservedSuffixes(bool selection) {
            string[] names = ["A/B", "A:B", "A_B_01", "A_B_01_01", "Solo", "Solo", "Lead", "lead", "Vox", "Vox", "Solo"];
            string[] expected = ["A_B_00", "A_B_01_02", "A_B_01", "A_B_01_01", "", "", "Lead_06", "lead_07", "Vox_08", "Vox_09", "Solo"];
            var project = Song(names);
            project.tracks[4].Muted = true;
            project.parts.RemoveAt(5); // No voice part: the renderer leaves a hole at the original track index.
            Preferences.Default.SkipRenderingMutedTracks = selection;
            var reference = Song(Enumerable.Range(0, names.Length).Select(i => $"ref{i}").ToArray());
            int start = selection ? 120 : 0, end = selection ? 360 : -1;
            var control = Path.Combine(root.FullName, "reference", "mix.wav");
            Assert.True(await PlaybackManager.Inst.RenderToFiles(reference, control, start, end));

            // Only the prefix exists: it is neither a destination nor a reason to prompt.
            File.WriteAllText(Prefix, "untouched");
            Assert.True(await PlaybackManager.Inst.RenderToFiles(project, Prefix, start, end, _ => Task.FromResult(false)));
            Assert.Equal("untouched", File.ReadAllText(Prefix));
            Assert.Equal(names, project.tracks.Select(t => t.TrackName));
            Assert.DoesNotContain(commands, c => c is ErrorMessageNotification);
            Assert.Equal(expected.Count(s => s.Length > 0), root.GetFiles("mix_*.wav").Length);
            var distinct = new HashSet<string>();
            for (int i = 0; i < names.Length; ++i) {
                if (expected[i].Length == 0) continue;
                string file = FileInBatch(expected[i]);
                byte[] referenceBytes = File.ReadAllBytes(Path.Combine(root.FullName, "reference", $"mix_ref{i}.wav"));
                Assert.True(File.ReadAllBytes(file).AsSpan().SequenceEqual(referenceBytes), $"Wrong audio for track {i}: {file}");
                using var wave = new WaveFileReader(file);
                Assert.Equal(1, wave.WaveFormat.Channels);
                Assert.Equal(16, wave.WaveFormat.BitsPerSample);
                if (selection) Assert.Equal(22050L, wave.Length); // 250 ms, mono PCM16 at 44100 Hz.
                var pcm = new byte[4096];
                Assert.Equal(pcm.Length, wave.Read(pcm, 0, pcm.Length));
                Assert.Contains(pcm, b => b != 0);
                Assert.True(distinct.Add(Convert.ToBase64String(pcm)), $"Duplicate PCM for track {i}");
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ExistingDestinationsAreConfirmedTogetherBeforeAnyWrite(bool accept) {
            var project = Song("New", "A/B", "A:B");
            string[] existing = [FileInBatch("A_B_01"), FileInBatch("A_B_02")];
            foreach (var file in existing) File.WriteAllText(file, "original");
            var prompts = new List<string[]>();
            bool wroteBeforeConfirmation = false;
            var result = await PlaybackManager.Inst.RenderToFiles(project, Prefix, confirmOverwrite: paths => {
                prompts.Add(paths);
                wroteBeforeConfirmation = File.Exists(FileInBatch("New"));
                project.tracks[1].TrackName = "RenamedWhileConfirming";
                return Task.FromResult(accept);
            });
            Assert.Equal(accept, result);
            Assert.False(wroteBeforeConfirmation);
            Assert.Equal(existing, Assert.Single(prompts));
            Assert.Equal(accept, File.Exists(FileInBatch("New")));
            Assert.False(File.Exists(FileInBatch("RenamedWhileConfirming")));
            Assert.All(existing, file => {
                if (accept) {
                    using var wave = new WaveFileReader(file);
                    Assert.True(wave.Length > 0);
                } else {
                    Assert.Equal("original", File.ReadAllText(file));
                }
            });
            Assert.DoesNotContain(commands, c => c is ErrorMessageNotification);
        }

        [Fact]
        public async Task FailedWriteNamesTheActualDestinationAndStopsTheBatch() {
            var project = Song("A/B", "A:B", "Later");
            var blocked = FileInBatch("A_B_01");
            Directory.CreateDirectory(blocked);
            Assert.False(await PlaybackManager.Inst.RenderToFiles(project, Prefix));
            Assert.True(File.Exists(FileInBatch("A_B_00")));
            Assert.False(File.Exists(FileInBatch("Later")));
            var notification = Assert.Single(commands.OfType<ErrorMessageNotification>());
            var error = Assert.IsType<MessageCustomizableException>(notification.e);
            Assert.Contains(blocked, error.TranslatableMessage);
            var progress = commands.OfType<ProgressBarNotification>().Select(p => p.Info);
            Assert.Contains($"Failed to export {blocked}.", progress);
            Assert.DoesNotContain($"Exported to {blocked}.", progress);
        }

        [Theory]
        [InlineData(".ust")]
        [InlineData(".ds")]
        public void PartFilesKeepTheOriginalVoicePartAndIndex(string extension) {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            var project = Format.Ustx.Create();
            var track = project.tracks[0];
            if (extension == ".ds") {
                // A local token list is enough for script export; no model or inference is needed.
                var dir = root.CreateSubdirectory("bank").FullName;
                var bank = new Voicebank { File = Path.Combine(dir, VoicebankLoader.kCharTxt), BasePath = dir };
                File.WriteAllText(bank.File, "name=batch-test\n");
                File.WriteAllText(Path.Combine(dir, VoicebankLoader.kDsconfigYaml), "phonemes: tokens.txt\n");
                File.WriteAllText(Path.Combine(dir, "tokens.txt"), "SP\na\n");
                VoicebankLoader.LoadVoicebank(bank);
                track.Singer = new DiffSingerSinger(bank);
                track.RendererSettings.renderer = Renderers.DIFFSINGER;
                track.RendererSettings.Validate(track);
            }
            string[] names = ["A/B", "A:B", "A_B_02", "Lead", "lead", "Vox", "Vox"];
            string[] expected = ["A_B_00", "A_B_02_01", "A_B_02", "Lead_04", "lead_05", "Vox_06", "Vox_07"];
            try {
                for (int i = 0; i < names.Length; ++i) {
                    if (i == 1) project.parts.Add(new UWavePart { name = "A_B_02" });
                    var part = new UVoicePart { name = names[i], Duration = 480 };
                    project.parts.Add(part);
                    var note = project.CreateNote(60 + i, 0, 480);
                    note.lyric = $"lyric{i}";
                    part.notes.Add(note);
                    if (extension == ".ds") {
                        part.phonemes.Add(new UPhoneme { Parent = note, rawPhoneme = "a" });
                        part.Validate(new ValidateOptions { SkipPhonemizer = true }, project, track);
                    }
                }
                var outputs = PathManager.GetPartSavePaths(project, Path.ChangeExtension(Prefix, extension), extension);
                foreach (var (part, file) in outputs) {
                    if (extension == ".ust") Ust.SavePart(project, part, file);
                    else DiffSingerScript.SavePart(project, part, file, new DsScriptExportOptions { exportPitch = false });
                }
                Assert.Equal(names, project.parts.OfType<UVoicePart>().Select(p => p.DisplayName));
                Assert.Equal(names.Length, root.GetFiles("*" + extension).Length);
                for (int i = 0; i < names.Length; ++i) {
                    string file = Path.Combine(root.FullName, $"mix_{expected[i]}{extension}");
                    Assert.Contains($"lyric{i}", File.ReadAllText(file, extension == ".ust" ? Encoding.GetEncoding("shift_jis") : Encoding.UTF8));
                }
            } finally {
                foreach (var part in project.parts.OfType<UVoicePart>()) Pipeline.DocumentSnapshotStore.Inst.RemovePart(part.Id);
            }
        }
    }
}
