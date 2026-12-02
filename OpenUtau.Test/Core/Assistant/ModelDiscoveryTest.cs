using System;
using System.Linq;
using System.Text.Json;
using Xunit;

namespace OpenUtau.Core.Assistant.Agents.Tests {
    public class ModelDiscoveryTest {
        [Theory]
        [InlineData("{\"object\":\"list\",\"data\":[{\"id\":\"alpha\"},{\"id\":\"beta\"}]}", "alpha,beta")]
        [InlineData("{\"models\":[{\"name\":\"m1\"},{\"model\":\"m2\"}]}", "m1,m2")]
        [InlineData("[\"a\",{\"id\":\"b\"},{\"name\":\"c\"}]", "a,b,c")]
        [InlineData("{\"data\":{\"models\":[\"nested\"]}}", "nested")]
        [InlineData("\uFEFF{\"data\":[{\"id\":\"bom\"}]}", "bom")]
        public void ParsesCommonModelListShapes(string json, string expected) {
            Assert.Equal(expected.Split(','), AgentModelDiscovery.Parse(json));
        }

        [Fact]
        public void SkipsBlankDuplicatesAndUnusableItems() {
            string json = "{\"data\":[{\"id\":\"  alpha  \"},{\"id\":\"alpha\"},{\"id\":\"\"},{\"id\":42},null,{\"name\":\" beta \"}]}";
            Assert.Equal(new[] { "alpha", "beta" }, AgentModelDiscovery.Parse(json));
        }

        [Theory]
        [InlineData("{}")]
        [InlineData("{\"data\":null}")]
        [InlineData("{\"data\":{\"items\":[]}}")]
        [InlineData("\"text\"")]
        [InlineData("42")]
        public void UnknownShapesReturnEmptyInsteadOfThrowing(string json) {
            Assert.Empty(AgentModelDiscovery.Parse(json));
        }

        [Fact]
        public void InvalidJsonThrows() {
            Assert.ThrowsAny<JsonException>(() => AgentModelDiscovery.Parse("{\"data\":["));
        }

        [Fact]
        public void MarksModelsAlreadyPresentInTheChannel() {
            var entries = AgentModelDiscovery.MarkAdded(
                new[] { "alpha", "beta", "gamma" },
                new[] { "beta", "", "  " });
            Assert.Equal(new[] {
                new AgentModelDiscoveryEntry("alpha", false),
                new AgentModelDiscoveryEntry("beta", true),
                new AgentModelDiscoveryEntry("gamma", false),
            }, entries);
        }
    }
}
