using System;
using OpenUtau.Core.Assistant.Extensions;
using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.Core.Assistant.Agents.Tests {
    public class WebSearchSettingsTest {
        static Preferences.SerializablePreferences Prefs() => new();

        [Fact]
        public void DefaultsToApiAndKeylessKeenable() {
            var config = AgentWebSearchSettings.Load(Prefs());
            Assert.True(config.Enabled);
            Assert.Equal(AgentWebSearchMode.Api, config.Mode);
            Assert.Equal(AgentWebSearchProvider.Keenable, config.Provider);
            Assert.Equal("", config.ApiKey);
            Assert.Equal("cn", config.HtmlEndpoint);
        }

        [Fact]
        public void SavesModeProviderAndEndpoint() {
            var prefs = Prefs();
            AgentWebSearchSettings.Save(prefs, false, AgentWebSearchMode.Html, AgentWebSearchProvider.Keenable,
                "", false, "", AgentSearchApiProtocol.Brave, "www");
            var config = AgentWebSearchSettings.Load(prefs);
            Assert.False(config.Enabled);
            Assert.Equal(AgentWebSearchMode.Html, config.Mode);
            Assert.Equal("www", config.HtmlEndpoint);
            Assert.Equal("html", prefs.AssistantWebSearchMode);
        }

        [Fact]
        public void MissingKeysCanBeSavedAndFailAtCallTime() {
            var brave = Prefs();
            AgentWebSearchSettings.Save(brave, true, AgentWebSearchMode.Api, AgentWebSearchProvider.Brave,
                "", false, "", AgentSearchApiProtocol.Brave, "cn");
            Assert.Equal(AgentWebSearchProvider.Brave, AgentWebSearchSettings.Load(brave).Provider);
            Assert.Equal("", AgentWebSearchSettings.Load(brave).ApiKey);

            var deepseek = Prefs();
            AgentWebSearchSettings.Save(deepseek, true, AgentWebSearchMode.Api, AgentWebSearchProvider.Deepseek,
                "", false, "", AgentSearchApiProtocol.Deepseek, "cn");
            Assert.Equal(AgentWebSearchProvider.Deepseek, AgentWebSearchSettings.Load(deepseek).Provider);
        }

        [Fact]
        public void CustomProviderRequiresAValidHttpUrl() {
            Assert.Throws<ArgumentException>(() => AgentWebSearchSettings.Save(Prefs(), true, AgentWebSearchMode.Api,
                AgentWebSearchProvider.Custom, "", false, "", AgentSearchApiProtocol.Brave, "cn"));
            Assert.Throws<ArgumentException>(() => AgentWebSearchSettings.Save(Prefs(), true, AgentWebSearchMode.Api,
                AgentWebSearchProvider.Custom, "", false, "https://user:pass@example.com/search", AgentSearchApiProtocol.Brave, "cn"));
        }

        [Fact]
        public void KeysAreStoredPerProviderAndSurviveProviderSwitches() {
            if (!OperatingSystem.IsWindows()) { Assert.Skip("DPAPI is Windows-only."); return; }
            var prefs = Prefs();
            AgentWebSearchSettings.Save(prefs, true, AgentWebSearchMode.Api, AgentWebSearchProvider.Brave,
                "brave-secret", false, "", AgentSearchApiProtocol.Brave, "cn");
            Assert.Equal("brave-secret", AgentWebSearchSettings.Load(prefs).ApiKey);

            AgentWebSearchSettings.Save(prefs, true, AgentWebSearchMode.Api, AgentWebSearchProvider.Keenable,
                "", false, "", AgentSearchApiProtocol.Brave, "cn");
            Assert.Equal("", AgentWebSearchSettings.Load(prefs).ApiKey);

            AgentWebSearchSettings.Save(prefs, true, AgentWebSearchMode.Api, AgentWebSearchProvider.Brave,
                "", false, "", AgentSearchApiProtocol.Brave, "cn");
            Assert.Equal("brave-secret", AgentWebSearchSettings.Load(prefs).ApiKey);
        }

        [Fact]
        public void ClearKeyRemovesOnlyTheSelectedProvidersSecret() {
            if (!OperatingSystem.IsWindows()) { Assert.Skip("DPAPI is Windows-only."); return; }
            var prefs = Prefs();
            AgentWebSearchSettings.Save(prefs, true, AgentWebSearchMode.Api, AgentWebSearchProvider.Brave,
                "brave-secret", false, "", AgentSearchApiProtocol.Brave, "cn");
            AgentWebSearchSettings.Save(prefs, true, AgentWebSearchMode.Api, AgentWebSearchProvider.Brave,
                "", true, "", AgentSearchApiProtocol.Brave, "cn");
            Assert.Equal("", AgentWebSearchSettings.Load(prefs).ApiKey);
            Assert.Equal("", prefs.AssistantWebSearchKeySlots);
        }

        [Fact]
        public void LegacyBingToggleStillDeserializesAsTheSearchPermission() {
            var prefs = Newtonsoft.Json.JsonConvert.DeserializeObject<Preferences.SerializablePreferences>(
                "{\"AssistantBingEnabled\":false}");
            Assert.NotNull(prefs);
            Assert.False(prefs!.AssistantWebSearchEnabled);
        }
    }
}
