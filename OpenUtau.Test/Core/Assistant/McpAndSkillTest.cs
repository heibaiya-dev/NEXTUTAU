using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Assistant.Extensions;
using Xunit;

namespace OpenUtau.Core.Assistant.Agents.Tests {
    public class McpAndSkillTest {
        [Theory]
        [InlineData(AgentMcpTransport.Stdio)]
        [InlineData(AgentMcpTransport.Http)]
        public async Task McpDiscoversPagesAndCallsOnlyAnEnabledLocalFixture(AgentMcpTransport transport) {
            string fixture = Path.Combine(AppContext.BaseDirectory, "Core", "Assistant", "Fixtures", "mcp-echo.mjs");
            Assert.True(File.Exists(fixture));
            Process? httpServer = null;
            var folder = Directory.CreateTempSubdirectory("nextutau-mcp-");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var ct = timeout.Token;
            try {
                try {
                    var check = new ProcessStartInfo("node", "--version") { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
                    using var node = Process.Start(check)!;
                    await node.WaitForExitAsync(ct);
                    Assert.Equal(0, node.ExitCode);
                } catch (Win32Exception) { Assert.Skip("Node.js is required for the local MCP fixture."); }
                var server = new AgentMcpServer { Name = "Local test only", Enabled = true, Transport = transport };
                if (transport == AgentMcpTransport.Http) {
                    var start = new ProcessStartInfo("node") { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true };
                    start.ArgumentList.Add(fixture); start.ArgumentList.Add("http");
                    httpServer = Process.Start(start)!;
                    string? port = await httpServer.StandardOutput.ReadLineAsync(ct);
                    Assert.True(int.TryParse(port, out _));
                    server = server with { Url = "http://127.0.0.1:" + port + "/mcp" };
                } else server = server with { Command = "node", Arguments = new[] { fixture } };

                var probe = await AgentMcpManager.TestAsync(server, ct);
                Assert.True(probe.Ok, probe.Message);
                Assert.Equal(2, probe.ToolCount);
                Assert.Contains("fixture_echo", probe.ToolNames);
                var store = new AgentMcpStore(Path.Combine(folder.FullName, "mcp.json"));
                server = store.Save(server);
                await using (var plan = await AgentMcpManager.OpenAsync(AgentExecutionMode.Plan, ct, store)) Assert.Empty(plan.Specs);
                await using var session = await AgentMcpManager.OpenAsync(AgentExecutionMode.Agent, ct, store);
                Assert.Empty(session.Errors);
                Assert.Equal(2, session.Specs.Count);
                string echoName = Assert.Single(session.Specs, spec => spec.Title.EndsWith("fixture_echo")).Name;
                string failName = Assert.Single(session.Specs, spec => spec.Title.EndsWith("fixture_failure")).Name;
                using var payload = JsonDocument.Parse("""{"text":"声学测试"}""");
                var echo = await session.InvokeAsync(echoName, payload.RootElement, ct);
                Assert.True(echo.Ok, echo.Summary);
                Assert.Contains("声学测试", echo.Summary);
                Assert.Contains("\"count\":1", echo.Summary);
                var fail = await session.InvokeAsync(failName, payload.RootElement, ct);
                Assert.False(fail.Ok);
                Assert.Contains("fixture failure", fail.Summary);
                store.Save(server with { Enabled = false });
                Assert.False((await session.InvokeAsync(echoName, payload.RootElement, ct)).Ok);
            } finally {
                if (httpServer != null) {
                    using (httpServer) {
                        httpServer.StandardInput.Close();
                        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        try { await httpServer.WaitForExitAsync(stop.Token); }
                        catch (OperationCanceledException) { if (!httpServer.HasExited) httpServer.Kill(entireProcessTree: true); }
                    }
                }
                folder.Delete(true);
            }
        }

        [Fact]
        public void BuiltInSkillIsAvailableAlongsideEditableLocalSkills() {
            var folder = Directory.CreateTempSubdirectory("nextutau-skills-");
            try {
                var skills = new AgentSkillRegistry(Path.Combine(folder.FullName, "skills"));
                var entry = Assert.Single(skills.GetSkills());
                Assert.True(entry.Enabled && entry.BuiltIn);
                Assert.Equal("whisper-tuning", entry.Name);
                Assert.Contains("耳语调音", entry.Description);
                string instructions = skills.ReadEnabled(entry.Name);
                foreach (var part in new[] { "apply_whisper_tuning", "VOIC 75", "NORM 69", "TENC -20", "BREC 20", "vol_boost" }) Assert.Contains(part, instructions);
                Assert.Throws<InvalidOperationException>(() => skills.Save(entry.Name, "替换", "内容", true, overwrite: true));
                Assert.Throws<InvalidOperationException>(() => skills.Remove(entry.Name));
                skills.Save("fixture-notes", "本地技能测试", "真实读写", true, overwrite: false);
                Assert.Contains("fixture-notes", skills.CatalogText());
                Assert.Equal("真实读写", skills.ReadEnabled("fixture-notes"));
                skills.Save("fixture-notes", "本地技能测试", "仍可手工查看", false, overwrite: true);
                Assert.Throws<InvalidOperationException>(() => skills.ReadEnabled("fixture-notes"));
                Assert.DoesNotContain("fixture-notes", skills.CatalogText());
                skills.Remove("fixture-notes");
                Assert.Single(skills.GetSkills());
            } finally { folder.Delete(true); }
        }
    }
}
