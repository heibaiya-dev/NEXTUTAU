using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using OpenUtau.Api;
using OpenUtau.App.ViewModels;
using OpenUtau.Classic;
using OpenUtau.Core;
using OpenUtau.Core.Nu;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.UiTest {
    public class NuSingerWorkflowTest {
        // Both singers have exactly the same alias. Resolving again by the output phoneme
        // instead of the original lyric would select the wrong file for the second language.
        [Phonemizer("Test NU dictionary", "NU test")]
        public sealed class DictionaryPhonemizer : Phonemizer {
            USinger? voice;
            public override void SetSinger(USinger singer) => voice = singer;
            public override void SetUp(Note[][] notes, UProject project, UTrack track) {
                Assert.Same(voice, track.Singer);
                Assert.IsNotType<NuSinger>(voice);
                Assert.All(notes, group => Assert.DoesNotContain(":", group[0].lyric));
            }
            public override Result Process(Note[] notes, Note? prev, Note? next, Note? prevNeighbour, Note? nextNeighbour, Note[] prevs) {
                return new Result { phonemes = [new Phoneme { phoneme = "a" }] };
            }
        }

        static void WaitUntil(Func<bool> condition) => Assert.True(SpinWait.SpinUntil(() => {
            HeadlessUi.Flush();
            return condition();
        }, TimeSpan.FromSeconds(12)));

        [Fact]
        public void PortableSingerInstallsAndRoutesAdjacentLanguagesOnOneTrack() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var document = DocManager.Inst;
            var prefs = Preferences.Default;
            var previous = (prefs.AdditionalSingerPath, prefs.InstallToAdditionalSingersPath, prefs.PreRender);
            var temp = Directory.CreateTempSubdirectory("nu-voices-");
            try {
                prefs.PreRender = false;
                prefs.AdditionalSingerPath = Path.Combine(temp.FullName, "installed");
                prefs.InstallToAdditionalSingersPath = true;
                document.ExecuteCmd(new LoadProjectNotification(Core.Format.Ustx.Create()));
                var source = Path.Combine(temp.FullName, "sources");
                var definition = new NuSingerDefinition { Name = "双语测试", Readme = "中文与日文" };
                string phonemizer = PhonemizerFactory.Get(typeof(DictionaryPhonemizer)).Id;
                foreach (var language in new[] { "zh", "ja" }) {
                    var dir = Directory.CreateDirectory(Path.Combine(source, language)).FullName;
                    File.WriteAllText(Path.Combine(dir, "character.txt"), $"name={language}\nimage=icon.png\n");
                    File.WriteAllBytes(Path.Combine(dir, "icon.png"), Convert.FromBase64String(
                        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII="));
                    File.WriteAllText(Path.Combine(dir, "oto.ini"), $"{language}.wav=a,0,50,-120,30,5\n", Encoding.UTF8);
                    Core.Format.Wave.WriteMono16Wav(Path.Combine(dir, language + ".wav"), new float[16000]);
                    definition.Members.Add(new NuSingerMember { Language = language, SingerId = language, PhonemizerId = phonemizer });
                }
                var originals = new VoicebankLoader(source).SearchAll().ToDictionary(b => b.Id, ClassicSingerLoader.CreateSinger);
                string package = Path.Combine(temp.FullName, "test.nus");
                NuSingerPackage.Export(definition, package, originals, includeBanks: true);
                var setup = new SingerSetupViewModel { ArchiveFilePath = package };
                WaitUntil(() => !setup.IsChecking);
                Assert.True(setup.CanInstall, setup.Warning);
                var install = setup.Install();
                WaitUntil(() => install.IsCompleted);
                Assert.True(install.IsCompletedSuccessfully, install.Exception?.ToString());
                var track = document.Project.tracks[0];
                var singer = Assert.IsType<NuSinger>(SingerManager.Inst.GetSinger("nu:" + definition.Id));
                Assert.Empty(new VoicebankLoader(prefs.AdditionalSingerPath).SearchAll());
                track.Singer = singer;
                track.RendererSettings.renderer = Renderers.WORLDLINE_R;
                var part = new UVoicePart { trackNo = 0, Duration = 1920 };
                string[] lyrics = ["爱", "あ", "ja:愛", "中"];
                for (int i = 0; i < lyrics.Length; ++i) {
                    var note = document.Project.CreateNote(60, i * 480, 480);
                    note.lyric = lyrics[i];
                    part.notes.Add(note);
                }
                document.StartUndoGroup();
                document.ExecuteCmd(new AddPartCommand(document.Project, part));
                document.EndUndoGroup();
                WaitUntil(() => part.PhonemesUpToDate && part.phonemes.Count == lyrics.Length);
                Assert.All(part.phonemes, p => Assert.False(p.Error, p.ErrorException?.ToString()));
                Assert.Equal(new[] { "zh.wav", "ja.wav", "ja.wav", "zh.wav" }, part.phonemes.Select(p => Path.GetFileName(p.oto.File)));
                var phrases = RenderPhrase.FromPart(document.Project, track, part);
                Assert.Equal(new[] { "zh", "ja", "zh" }, phrases.Select(phrase => phrase.singer.Name));
                Assert.Equal(new[] { 1, 2, 1 }, phrases.Select(phrase => phrase.phones.Length));
                Assert.Equal(lyrics, part.notes.Select(n => n.lyric));
                Assert.Same(singer, track.Singer);
                track.BeforeSave();
                Assert.Equal(singer.Id, track.singer);
            } finally {
                document.ExecuteCmd(new LoadProjectNotification(Core.Format.Ustx.Create()));
                (prefs.AdditionalSingerPath, prefs.InstallToAdditionalSingersPath, prefs.PreRender) = previous;
                document.ExecuteCmd(new SingersChangedNotification());
                temp.Delete(true);
            }
        });
    }
}
