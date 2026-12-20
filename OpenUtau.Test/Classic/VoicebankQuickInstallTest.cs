using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Classic {
    public sealed class VoicebankQuickInstallTest : IDisposable {
        // One silent 16-bit PCM sample at 44.1 kHz.
        static readonly byte[] Wave = Convert.FromBase64String(
            "UklGRiYAAABXQVZFZm10IBAAAAABAAEARKwAAIhYAQACABAAZGF0YQIAAAAAAA==");
        readonly DirectoryInfo temp = Directory.CreateTempSubdirectory("openutau-install-");

        static VoicebankQuickInstallTest() {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        }

        public void Dispose() => temp.Delete(recursive: true);

        string CreateArchive(Encoding names, params (string path, byte[] data)[] entries) {
            var path = Path.Combine(temp.FullName, "bank.zip");
            using var zip = ZipFile.Open(path, ZipArchiveMode.Create, names);
            foreach (var (name, data) in entries) {
                using var stream = zip.CreateEntry(name).Open();
                stream.Write(data);
            }
            return path;
        }

        Voicebank InstallAndLoad(string path, VoicebankAnalysis analysis) {
            Assert.True(analysis.CanInstall);
            var root = Path.Combine(temp.FullName, "Singers");
            var installer = new VoicebankInstaller(root, (_, _) => { },
                analysis.ArchiveEncoding, analysis.TextEncoding);
            installer.Install(path, analysis);
            var files = Directory.EnumerateFiles(root, "character.txt", SearchOption.AllDirectories);
            var bank = new Voicebank {
                BasePath = root,
                File = Assert.Single(files),
            };
            VoicebankLoader.LoadVoicebank(bank);
            return bank;
        }

        [Theory]
        [InlineData(65001, 932, "はるかぜ連続音", "かきくけこ.wav", "き く")]
        [InlineData(936, 65001, "清风中文声库", "春天的歌声.wav", "温柔的春风")]
        public void DetectsFileNamesAndTextIndependently(int namesCodePage, int textCodePage,
            string name, string wav, string alias) {
            var text = Encoding.GetEncoding(textCodePage);
            var path = CreateArchive(Encoding.GetEncoding(namesCodePage),
                ($"{name}/character.txt", text.GetBytes($"name={name}\n")),
                ($"{name}/C4/oto.ini", text.GetBytes($"{wav}={alias},12.5,60,-120,40,10\n")),
                ($"{name}/C4/{wav}", Wave));

            var analysis = VoicebankInstaller.Analyze(path,
                cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(namesCodePage, analysis.ArchiveEncoding.CodePage);
            Assert.Equal(textCodePage, analysis.TextEncoding.CodePage);
            Assert.Equal("utau", analysis.SingerType);
            Assert.Equal(1, analysis.FoundAudio);

            var bank = InstallAndLoad(path, analysis);
            Assert.Equal(name, bank.Name);
            Assert.Equal(textCodePage, bank.TextFileEncoding.CodePage);
            var set = Assert.Single(bank.OtoSets);
            var oto = Assert.Single(set.Otos);
            Assert.True(oto.IsValid);
            Assert.Equal(alias, oto.Alias);
            Assert.Equal(12.5, oto.Offset);
            Assert.Equal(wav, oto.Wav);
            Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(set.File)!, wav)));
        }

        [Fact]
        public void ManualOverridesPreserveYamlAndRespectPerOtoCharset() {
            var sjis = Encoding.GetEncoding(932);
            var path = CreateArchive(sjis,
                ("character.txt", Encoding.UTF8.GetBytes("name=星光测试声库\n")),
                ("character.yaml", Encoding.UTF8.GetBytes("singer_type: diffsinger\n" +
                    "text_file_encoding: gbk\nauthor: Composer\ncustom_tag: ocean\n")),
                ("oto.ini", sjis.GetBytes("#Charset:shift_jis\nあいうえお.wav=う え,0,50,-90,30,5\n")),
                ("あいうえお.wav", Wave));

            var analysis = VoicebankInstaller.Analyze(path, archiveEncoding: sjis,
                textEncoding: Encoding.UTF8, singerType: "utau",
                cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(sjis.CodePage, analysis.ArchiveEncoding.CodePage);
            Assert.Equal(Encoding.UTF8.CodePage, analysis.TextEncoding.CodePage);
            Assert.Equal("utau", analysis.SingerType);
            Assert.Equal(1, analysis.ValidOtos);
            Assert.Equal(0, analysis.InvalidOtos);
            Assert.Equal(1, analysis.FoundAudio);

            var bank = InstallAndLoad(path, analysis);
            Assert.Equal(USingerType.Classic, bank.SingerType);
            Assert.Equal(Encoding.UTF8.CodePage, bank.TextFileEncoding.CodePage);
            Assert.Equal("星光测试声库", bank.Name);
            Assert.Equal("Composer", bank.Author);
            var oto = Assert.Single(Assert.Single(bank.OtoSets).Otos, o => o.IsValid);
            Assert.Equal("う え", oto.Alias);
            var yaml = File.ReadAllText(Path.ChangeExtension(bank.File, ".yaml"));
            var fields = Yaml.DefaultDeserializer.Deserialize<Dictionary<string, string>>(yaml);
            Assert.Equal("ocean", fields["custom_tag"]);
        }

        [Fact]
        public void ResolvesIdenticalSampleNamesRelativeToEachOto() {
            var path = CreateArchive(Encoding.UTF8,
                ("character.txt", "name=Bank"u8.ToArray()),
                ("C4/oto.ini", "a.wav=a C4,0,50,-90,30,5\nbad.wav=bad,wrong,0,0,0,0\n"u8.ToArray()),
                ("C4/a.wav", Wave),
                ("D4/oto.ini", "a.wav=a D4,0,50,-90,30,5\n"u8.ToArray()));

            var analysis = VoicebankInstaller.Analyze(path,
                cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(2, analysis.OtoFiles);
            Assert.Equal(2, analysis.ValidOtos);
            Assert.Equal(1, analysis.InvalidOtos);
            Assert.Equal(2, analysis.ReferencedAudio);
            Assert.Equal(1, analysis.FoundAudio);
            Assert.True(analysis.CanInstall);
        }

        [Theory]
        [InlineData("a.wav=a,0,50,-90,30,5")]
        [InlineData("malformed row")]
        public void RejectsClassicBankWithoutUsableSamples(string oto) {
            var path = CreateArchive(Encoding.UTF8,
                ("character.txt", "name=Bank"u8.ToArray()),
                ("C4/oto.ini", Encoding.UTF8.GetBytes(oto)),
                ("D4/a.wav", Wave));

            var analysis = VoicebankInstaller.Analyze(path,
                cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(0, analysis.FoundAudio);
            Assert.False(analysis.CanInstall);
        }

        [Theory]
        [InlineData("dsconfig.yaml", "diffsinger", USingerType.DiffSinger)]
        [InlineData("enuconfig.yaml", "enunu", USingerType.Enunu)]
        public void InstallsNonUtauBanksWithoutOto(string config, string type, USingerType expected) {
            var path = CreateArchive(Encoding.UTF8,
                ("character.txt", "name=Bank"u8.ToArray()),
                (config, "{}"u8.ToArray()));

            var analysis = VoicebankInstaller.Analyze(path,
                cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(type, analysis.SingerType);
            Assert.Equal(0, analysis.OtoFiles);
            Assert.Equal(expected, InstallAndLoad(path, analysis).SingerType);
        }

        [Fact]
        public void EachSingerGetsItsOwnSettingsAndNestedModelsStayInsideTheSinger() {
            var path = CreateArchive(Encoding.UTF8,
                ("A/CHARACTER.TXT", "name=春天"u8.ToArray()),
                ("A/character.yaml", "text_file_encoding: shift_jis\nauthor: Test\n"u8.ToArray()),
                ("A/C4/OTO.INI", "sample\\春天.wav=春,0,40,-80,30,5\nsample\\春天.wav=天,0,40,-80,30,5"u8.ToArray()),
                ("A/C4/sample/春天.wav", Wave),
                ("B/dsconfig.yaml", "{}"u8.ToArray()),
                ("B/dspitch/dsconfig.yaml", "{}"u8.ToArray()));
            var result = VoicebankInstaller.Analyze(path, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(2, result.BankCount);
            Assert.Equal(2, result.ValidOtos);
            Assert.Equal(1, result.ReferencedAudio);
            Assert.Equal(1, result.FoundAudio);
            var root = Path.Combine(temp.FullName, "singers");
            new VoicebankInstaller(root, (_, _) => { }, result.ArchiveEncoding, result.TextEncoding).Install(path, result);
            var singers = new VoicebankLoader(root).SearchAll();
            var classic = Assert.Single(singers, bank => bank.SingerType == USingerType.Classic);
            Assert.Equal("春天", classic.Name);
            Assert.Equal("Test", classic.Author);
            Assert.Equal(65001, classic.TextFileEncoding.CodePage);
            Assert.Single(singers, bank => bank.SingerType == USingerType.DiffSinger);
            Assert.False(File.Exists(Path.Combine(root, "B", "dspitch", "character.txt")));
        }

        [Fact]
        public void RejectsUnsafeEntriesBeforeWritingAnyFiles() {
            var path = CreateArchive(Encoding.UTF8, ("character.txt", "name=Unsafe"u8.ToArray()),
                ("oto.ini", "a.wav=a"u8.ToArray()), ("a.wav", Wave), ("../other.wav", Wave));
            Assert.Throws<InvalidDataException>(() => VoicebankInstaller.Analyze(path,
                cancellationToken: TestContext.Current.CancellationToken));
            Assert.False(File.Exists(Path.Combine(temp.FullName, "other.wav")));
        }
    }
}
