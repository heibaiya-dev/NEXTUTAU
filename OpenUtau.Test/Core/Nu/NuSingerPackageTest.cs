using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Core.Nu {
    public sealed class NuSingerPackageTest : IDisposable {
        sealed class FolderSinger(string id, string root) : USinger {
            public override string Id => id;
            public override string BasePath => root;
            public override string Location => Path.Combine(root, id);
        }

        readonly DirectoryInfo temp = Directory.CreateTempSubdirectory("openutau-nus-");
        string Root => Path.Combine(temp.FullName, "Singers");
        string Package => Path.Combine(temp.FullName, "voice.nus");
        public void Dispose() => temp.Delete(recursive: true);

        string Write(string name, string content) {
            var path = Path.GetFullPath(name, temp.FullName);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
            return path;
        }

        NuSingerDefinition Definition() => new() {
            Name = "晴空", Author = "虹", Readme = "First line\n第二行",
            Avatar = Write("source/small/picture.png", "avatar"),
            Portrait = Write("source/large/picture.png", "portrait"),
            Members = [
                new() { Language = " ZH_cn ", SingerId = "Classic", PhonemizerId = "js:test/zh.js" },
                new() { Language = "ja", SingerId = "DiffSinger" },
                new() { Language = "ko", SingerId = "Enunu" },
                new() { Language = "en", SingerId = "Classic" },
            ],
        };

        Dictionary<string, USinger> SourceBanks() {
            var root = Path.Combine(temp.FullName, "source");
            var result = new Dictionary<string, USinger>();
            foreach (string id in new[] { "Classic", "DiffSinger", "Enunu" }) {
                Write($"source/{id}/character.txt", "name=" + id);
                result[id] = new FolderSinger(id, root);
            }
            Write("source/Classic/C4/oto.ini", "青.wav=a,0,50,-90,30,5");
            Write("source/Classic/C4/青.wav", "sample");
            Write("source/Classic/C4/青_wav.frq", "frequency");
            Write("source/Classic/nested/character.txt", "name=Separate singer");
            Write("source/Classic/.git/config", "private");
            Write("source/Classic/old.nus", "previous export");
            Write("source/DiffSinger/dsconfig.yaml", "acoustic: models/acoustic.onnx");
            Write("source/DiffSinger/models/acoustic.onnx", "network");
            Write("source/Enunu/enuconfig.yaml", "model_dir: model");
            Write("source/Enunu/model/voice.pth", "weights");
            Write("source/unrelated.txt", "private");
            return result;
        }

        [Fact]
        public void SaveCopiesArtworkAndEditsOnlyThisDefinition() {
            var original = Definition();
            original.Members[0].SingerId = Path.Combine("folder", "Classic");
            var saved = NuSingerPackage.Save(original, Root);
            Assert.Equal(32, saved.Id.Length);
            Assert.Equal(original.Id, saved.Id);
            Assert.Equal(Path.Combine(Root, "NU-" + original.Id), saved.DirectoryPath);
            Assert.NotEqual(original.Avatar, saved.Avatar);
            Assert.Equal("avatar", File.ReadAllText(saved.Avatar));
            Assert.Equal("portrait", File.ReadAllText(saved.Portrait));
            var file = Path.Combine(saved.DirectoryPath, NuSingerPackage.ManifestName);
            var json = JsonNode.Parse(File.ReadAllText(file))!;
            Assert.Equal(1, json["version"]!.GetValue<int>());
            Assert.Null(json["directoryPath"]);
            Assert.StartsWith("assets/", json["avatar"]!.GetValue<string>());
            Assert.Equal("folder/Classic", json["members"]![0]!["singerId"]!.GetValue<string>());

            var note = Write($"Singers/NU-{saved.Id}/notes.txt", "user data");
            saved.Members.Reverse();
            saved.Name = "New name";
            saved.Portrait = "";
            NuSingerPackage.Save(saved, Root);
            var loaded = Assert.Single(NuSingerPackage.LoadInstalled(Root));
            Assert.Equal("New name", loaded.Name);
            Assert.Equal("en", loaded.Members[0].Language);
            Assert.Equal("zh-cn", loaded.Members[^1].Language);
            Assert.Equal(original.Members[0].SingerId, loaded.Members[^1].SingerId);
            Assert.Equal(saved.Avatar, loaded.Avatar);
            Assert.Empty(loaded.Portrait);
            Assert.Equal("user data", File.ReadAllText(note));
        }

        [Fact]
        public void FailedArtworkEditLeavesPreviousFilesAndManifestIntact() {
            var saved = NuSingerPackage.Save(Definition(), Root);
            var assets = Path.Combine(saved.DirectoryPath, "assets");
            var before = Directory.GetFiles(assets).Order().ToArray();
            saved.Name = "Unsaved";
            saved.Avatar = Write("new.png", "new");
            saved.Portrait = "../outside.png";
            Assert.Throws<InvalidDataException>(() => NuSingerPackage.Save(saved, Root));
            Assert.Equal(before, Directory.GetFiles(assets).Order().ToArray());
            var original = Assert.Single(NuSingerPackage.LoadInstalled(Root));
            Assert.Equal("晴空", original.Name);
            Assert.Equal("avatar", File.ReadAllText(original.Avatar));
        }

        [Fact]
        public void EmbeddedBanksSurviveRelocationEditingAndReexportWithoutOriginalSingers() {
            var source = Definition();
            NuSingerPackage.Export(source, Package, SourceBanks(), includeBanks: true);
            Assert.All(source.Members, m => Assert.Empty(m.BankPath));
            var preview = NuSingerPackage.Inspect(Package);
            Assert.Empty(preview.DirectoryPath);
            Assert.Equal("zh-cn", preview.Members[0].Language);
            Assert.All(preview.Members, m => Assert.StartsWith("banks/", m.BankPath));
            Assert.Equal(preview.Members[0].BankPath, preview.Members[3].BankPath);
            using (var zip = ZipFile.OpenRead(Package)) {
                var names = zip.Entries.Select(e => e.FullName).ToList();
                Assert.Equal(3, names.Count(n => n.EndsWith("/character.txt")));
                Assert.DoesNotContain(names, n => n.Contains(".git/") || n.Contains("nested/") ||
                    n.EndsWith(".nus") || n.Contains("unrelated") || n.Contains('\\'));
                using var reader = new StreamReader(zip.GetEntry(NuSingerPackage.ManifestName)!.Open());
                Assert.DoesNotContain(temp.Name, reader.ReadToEnd());
            }

            Directory.Move(Path.Combine(temp.FullName, "source"), Path.Combine(temp.FullName, "retired"));
            var installed = NuSingerPackage.Install(Package, Root);
            Assert.Equal(source.Id, installed.Id);
            Assert.Equal(source.Author, installed.Author);
            Assert.Equal(source.Readme, installed.Readme);
            Assert.Equal("avatar", File.ReadAllText(installed.Avatar));
            Assert.Equal("portrait", File.ReadAllText(installed.Portrait));
            Assert.Equal("js:test/zh.js", installed.Members[0].PhonemizerId);
            Assert.Empty(installed.Members[1].PhonemizerId);
            Assert.All(installed.Members, m => {
                Assert.True(Path.IsPathFullyQualified(m.BankPath));
                Assert.Equal("name=" + m.SingerId, File.ReadAllText(Path.Combine(m.BankPath, "character.txt")));
            });
            string Read(int index, string relative) => File.ReadAllText(Path.Combine(installed.Members[index].BankPath, relative));
            Assert.Equal("sample", Read(0, "C4/青.wav"));
            Assert.Equal("frequency", Read(0, "C4/青_wav.frq"));
            Assert.StartsWith("青.wav", Read(0, "C4/oto.ini"));
            Assert.StartsWith("acoustic:", Read(1, "dsconfig.yaml"));
            Assert.Equal("network", Read(1, "models/acoustic.onnx"));
            Assert.StartsWith("model_dir:", Read(2, "enuconfig.yaml"));
            Assert.Equal("weights", Read(2, "model/voice.pth"));

            installed.Members.RemoveAt(2);
            installed.Members.Reverse();
            installed.Readme += "\nEdited";
            NuSingerPackage.Save(installed, Root);
            var loaded = Assert.Single(NuSingerPackage.LoadInstalled(Root));
            NuSingerPackage.Export(loaded, Package, new Dictionary<string, USinger>(), includeBanks: true);
            var next = NuSingerPackage.Install(Package, Path.Combine(temp.FullName, "NewRoot"));
            Assert.Equal(installed.Readme, next.Readme);
            Assert.Equal("en", next.Members[0].Language);
            Assert.Equal("sample", File.ReadAllText(Path.Combine(next.Members[0].BankPath, "C4/青.wav")));
            using var exported = ZipFile.OpenRead(Package);
            Assert.DoesNotContain(exported.Entries, e => e.FullName.EndsWith(".pth"));
        }

        [Fact]
        public void ReferencesOnlyExportStripsAllBankPathsAndInstallNeverOverwrites() {
            NuSingerPackage.Export(Definition(), Package, SourceBanks(), includeBanks: true);
            var installed = NuSingerPackage.Install(Package, Root);
            var original = installed.Members[0].BankPath;
            NuSingerPackage.Export(installed, Package, new Dictionary<string, USinger>(), includeBanks: false);
            Assert.Equal(original, installed.Members[0].BankPath);
            using (var zip = ZipFile.OpenRead(Package)) {
                Assert.Equal(3, zip.Entries.Count);
                Assert.DoesNotContain(zip.Entries, e => e.FullName.StartsWith("banks/"));
            }
            var copy = NuSingerPackage.Install(Package, Root);
            Assert.NotEqual(installed.Id, copy.Id);
            Assert.All(copy.Members, m => Assert.Empty(m.BankPath));
            Assert.Equal(installed.Members.Select(m => m.SingerId), copy.Members.Select(m => m.SingerId));
            Assert.Equal("avatar", File.ReadAllText(copy.Avatar));
            Assert.Equal("sample", File.ReadAllText(Path.Combine(original, "C4/青.wav")));
            Assert.Equal(2, NuSingerPackage.LoadInstalled(Root).Count());

            var note = Write($"Other/NU-{installed.Id}/personal.txt", "keep");
            var another = NuSingerPackage.Install(Package, Path.Combine(temp.FullName, "Other"));
            Assert.NotEqual(installed.Id, another.Id);
            Assert.Equal("keep", File.ReadAllText(note));
        }

        [Fact]
        public void RejectsDuplicateLanguagesAndRecursiveOrUntrustedSources() {
            var source = Definition();
            var singers = SourceBanks();
            source.Members[1].Language = "zh-CN";
            Assert.Throws<InvalidDataException>(() => NuSingerPackage.Save(source, Root));
            source.Members[1].Language = "ja";
            var inside = Path.Combine(singers["Classic"].Location, "nested.nus");
            Assert.Throws<InvalidDataException>(() => NuSingerPackage.Export(source, inside, singers, true));
            Assert.False(File.Exists(inside));
            source.Members[0].BankPath = singers["DiffSinger"].Location;
            Assert.Throws<InvalidDataException>(() => NuSingerPackage.Export(source, Package, singers, true));
            source.Members[0].BankPath = "";
            source.Members[0].SingerId = "nu:" + source.Id;
            Assert.Throws<InvalidDataException>(() => NuSingerPackage.Save(source, Root));
            source.Members[0].SingerId = "Unavailable";
            Assert.Throws<InvalidDataException>(() => NuSingerPackage.Export(source, Package, singers, true));
            Assert.False(File.Exists(Package));
        }

        static JsonNode Manifest() => JsonNode.Parse($$"""
            {"id":"{{Guid.NewGuid():N}}","name":"Portable","version":1,
             "members":[{"language":"zh","singerId":"Singer","bankPath":"banks/0"}]}
            """)!;

        void MakePackage(JsonNode manifest, Action<ZipArchive> extra = null) {
            using var zip = ZipFile.Open(Package, ZipArchiveMode.Create);
            using (var stream = zip.CreateEntry(NuSingerPackage.ManifestName).Open()) {
                stream.Write(Encoding.UTF8.GetBytes(manifest.ToJsonString()));
            }
            using (var stream = zip.CreateEntry("banks/0/character.txt").Open()) {
                stream.Write("name=Test"u8);
            }
            extra?.Invoke(zip);
        }

        [Theory]
        [InlineData("../escape")]
        [InlineData("banks/0/../escape")]
        [InlineData("banks/0/..\\escape")]
        [InlineData("banks/0/C:/outside")]
        [InlineData("banks/0/aux.txt")]
        [InlineData("banks/0/audio.wav:stream")]
        [InlineData("banks/0/CHARACTER.TXT")]
        [InlineData("banks/1/undeclared")]
        [InlineData("assets/undeclared.png")]
        [InlineData("nu-singer.json")]
        public void RefusesUnsafeDuplicateOrUnlistedEntries(string name) {
            MakePackage(Manifest(), zip => zip.CreateEntry(name));
            Assert.Throws<InvalidDataException>(() => NuSingerPackage.Inspect(Package));
            Assert.Throws<InvalidDataException>(() => NuSingerPackage.Install(Package, Root));
            Assert.False(Directory.Exists(Root));
        }

        [Theory]
        [InlineData("version")]
        [InlineData("missingVersion")]
        [InlineData("missingId")]
        [InlineData("id")]
        [InlineData("avatar")]
        [InlineData("portrait")]
        [InlineData("bankPath")]
        [InlineData("singerId")]
        public void InvalidManifestsAreRejectedAndDoNotBreakLocalScanning(string field) {
            var valid = NuSingerPackage.Save(Definition(), Root);
            var json = Manifest();
            var id = json["id"]!.GetValue<string>();
            var outside = Write("outside/secret.png", "private");
            switch (field) {
                case "version": json["version"] = 999; break;
                case "missingVersion": json.AsObject().Remove("version"); break;
                case "missingId": json.AsObject().Remove("id"); break;
                case "id": json["id"] = "../escape"; break;
                case "avatar": json["avatar"] = outside; break;
                case "portrait": json["portrait"] = "assets/../../outside/secret.png"; break;
                case "bankPath": json["members"]![0]!["bankPath"] = Path.GetDirectoryName(outside); break;
                case "singerId": json["members"]![0]!["singerId"] = "C:\\Private\\Singer"; break;
            }
            Write($"Singers/NU-{id}/{NuSingerPackage.ManifestName}", json.ToJsonString());
            Write($"Singers/NU-{id}/banks/0/character.txt", "name=Test");
            MakePackage(json);
            Assert.Throws<InvalidDataException>(() => NuSingerPackage.Inspect(Package));
            Assert.Throws<InvalidDataException>(() => NuSingerPackage.Install(Package, Root));
            Assert.Equal(valid.Id, Assert.Single(NuSingerPackage.LoadInstalled(Root)).Id);
            Assert.Equal("private", File.ReadAllText(outside));
        }

        [Fact]
        public void MissingLocalMemberCanBeRepairedButIncompletePackagesAreRejected() {
            var json = Manifest();
            var id = json["id"]!.GetValue<string>();
            json["members"]!.AsArray().Add(JsonNode.Parse("""{"language":"ja","singerId":"Other","bankPath":"banks/1"}"""));
            Write($"Singers/NU-{id}/{NuSingerPackage.ManifestName}", json.ToJsonString());
            Write($"Singers/NU-{id}/banks/0/character.txt", "name=Test");
            MakePackage(json);
            Assert.Throws<InvalidDataException>(() => NuSingerPackage.Install(Package, Root));
            var local = Assert.Single(NuSingerPackage.LoadInstalled(Root));
            Assert.Equal(2, local.Members.Count);
            Assert.True(Directory.Exists(local.Members[0].BankPath));
            Assert.Equal(Path.Combine(local.DirectoryPath, "banks", "1"), local.Members[1].BankPath);
            var singers = new Dictionary<string, USinger>();
            Assert.ThrowsAny<IOException>(() => NuSingerPackage.Export(local, Package, singers, true));
            local.Members.RemoveAt(1);
            var repaired = NuSingerPackage.Save(local, Root);
            NuSingerPackage.Export(repaired, Package, singers, true);
            Assert.Single(NuSingerPackage.Inspect(Package).Members);
        }

        [Fact]
        public void RejectsArchiveSymlinks() {
            MakePackage(Manifest(), zip => {
                var link = zip.CreateEntry("banks/0/link");
                link.ExternalAttributes = unchecked((int)0xA1FF0000);
                using var stream = link.Open();
                stream.Write("../../outside"u8);
            });
            Assert.Throws<InvalidDataException>(() => NuSingerPackage.Install(Package, Root));
            Assert.False(Directory.Exists(Root));
        }

        [Fact]
        public void ExportRejectsLocalLinksAndKeepsExistingOutput() {
            var source = Definition();
            var singers = SourceBanks();
            var bank = singers["Classic"].Location;
            var outside = Write("outside/private.txt", "not part of the bank");
            var alias = Path.Combine(temp.FullName, "alias");
            try {
                Directory.CreateSymbolicLink(alias, bank);
                File.CreateSymbolicLink(Path.Combine(bank, "file.txt"), outside);
            } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                Assert.Skip($"Cannot create symbolic links: {e.Message}");
            }
            File.WriteAllText(Package, "previous export");
            Assert.Throws<InvalidDataException>(() => NuSingerPackage.Export(source, Package, singers, true));
            Assert.Equal("previous export", File.ReadAllText(Package));
            var output = Path.Combine(alias, "recursive.nus");
            Assert.Throws<InvalidDataException>(() => NuSingerPackage.Export(source, output, singers, true));
            Assert.False(File.Exists(output));
        }

        [Fact]
        public void CorruptPayloadRollsBackEvenAfterExtractingEarlierFiles() {
            MakePackage(Manifest(), zip => {
                using var data = zip.CreateEntry("banks/0/file.bin", CompressionLevel.NoCompression).Open();
                data.Write("unique-payload"u8);
            });
            var bytes = File.ReadAllBytes(Package);
            int offset = bytes.AsSpan().IndexOf("unique-payload"u8);
            Assert.True(offset >= 0);
            bytes[offset] ^= 1;
            File.WriteAllBytes(Package, bytes);
            Directory.CreateDirectory(Root);
            Assert.Throws<InvalidDataException>(() => NuSingerPackage.Install(Package, Root));
            Assert.Empty(Directory.EnumerateFileSystemEntries(Root));
        }
    }
}
