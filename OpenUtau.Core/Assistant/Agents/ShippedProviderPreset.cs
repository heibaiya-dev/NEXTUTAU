using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core.Assistant.Agents {
    public static partial class AgentModelCatalog {
        public static void ImportShippedProviderPreset() {
            string path = Path.Combine(AppContext.BaseDirectory, "assistant-provider-preset.json");
            if (!File.Exists(path)) return;
            try {
                MigrateLegacyIfNeeded();
                if (ApplyShippedProviderPreset(Preferences.Default, File.ReadAllText(path))) Preferences.Save();
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) {
                Log.Warning(ex, "Could not import the packaged assistant provider preset.");
            }
        }

        [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
        private sealed record ProviderPreset(string Id, string Name, string Endpoint, int ContextWindow,
            int MaxOutputTokens, string[] ReasoningEfforts, string? Model = null, bool AllowAnonymous = false);

        internal static bool ApplyShippedProviderPreset(Preferences.SerializablePreferences prefs, string json) {
            var preset = JsonSerializer.Deserialize<ProviderPreset>(json);
            if (preset == null || string.IsNullOrWhiteSpace(preset.Id) || !preset.Id.StartsWith("preset-", StringComparison.Ordinal)
                || string.IsNullOrWhiteSpace(preset.Name) || !IsChannelEndpoint(preset.Endpoint)
                || new Uri(preset.Endpoint).Scheme != Uri.UriSchemeHttps
                || (preset.AllowAnonymous && (string.IsNullOrWhiteSpace(preset.Model)
                    || IsDirectYegouEndpoint(preset.Endpoint)))
                || preset.Model?.Any(char.IsControl) == true
                || preset.ContextWindow <= 0 || preset.MaxOutputTokens <= 0 || preset.MaxOutputTokens > preset.ContextWindow
                || preset.ReasoningEfforts == null || preset.ReasoningEfforts.Any(effort => effort == null || !IsEffort(effort))
                || preset.ReasoningEfforts.Distinct(StringComparer.Ordinal).Count() != preset.ReasoningEfforts.Length) return false;

            var imported = ReadList<string>(prefs.AssistantImportedProviderPresets);
            if (imported.Contains(preset.Id, StringComparer.Ordinal)) return false;
            var channels = ReadList<AgentModelChannel>(prefs.AssistantModelChannels);
            if (!channels.Any(channel => channel.Id == preset.Id || string.Equals(channel.Endpoint?.TrimEnd('/'),
                    preset.Endpoint.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))) {
                var channel = new AgentModelChannel(preset.Id, preset.Name, preset.Endpoint, AllowAnonymous: preset.AllowAnonymous) {
                    DefaultModelContextWindow = preset.ContextWindow,
                    DefaultModelMaxOutputTokens = preset.MaxOutputTokens,
                    DefaultModelReasoningEfforts = preset.ReasoningEfforts,
                };
                prefs.AssistantModelChannels = JsonSerializer.Serialize(channels.Append(channel));
                if (!string.IsNullOrWhiteSpace(preset.Model)) {
                    var model = ForStorage(channel.CreateModelDraft(preset.Model.Trim()) with { ChannelId = channel.Id });
                    var models = ReadList<AgentModelConfiguration>(prefs.AssistantModelRegistry);
                    prefs.AssistantModelRegistry = JsonSerializer.Serialize(models.Append(model));
                    if (preset.AllowAnonymous && string.IsNullOrWhiteSpace(prefs.AssistantSelectedModelId)) {
                        prefs.AssistantSelectedModelId = model.Id;
                    }
                }
            }
            // Remember an imported preset even if the user later deletes the channel.
            prefs.AssistantImportedProviderPresets = JsonSerializer.Serialize(imported.Append(preset.Id));
            return true;
        }

        private static bool IsDirectYegouEndpoint(string endpoint) {
            string host = new Uri(endpoint).IdnHost.TrimEnd('.');
            return host.Equals("yegou.work", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".yegou.work", StringComparison.OrdinalIgnoreCase);
        }
    }
}
