using System;
using System.Linq;
using System.Text.Json;
using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.Core.Assistant.Agents.Tests {
    public class ShippedProviderPresetTest {
        const string Preset = """
            {"Id":"preset-example","Name":"Example","Endpoint":"https://api.example.test/v1",
             "ContextWindow":1000000,"MaxOutputTokens":128000,"ReasoningEfforts":["low","high","max"]}
            """;

        [Fact]
        public void ImportsOnlyTheProviderAndProvidesNewModelDefaults() {
            var prefs = new Preferences.SerializablePreferences {
                AssistantModelChannels = JsonSerializer.Serialize(new[] { new AgentModelChannel("local", "Local", "http://localhost:8000") }),
                AssistantSelectedModelId = "keep-selected",
            };
            Assert.True(AgentModelCatalog.ApplyShippedProviderPreset(prefs, Preset));
            Assert.Equal("keep-selected", prefs.AssistantSelectedModelId);
            Assert.Empty(prefs.AssistantModelRegistry);
            var channels = JsonSerializer.Deserialize<AgentModelChannel[]>(prefs.AssistantModelChannels)!;
            Assert.Equal(2, channels.Length);
            var channel = Assert.Single(channels.Where(item => item.Id == "preset-example"));
            Assert.False(channel.AllowAnonymous);
            Assert.False(channel.HasKey);
            var model = channel.CreateModelDraft("model-from-catalog");
            Assert.Equal("model-from-catalog", model.Model);
            Assert.Equal(1000000, model.ContextWindow);
            Assert.Equal(new[] { "low", "high", "max" }, model.ReasoningEfforts);
            Assert.Null(model.ReasoningEffort);
            using var body = JsonDocument.Parse(model.ExtraBodyJson!);
            Assert.Equal(128000, body.RootElement.GetProperty("max_tokens").GetInt32());
            Assert.False(channel.Resolve(model).IsValid);

            Assert.False(AgentModelCatalog.ApplyShippedProviderPreset(prefs, Preset));
            prefs.AssistantModelChannels = "[]";
            Assert.False(AgentModelCatalog.ApplyShippedProviderPreset(prefs, Preset));
            Assert.Equal("[]", prefs.AssistantModelChannels);
        }

        [Fact]
        public void ExistingEndpointIsPreservedAndCredentialFieldsAreNotAccepted() {
            var prefs = new Preferences.SerializablePreferences {
                AssistantModelChannels = JsonSerializer.Serialize(new[] { new AgentModelChannel("existing", "Edited", "https://api.example.test/v1/") }),
            };
            string original = prefs.AssistantModelChannels;
            Assert.Throws<JsonException>(() => AgentModelCatalog.ApplyShippedProviderPreset(prefs,
                Preset.Replace("\"Name\":", "\"ApiKey\":\"dummy-key\",\"Name\":")));
            Assert.False(AgentModelCatalog.ApplyShippedProviderPreset(prefs, Preset.Replace("https://", "http://")));
            Assert.True(AgentModelCatalog.ApplyShippedProviderPreset(prefs, Preset));
            Assert.Equal(original, prefs.AssistantModelChannels);
        }

        [Theory]
        [InlineData("", true)]
        [InlineData("existing-default", true)]
        [InlineData("", false)]
        public void ImportsKnownModelAndOnlySelectsItForANewRelayUser(string initialSelection, bool anonymous) {
            var prefs = new Preferences.SerializablePreferences { AssistantSelectedModelId = initialSelection };
            string json = Preset.Replace("\"Name\":", $"\"Model\":\"deepseek-v4.1-flash\",\"AllowAnonymous\":{(anonymous ? "true" : "false")},\"Name\":");
            Assert.True(AgentModelCatalog.ApplyShippedProviderPreset(prefs, json));
            var channel = Assert.Single(JsonSerializer.Deserialize<AgentModelChannel[]>(prefs.AssistantModelChannels)!);
            var model = Assert.Single(JsonSerializer.Deserialize<AgentModelConfiguration[]>(prefs.AssistantModelRegistry)!);
            Assert.Equal("deepseek-v4.1-flash", model.Model);
            Assert.Equal(channel.Id, model.ChannelId);
            Assert.Equal(anonymous, channel.Resolve(model).IsValid);
            Assert.False(channel.HasKey);
            Assert.Equal(anonymous && initialSelection.Length == 0 ? model.Id : initialSelection, prefs.AssistantSelectedModelId);
            Assert.False(AgentModelCatalog.ApplyShippedProviderPreset(prefs, json));
        }

        [Theory]
        [InlineData("yegou.work")]
        [InlineData("api.yegou.work.")]
        public void DirectProviderCannotBePackagedAsAnonymous(string host) {
            var prefs = new Preferences.SerializablePreferences();
            string json = Preset.Replace("api.example.test", host)
                .Replace("\"Name\":", "\"Model\":\"deepseek-v4.1-flash\",\"AllowAnonymous\":true,\"Name\":");
            Assert.False(AgentModelCatalog.ApplyShippedProviderPreset(prefs, json));
            Assert.Empty(prefs.AssistantModelChannels);
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public void BundledKeyIsProtectedAndDoesNotReplaceExistingCredentials(bool existing, bool hasKey) {
            if (!OperatingSystem.IsWindows()) return;
            var prefs = new Preferences.SerializablePreferences { AssistantSelectedModelId = "keep-default" };
            const string bundled = "dummy-bundled-secret", custom = "dummy-custom-secret";
            if (existing) {
                var previous = new AgentModelChannel("existing", "User's Yegou", "https://yegou.work/v1/");
                if (hasKey) previous = previous.WithNewKey(custom);
                prefs.AssistantModelChannels = JsonSerializer.Serialize(new[] { previous });
            }
            string json = Preset.Replace("api.example.test", "yegou.work")
                .Replace("\"Name\":", $"\"Model\":\"deepseek-v4.1-flash\",\"BundledApiKey\":\"{bundled}\",\"Name\":");
            Assert.False(AgentModelCatalog.ApplyShippedProviderPreset(prefs, json.Replace("yegou.work", "other.example.test")));
            Assert.True(AgentModelCatalog.ApplyShippedProviderPreset(prefs, json));
            Assert.Equal("keep-default", prefs.AssistantSelectedModelId);
            Assert.DoesNotContain(bundled, prefs.AssistantModelChannels);
            Assert.DoesNotContain(custom, prefs.AssistantModelChannels);
            var channel = Assert.Single(JsonSerializer.Deserialize<AgentModelChannel[]>(prefs.AssistantModelChannels)!);
            Assert.Equal(hasKey ? custom : bundled, channel.ResolveKey());
            var model = Assert.Single(JsonSerializer.Deserialize<AgentModelConfiguration[]>(prefs.AssistantModelRegistry)!);
            Assert.Empty(model.ApiKey);
            Assert.True(channel.Resolve(model).IsValid);
            Assert.False(AgentModelCatalog.ApplyShippedProviderPreset(prefs, json));
        }
    }
}
