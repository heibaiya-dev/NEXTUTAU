using System;
using System.IO;
using OpenUtau.Classic;
using OpenUtau.Core.DiffSinger;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Core {
    [Collection(RenderSingletonCollection.Name)]
    public class DiffSingerAliasTest : IDisposable {
        readonly DirectoryInfo dir = Directory.CreateTempSubdirectory("OpenUtau.Alias.");

        public void Dispose() => dir.Delete(true);

        DiffSingerSinger CreateSinger(string tokens) {
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            var bank = new Voicebank {
                File = Path.Combine(dir.FullName, VoicebankLoader.kCharTxt),
                BasePath = dir.FullName,
            };
            File.WriteAllText(bank.File, "name=alias-test\n");
            File.WriteAllText(Path.Combine(dir.FullName, VoicebankLoader.kDsconfigYaml), "phonemes: tokens.txt\n");
            File.WriteAllText(Path.Combine(dir.FullName, "tokens.txt"), tokens);
            VoicebankLoader.LoadVoicebank(bank);
            return new DiffSingerSinger(bank);
        }

        [Fact]
        public void OffersAcousticTokensForAliasesButNotLyrics() {
            var singer = CreateSinger("SP\nja/K\nja/k\nja/あ\n");
            Assert.Equal(4, singer.GetSuggestions("", true).Count);
            var matches = singer.GetSuggestions("JA/k", true);
            Assert.Equal(2, matches.Count);
            Assert.Equal("ja/K", matches["ja/K"].Alias);
            Assert.Equal("ja/k", matches["ja/k"].Alias);
            Assert.Empty(singer.GetSuggestions("", false));
        }

        [Theory]
        [InlineData("n みG3", "ja/m", "ja/m")]
        [InlineData("n なG3", "ja/n", "ja/n")]
        [InlineData("ja/n", "ja/m", "ja/n")]
        [InlineData("m", "ja/m", "ja/m")]
        [InlineData("m", "ja/n", "ja/m")]
        [InlineData("m", "en/n", "en/n")]
        [InlineData("n みG3", "unknown", "n みG3")]
        public void UsesSupportedTokensWithoutRewritingSavedOverrides(string alias, string raw, string expected) {
            var singer = CreateSinger("SP\nja/m\nja/n\nja/i\nen/n\n");
            var project = Format.Ustx.Create();
            project.timeAxis.BuildSegments(project);
            var track = project.tracks[0];
            track.Singer = singer;
            track.RendererSettings.renderer = Renderers.DIFFSINGER;
            track.RendererSettings.Validate(track);
            var part = new UVoicePart { Duration = 480 };
            var note = project.CreateNote(60, 0, 480);
            part.notes.Add(note);
            var saved = note.GetPhonemeOverride(0);
            saved.phoneme = alias;
            saved.offset = 5;
            saved.blendPhoneme = "ja/n";
            saved.blendWeight = 25;
            part.phonemes.Add(new UPhoneme { Parent = note, rawPhoneme = raw });
            part.phonemes.Add(new UPhoneme { Parent = note, index = 1, rawPhoneme = "ja/i", rawPosition = 60 });

            part.Validate(new ValidateOptions { SkipPhonemizer = true }, project, track);

            var phones = Assert.Single(part.renderPhrases).phones;
            Assert.Equal(expected, phones[0].phoneme);
            Assert.Equal(expected, part.phonemes[0].phonemeMapped);
            Assert.Equal(alias, part.phonemes[0].phoneme);
            Assert.Equal(5, part.phonemes[0].position);
            Assert.Equal("ja/n", phones[0].blendPhoneme);
            Assert.Equal(25, phones[0].blendWeight);
            Assert.Equal("ja/i", phones[1].phoneme);
            Assert.Equal(alias, Assert.Single(note.phonemeOverrides).phoneme);
            if (raw == "unknown") {
                Assert.Throws<Exception>(() => singer.PhonemeTokenize(phones[0].phoneme));
            } else {
                Assert.True(singer.TryPhonemeTokenize(phones[0].phoneme, out _));
            }
        }
    }
}
