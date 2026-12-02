using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace OpenUtau.Core.Assistant.Agents.Tests {
    public class SkillImporterTest {
        [Fact]
        public void ImportsSkillMarkdownAndOnlySafeZipDocumentsWithoutOverwriting() {
            var temp = Directory.CreateTempSubdirectory("nextutau-import-tests-");
            try {
                var registry = new AgentSkillRegistry(Path.Combine(temp.FullName, "skills"));
                var importer = new AgentSkillImporter(registry);
                string markdown = Path.Combine(temp.FullName, "tuning.md");
                File.WriteAllText(markdown, "---\nname: music-task\ndescription: >\n  A short\n  description\n---\n# External skill\nUse only after approval.");
                Assert.Equal("music-task", Assert.Single(importer.ImportFile(markdown).Imported));
                var skill = Assert.Single(registry.GetSkills().Where(s => s.Name == "music-task"));
                Assert.False(skill.Enabled);
                Assert.Equal("A short description", skill.Description);
                registry.SetEnabled(skill.Name, true);
                Assert.Contains("# External skill", registry.ReadEnabled(skill.Name));
                string archive = Path.Combine(temp.FullName, "pack.zip");
                using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create)) {
                    void Write(string item, string text) { using var contents = new StreamWriter(zip.CreateEntry(item).Open()); contents.Write(text); }
                    Write("pack/chorus/SKILL.md", "# Chorus\nSummarize the chorus.");
                    Write("pack/duplicate/SKILL.md", "---\nname: music-task\n---\nDo not replace.");
                    Write("../escape/SKILL.md", "# Must not import");
                    Write("pack/chorus/install.ps1", "# Must not import");
                }
                var result = importer.ImportFile(archive);
                Assert.Equal("chorus", Assert.Single(result.Imported));
                Assert.Equal("music-task", Assert.Single(result.Skipped));
                Assert.Contains("# External skill", registry.ReadEnabled(skill.Name));
                Assert.False(Directory.EnumerateFiles(temp.FullName, "*.ps1", SearchOption.AllDirectories).Any());
                Assert.Throws<InvalidOperationException>(() => registry.ReadEnabled("chorus"));
            } finally { temp.Delete(recursive: true); }
        }

        [Theory]
        [InlineData("file:///C:/source/repo.git")]
        [InlineData("https://token@example.com/skill.git")]
        [InlineData("ssh://example.com/repo.git")]
        public Task GitRefusesNonHttpsAndCredentials(string url) => Assert.ThrowsAsync<ArgumentException>(
            () => new AgentSkillImporter(new AgentSkillRegistry(Path.GetTempPath())).ImportGitAsync(url));
    }
}
