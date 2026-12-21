using System;
using System.Collections;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Resources;
using OpenUtau.Api;
using OpenUtau.Core.Vogen;
using Xunit;

namespace OpenUtau.Core.G2p {
    public class ExternalModelTest {
        [Fact]
        public void CoreEmbedsTextDictionariesAndOnlyTheBundledHeliosJoinModel() {
            var assembly = typeof(G2pPack).Assembly;
            var names = assembly.GetManifestResourceNames();
            var model = Assert.Single(names, name => name.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase));
            Assert.Equal("Helios.Join.onnx", model);
            using var embedded = assembly.GetManifestResourceStream(model);
            Assert.NotNull(embedded);
            Assert.True(embedded.Length > 0);
            Assert.DoesNotContain("OpenUtau.Core.Analysis.Crepe.Resources.resources", names);
            Assert.DoesNotContain("OpenUtau.Core.Classic.Data.Resources.resources", names);
            Assert.DoesNotContain("OpenUtau.Core.G2p.Data.Resources.resources", names);
            using var vogen = new ResourceReader(assembly.GetManifestResourceStream("OpenUtau.Core.Vogen.Data.VogenRes.resources"));
            Assert.Equal("yue", Assert.Single(vogen.Cast<DictionaryEntry>()).Key);

            const string japanese = "G2p.Dictionary.g2p-ja-mono.zip";
            var expected = ModelCatalog.All.Where(asset => asset.Id.StartsWith("G2p/Data/", StringComparison.Ordinal))
                .Select(asset => $"G2p.Dictionary.{Path.GetFileName(asset.Id)}").Append(japanese);
            var archives = names.Where(name => name.StartsWith("G2p.Dictionary.", StringComparison.Ordinal)).ToArray();
            Assert.Equal(expected.Order(), archives.Order());
            foreach (string name in archives) {
                using var zip = new ZipArchive(assembly.GetManifestResourceStream(name), ZipArchiveMode.Read);
                string[] files = name == japanese
                    ? ["hiragana.txt", "katakana.txt", "phones.txt", "romaji.txt", "special.txt"]
                    : ["dict.txt", "phones.txt"];
                Assert.Equal(files, zip.Entries.Select(entry => entry.FullName).Order(StringComparer.Ordinal));
            }
        }

        // Simulate the first miss without touching the process-wide store or other tests' fixtures.
        private sealed class RetryArpabet : ArpabetG2p {
            public int Attempts { get; private set; }
            public bool SessionLoaded => Session != null;
            public RetryArpabet() => PredCache = new();

            protected override string[] Predict(string grapheme) {
                if (++Attempts == 1) {
                    throw new ModelAssetMissingException("G2p/Data/g2p-arpabet.zip");
                }
                return base.Predict(grapheme);
            }
        }

        [Fact]
        public void AFailedPredictionDoesNotPoisonTheDictionaryOrTheNextAttempt() {
            var pack = new RetryArpabet();
            Assert.Equal("v ow k ah l", string.Join(' ', pack.Query("vocal")));
            Assert.Equal(0, pack.Attempts);
            Assert.False(pack.SessionLoaded);
            Assert.Throws<ModelAssetMissingException>(() => pack.Query("voooo"));
            Assert.False(pack.SessionLoaded);
            Assert.Equal("v ow k ah l", string.Join(' ', pack.Query("vocal")));
            Assert.Equal("v uw ow", string.Join(' ', pack.Query("voooo")));
            Assert.True(pack.SessionLoaded);
            Assert.Equal("v uw ow", string.Join(' ', pack.Query("voooo")));
            Assert.Equal(2, pack.Attempts);
        }

        private sealed class MandarinProbe : VogenMandarinPhonemizer {
            public bool HasSession => G2p != null || Prosody != null;
        }

        [Fact]
        public void EmptyVogenTracksDoNotRequireModels() {
            var phonemizer = new MandarinProbe();
            phonemizer.SetUp(Array.Empty<Phonemizer.Note[]>(), null, null);
            Assert.False(phonemizer.HasSession);
        }
    }
}
