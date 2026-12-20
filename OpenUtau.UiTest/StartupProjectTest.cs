using System;
using System.IO;
using System.Threading.Tasks;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using Xunit;

namespace OpenUtau.UiTest {
    public class StartupProjectTest {
        [Fact]
        public async Task StartupParsesOnceWithoutReplacingTheCurrentDocument() {
            var dir = Directory.CreateTempSubdirectory("nextutau-load-");
            var path = Path.Combine(dir.FullName, "demo.ustx");
            try {
                File.WriteAllText(path, "ustx_version: \"0.6\"\nname: 练习曲\ntracks:\n- track_name: Voice\nvoice_parts: []\nwave_parts: []\n");
                var complete = await MainWindowViewModel.PrepareStartupProject(["editor", path], "")!;
                Assert.NotNull(complete);
                File.Delete(path);
                HeadlessUi.Run(() => {
                    MainWindowTest.InitCore();
                    var previous = DocManager.Inst.Project;
                    var project = complete();
                    Assert.Equal("练习曲", project.name);
                    Assert.Equal("Voice", Assert.Single(project.tracks).TrackName);
                    Assert.Equal(Ustx.kUstxVersion, project.ustxVersion);
                    Assert.Equal(path, project.FilePath);
                    Assert.True(project.Saved);
                    Assert.Same(previous, DocManager.Inst.Project);
                });
            } finally {
                File.Delete(path);
                dir.Delete();
            }
        }

        [Fact]
        public async Task RecoveryAndOtherFormatsKeepTheirOwnLoaders() {
            Assert.Null(MainWindowViewModel.PrepareStartupProject(["editor", "test.ustx"], "recovery.ustx"));
            Assert.Null(MainWindowViewModel.PrepareStartupProject(["editor", "notes.mid"], null));
            Assert.Null(MainWindowViewModel.PrepareStartupProject(["editor"], null));
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".ustx");
            try {
                File.WriteAllText(path, "[#SETTING]\nTempo=120");
                Assert.Null(await MainWindowViewModel.PrepareStartupProject(["editor", path], "")!);
                File.WriteAllText(path, "ustx_version: \"0.6\"\nvoice_parts: [");
                await Assert.ThrowsAnyAsync<YamlDotNet.Core.YamlException>(() =>
                    MainWindowViewModel.PrepareStartupProject(["editor", path], "")!);
            } finally {
                File.Delete(path);
            }
        }
    }
}
