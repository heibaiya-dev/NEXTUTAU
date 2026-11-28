using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Assistant;
using OpenUtau.Core.Assistant.Agents;
using Xunit;

namespace OpenUtau.Core.Assistant.Agents.Tests {
    public class AgentTeamAuthorizationTest {
        [Theory]
        [InlineData("child", 0)]
        [InlineData("child", 1)]
        [InlineData("lead", 1)]
        public void ChildCannotInvokeSpawnEvenWithForgedDepth(string id, int depth) {
            bool called = false;
            var tools = new AgentTeamToolset(new AgentTeamRuntime(), id, depth,
                (_, _, _, _) => { called = true; return "spawned"; });
            using var args = JsonDocument.Parse("{\"prompt\":\"test\"}");
            Assert.Contains("主智能体", tools.Execute(AgentTeamToolset.Spawn, args.RootElement));
            Assert.False(called);
            Assert.DoesNotContain(AgentTeamToolset.SubAgentSpecs, spec => spec.Name == AgentTeamToolset.Spawn);
        }

        [Fact]
        public void LegacyUiSpawnIsRejected() {
            using var manager = new SubAgentManager();
#pragma warning disable CS0618
            Assert.Throws<InvalidOperationException>(() => manager.Spawn("test"));
#pragma warning restore CS0618
            Assert.Empty(manager.Tasks);
        }

        [Fact]
        public async Task WaitHonorsCancellation() {
            var team = new AgentTeamRuntime();
            var pending = new TaskCompletionSource<SubAgentTask>();
            team.Track("pending", pending.Task);
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                team.WaitAsync("pending", TimeSpan.FromSeconds(30), cts.Token));
        }
    }
}
