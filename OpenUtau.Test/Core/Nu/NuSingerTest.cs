using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenUtau.Classic;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Core.Nu {
    public sealed class NuSingerTest {
        sealed class Source : USinger, IDisposable {
            public override string Id { get; }
            public override string Name => Id;
            public override USingerType SingerType { get; }
            public override string DefaultPhonemizer => Id + ".default";
            public override IList<USubbank> Subbanks { get; }
            public override IList<UOto> Otos { get; }
            public int Loads, Frees, Disposals;
            public bool Fail;

            public Source(string id, USingerType type = USingerType.Classic) {
                Id = id;
                SingerType = type;
                Subbanks = new[] { new USubbank(new Subbank { Color = id }) };
                Otos = new[] { UOto.OfDummy(id) };
                found = true;
            }

            public override void EnsureLoaded() {
                Loads++;
                if (Fail) throw new InvalidDataException("Broken bank");
                loaded = true;
            }
            public override void Reload() => EnsureLoaded();
            public override void FreeMemory() { Frees++; loaded = false; }
            public void Dispose() => Disposals++;
            public override bool TryGetOto(string phoneme, out UOto oto) {
                oto = UOto.OfDummy($"{Id}/{phoneme}");
                return true;
            }
            public override bool TryGetMappedOto(string phoneme, int tone, out UOto oto) =>
                TryGetOto($"{phoneme}/{tone}", out oto);
            public override bool TryGetMappedOto(string phoneme, int tone, string color, out UOto oto) =>
                TryGetOto($"{phoneme}/{tone}/{color}", out oto);
            public override Dictionary<string, UOto> GetSuggestions(string text, bool isAlias) =>
                new() { [text + "!"] = Otos[0] };
        }

        static NuSingerDefinition Definition(params string[] languages) => new() {
            Members = languages.Select(code => new NuSingerMember { Language = code, SingerId = code }).ToList(),
        };

        static NuSinger Create(params string[] languages) => new(Definition(languages),
            languages.ToDictionary(code => code, code => (USinger)new Source(code)));

        [Theory]
        [InlineData("愛", "zh")]
        [InlineData("𠮷", "zh")]
        [InlineData("音 [y in]", "zh")]
        [InlineData("明日晴れる", "ja")]
        [InlineData("ｶﾀｶﾅ", "ja")]
        [InlineData("愛してるA4", "ja")]
        [InlineData("사랑해", "ko")]
        [InlineData("Привет", "ru")]
        [InlineData("Україна", "uk")]
        [InlineData("Hello", "en")]
        [InlineData("español", "es")]
        [InlineData("français", "fr")]
        [InlineData("Straße", "de")]
        [InlineData("città", "it")]
        [InlineData("coração", "pt")]
        [InlineData("tiếng Việt", "vi")]
        [InlineData("รัก", "th")]
        [InlineData("العربية", "ar")]
        [InlineData("αγάπη", "el")]
        [InlineData("नमस्ते", "hi")]
        [InlineData("łódź", "pl")]
        [InlineData("ışık", "tr")]
        [InlineData("+2", "ko")]
        [InlineData("", "ko")]
        public void DetectsScriptsAndPreservesOriginalLyrics(string lyric, string language) {
            using var singer = Create("ko", "en", "zh", "ja", "ru", "uk", "es", "fr", "de", "it", "pt", "vi", "th",
                "ar", "el", "hi", "pl", "tr");
            var route = singer.Resolve(lyric);
            Assert.Equal(language, route.Member.Language);
            Assert.Equal(language, route.Singer.Id);
            Assert.Equal(lyric, route.Lyric);
        }

        [Fact]
        public void ExplicitPrefixWinsOnlyWhenConfigured() {
            using var singer = Create("en-US", "zh-Hant", "ja", "zh", "fr");
            Assert.Equal("zh", singer.Resolve("愛").Singer.Id);
            Assert.Equal("en-US", singer.Resolve("love").Singer.Id);
            Assert.Equal("ja", singer.Resolve("ja:愛").Singer.Id);
            Assert.Equal("zh-Hant", singer.Resolve("ZH_hant：歌").Singer.Id);
            var route = singer.Resolve("FR: love [a]");
            Assert.Same(singer.Definition.Members[4], route.Member);
            Assert.Equal("love [a]", route.Lyric);
            Assert.Equal("es: amor ", singer.Resolve("es: amor ").Lyric);
            Assert.Equal("a:b", singer.Resolve("a:b").Lyric);
        }

        [Fact]
        public void SharedSourcesLoadOnceAndRemainOwnedByManager() {
            var def = Definition("zh", "ja", "en");
            def.Members[1].SingerId = "zh";
            def.Members[0].PhonemizerId = "mandarin";
            var zh = new Source("zh");
            var en = new Source("en");
            using var singer = new NuSinger(def, new Dictionary<string, USinger> { ["zh"] = zh, ["en"] = en });
            Assert.Equal("nu:" + def.Id, singer.Id);
            Assert.True(singer.Found);
            Assert.False(singer.Loaded);
            singer.EnsureLoaded();
            singer.EnsureLoaded();
            Assert.True(singer.Loaded);
            Assert.Equal("mandarin", singer.DefaultPhonemizer);
            Assert.Equal(1, zh.Loads);
            Assert.Equal(new USinger[] { zh, en }, singer.Sources);
            Assert.Same(zh, singer.Resolve("あ").Singer);
            Assert.Equal(new[] { "zh", "en" }, singer.Subbanks.Select(s => s.Color));
            Assert.Equal(new[] { "zh", "en" }, singer.Otos.Select(o => o.Alias));
            Assert.True(singer.TryGetOto("love", out var raw));
            Assert.Equal("en/love", raw.Alias);
            Assert.True(singer.TryGetMappedOto("zh:ai", 60, out var mapped));
            Assert.Equal("zh/ai/60", mapped.Alias);
            Assert.True(singer.TryGetMappedOto("ja:a", 64, "Soft", out var colored));
            Assert.Equal("zh/a/64/Soft", colored.Alias);
            Assert.Same(zh.Otos[0], singer.GetSuggestions("ja:a", false)["ja:a!"]);
            singer.FreeMemory();
            Assert.False(singer.Loaded);
            singer.EnsureLoaded();
            singer.Dispose();
            Assert.Equal(0, zh.Frees + en.Frees + zh.Disposals + en.Disposals);
        }

        [Fact]
        public void MissingAndBrokenMembersDoNotCrossRouteOrDisableWorkingLanguages() {
            var def = Definition("zh", "ja", "en", "fr");
            def.Members[3].BankPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            var ja = new Source("ja") { Fail = true };
            var en = new Source("en", USingerType.DiffSinger);
            var fr = new Source("fr");
            using var singer = new NuSinger(def, new Dictionary<string, USinger> {
                ["ja"] = ja, ["en"] = en, ["fr"] = fr,
            });
            singer.EnsureLoaded();
            Assert.True(singer.Loaded);
            Assert.Equal(USingerType.DiffSinger, singer.SingerType);
            Assert.Equal("en.default", singer.DefaultPhonemizer);
            Assert.False(singer.Resolve("愛").Singer.Found);
            Assert.False(singer.Resolve("zh:love").Singer.Found);
            Assert.False(singer.Resolve("あ").Singer.Loaded);
            Assert.False(singer.Resolve("fr:love").Singer.Found);
            Assert.Equal(0, fr.Loads);
            Assert.Same(en, singer.Resolve("love").Singer);
            Assert.Equal("en", Assert.Single(singer.Subbanks).Color);
            Assert.Equal("en", Assert.Single(singer.Otos).Alias);
            Assert.False(singer.TryGetOto("zh:love", out _));
            Assert.Contains(singer.Errors, e => e.Contains("zh") && e.Contains("not found"));
            Assert.Contains(singer.Errors, e => e.Contains("ja") && e.Contains("Broken bank"));
            Assert.Contains(singer.Errors, e => e.Contains(def.Members[3].BankPath));
            ja.Fail = false;
            singer.Reload();
            Assert.True(singer.Resolve("あ").Singer.Loaded);
            Assert.DoesNotContain(singer.Errors, e => e.Contains("Broken bank"));
        }

        [Fact]
        public void EmptyDefinitionIsUnavailableAndSafeToQuery() {
            using var singer = Create();
            singer.EnsureLoaded();
            Assert.False(singer.Found);
            Assert.False(singer.Loaded);
            Assert.NotEmpty(singer.Errors);
            Assert.Empty(singer.Sources);
            Assert.Empty(singer.Subbanks);
            Assert.False(singer.Resolve("Love").Singer.Found);
        }

        [Fact]
        public void EmbeddedBankHasStablePrivateIdentityAcrossReloadsAndOwnsItsResources() {
            var root = Directory.CreateTempSubdirectory("nu-singer-test-");
            try {
                var directory = root.CreateSubdirectory("banks/0");
                File.WriteAllText(Path.Combine(directory.FullName, "character.txt"), "name=Embedded");
                var def = Definition("ja", "en");
                def.DirectoryPath = root.FullName;
                def.Name = "Demo";
                def.Author = "Author";
                def.Readme = "Notes";
                def.Avatar = Path.Combine(root.FullName, "avatar.png");
                def.Portrait = Path.Combine(root.FullName, "portrait.png");
                File.WriteAllBytes(def.Avatar, new byte[] { 1, 2 });
                File.WriteAllBytes(def.Portrait, new byte[] { 3, 4 });
                def.Members[0].BankPath = directory.FullName;
                def.Members[1].BankPath = directory.FullName + Path.DirectorySeparatorChar;
                var local = new Source("ja");
                using var singer = new NuSinger(def, new Dictionary<string, USinger> { ["ja"] = local });
                var bank = Assert.IsType<ClassicSinger>(Assert.Single(singer.Sources));
                var id = bank.Id;
                Assert.Contains(def.Id, id);
                Assert.NotEqual(singer.Id, id);
                Assert.Same(bank, singer.Resolve("あ").Singer);
                Assert.Same(bank, singer.Resolve("love").Singer);
                singer.EnsureLoaded();
                Assert.True(singer.Loaded);
                Assert.Equal("Demo", singer.Name);
                Assert.Equal("Author", singer.Author);
                Assert.Equal("Notes", singer.OtherInfo);
                Assert.Equal(new byte[] { 1, 2 }, singer.AvatarData);
                Assert.Equal(new byte[] { 3, 4 }, singer.LoadPortrait());
                Assert.Equal(id, bank.Id);
                bank.Reload();
                Assert.Equal(id, bank.Id);
                singer.FreeMemory();
                Assert.False(bank.Loaded);
                singer.EnsureLoaded();
                Assert.True(bank.Loaded);
                singer.Dispose();
                Assert.False(bank.Loaded);
                Assert.Equal(0, local.Loads + local.Disposals + local.Frees);
            } finally {
                root.Delete(recursive: true);
            }
        }
    }
}
