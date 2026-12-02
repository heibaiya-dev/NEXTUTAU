using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenUtau.Core.Util;

namespace OpenUtau.Core.Assistant.Agents {
    public sealed record AgentModelChannel(string Id, string Name, string Endpoint, bool Enabled = true,
        bool AllowAnonymous = false, string ProtectedKey = "", string KeyEnvironment = "") {
        [JsonIgnore] public bool HasKey => ProtectedKey.Length > 0 || KeyEnvironment.Length > 0;
        public string ResolveKey() {
            if (AllowAnonymous) return "";
            if (KeyEnvironment.Length != 0) return Environment.GetEnvironmentVariable(KeyEnvironment)?.Trim() ?? "";
            if (ProtectedKey.Length == 0 || !OperatingSystem.IsWindows()) return "";
            try { return ChannelKeyProtection.Unprotect(ProtectedKey); }
            catch (Exception e) when (e is FormatException or CryptographicException) { return ""; }
        }
        public AgentModelConfiguration Resolve(AgentModelConfiguration model) => Resolve(model, ResolveKey());
        internal AgentModelConfiguration Resolve(AgentModelConfiguration model, string key) => model with {
            Endpoint = Endpoint, Provider = Name, ApiKey = key, ChannelId = Id,
            Enabled = model.Enabled && Enabled, AllowAnonymous = AllowAnonymous,
        };
        public AgentModelChannel WithNewKey(string key) => this with {
            ProtectedKey = ChannelKeyProtection.Protect(key), KeyEnvironment = "", AllowAnonymous = false,
        };
    }

    public sealed record AgentSubAgentModelChoice(string ModelId, string Description);

    public static partial class AgentModelCatalog {
        public static IReadOnlyList<AgentModelChannel> Channels => ReadList<AgentModelChannel>(Preferences.Default.AssistantModelChannels)
            .Where(ch => !string.IsNullOrEmpty(ch.Id)).DistinctBy(ch => ch.Id).ToArray();
        public static IReadOnlyList<AgentSubAgentModelChoice> SubAgentChoices => ReadList<AgentSubAgentModelChoice>(Preferences.Default.AssistantSubAgentModels);
        public static string SummaryModelId => Preferences.Default.AssistantSummaryModelId;
        public static AgentModelConfiguration? SummaryModel => Find(SummaryModelId) is { IsValid: true } model ? model : null;
        static readonly string[] SupportedEndpointSchemes = { Uri.UriSchemeHttp, Uri.UriSchemeHttps };

        static IReadOnlyList<T> ReadList<T>(string json) where T : class {
            if (string.IsNullOrWhiteSpace(json)) return Array.Empty<T>();
            try { return JsonSerializer.Deserialize<List<T>>(json)?.OfType<T>().ToArray() ?? Array.Empty<T>(); }
            catch (JsonException) { return Array.Empty<T>(); }
        }

        internal static AgentModelConfiguration ForStorage(AgentModelConfiguration model) => string.IsNullOrEmpty(model.ChannelId) ? model : model with {
            Endpoint = "", ApiKey = "", Provider = "", AllowAnonymous = false,
        };

        public static bool IsChannelEndpoint(string endpoint) => Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
            && SupportedEndpointSchemes.Contains(uri.Scheme) && string.IsNullOrEmpty(uri.UserInfo)
            && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment);

        public static void SaveChannel(AgentModelChannel channel, IEnumerable<AgentModelConfiguration> models) {
            if (string.IsNullOrWhiteSpace(channel.Name) || !IsChannelEndpoint(channel.Endpoint))
                throw new ArgumentException("请填写渠道名称和有效的 HTTP(S) Base URL（不含用户名、查询参数或片段）。");
            var list = Channels.ToList();
            int index = list.FindIndex(ch => ch.Id == channel.Id);
            if (index < 0) list.Add(channel); else list[index] = channel;
            var allModels = StoredModels.Where(model => model.ChannelId != channel.Id).ToList();
            var legacyIds = allModels.Where(model => string.IsNullOrEmpty(model.ChannelId)).Select(model => model.Id).ToHashSet(StringComparer.Ordinal);
            var assigned = models.Select(model => string.IsNullOrEmpty(model.Id) ? model with { Id = NewModelId() } : model).ToArray();
            if (assigned.Select(model => model.Id).Distinct(StringComparer.Ordinal).Count() != assigned.Length
                    || assigned.Any(model => string.IsNullOrWhiteSpace(model.Model) || !model.HasValidExtraBody || model.ContextWindow < 0))
                throw new ArgumentException("渠道内存在无效或重复的模型条目。");
            if (assigned.Any(model => allModels.Any(existing => existing.Id == model.Id) && !legacyIds.Contains(model.Id)))
                throw new ArgumentException("模型已属于另一个渠道。");
            allModels.RemoveAll(existing => legacyIds.Contains(existing.Id) && assigned.Any(model => model.Id == existing.Id));
            allModels.AddRange(assigned.Select(model => ForStorage(model with { ChannelId = channel.Id })));
            Preferences.Default.AssistantModelChannels = JsonSerializer.Serialize(list);
            PruneSlots(allModels);
            SaveModels(allModels, Preferences.Default.AssistantSelectedModelId);
        }

        public static void RemoveChannel(string id) {
            var models = StoredModels.Where(model => model.ChannelId != id).ToArray();
            Preferences.Default.AssistantModelChannels = JsonSerializer.Serialize(Channels.Where(ch => ch.Id != id));
            PruneSlots(models);
            SaveModels(models, Preferences.Default.AssistantSelectedModelId);
        }

        public static void MoveChannel(string id, int offset) {
            var channels = Channels.ToList();
            int from = channels.FindIndex(ch => ch.Id == id), to = from + offset;
            if (from < 0 || to < 0 || to >= channels.Count) return;
            (channels[from], channels[to]) = (channels[to], channels[from]);
            Preferences.Default.AssistantModelChannels = JsonSerializer.Serialize(channels);
            Preferences.Save();
        }

        public static void SetModelSlots(string defaultId, string summaryId, IEnumerable<AgentSubAgentModelChoice> candidates) {
            var ids = StoredModels.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
            Preferences.Default.AssistantSelectedModelId = ids.Contains(defaultId) ? defaultId : "";
            Preferences.Default.AssistantSummaryModelId = ids.Contains(summaryId) ? summaryId : "";
            Preferences.Default.AssistantSubAgentModels = JsonSerializer.Serialize(candidates
                .Where(candidate => ids.Contains(candidate.ModelId)).DistinctBy(candidate => candidate.ModelId));
            Preferences.Save();
        }

        static void PruneSlots(IEnumerable<AgentModelConfiguration> models) {
            var ids = models.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
            if (!ids.Contains(SummaryModelId)) Preferences.Default.AssistantSummaryModelId = "";
            Preferences.Default.AssistantSubAgentModels = JsonSerializer.Serialize(SubAgentChoices.Where(c => ids.Contains(c.ModelId)));
        }

        // The UI can explicitly adopt a legacy entry even when the platform cannot protect its old key.
        public static void MigrateChannelsIfPossible() {
            MigrateLegacyIfNeeded();
            var old = StoredModels.Where(model => string.IsNullOrEmpty(model.ChannelId) && IsChannelEndpoint(model.Endpoint)
                && !string.IsNullOrEmpty(model.Id) && !string.IsNullOrWhiteSpace(model.Model) && model.ContextWindow >= 0 && model.HasValidExtraBody)
                .DistinctBy(model => model.Id);
            foreach (var group in old.GroupBy(model => (model.Provider, model.Endpoint, model.ApiKey))) {
                var channel = new AgentModelChannel(NewChannelId(), string.IsNullOrWhiteSpace(group.Key.Provider) ? "已迁移的渠道" : group.Key.Provider,
                    group.Key.Endpoint);
                if (!string.IsNullOrWhiteSpace(group.Key.ApiKey)) {
                    if (!OperatingSystem.IsWindows()) continue;
                    try { channel = channel.WithNewKey(group.Key.ApiKey); }
                    catch (CryptographicException) { continue; }
                }
                SaveChannel(channel, group);
            }
        }

        public static IReadOnlyList<AgentModelConfiguration> ChannelModels(string id) => StoredModels.Where(model => model.ChannelId == id).ToArray();

        public static string NewChannelId() => "channel-" + Guid.NewGuid().ToString("N");
        public static string NewModelId() => NewId();
    }

    // Current-user DPAPI keeps raw credentials out of the registry JSON. Other platforms can use an environment variable.
    static class ChannelKeyProtection {
        [StructLayout(LayoutKind.Sequential)]
        struct Blob { public int Size; public IntPtr Data; }
        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool CryptProtectData(ref Blob input, string? description, IntPtr entropy, IntPtr reserved,
            IntPtr prompt, int flags, out Blob output);
        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool CryptUnprotectData(ref Blob input, IntPtr description, IntPtr entropy, IntPtr reserved,
            IntPtr prompt, int flags, out Blob output);
        [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr mem);

        public static string Protect(string text) => Convert.ToBase64String(Transform(Encoding.UTF8.GetBytes(text), true));
        public static string Unprotect(string text) {
            var bytes = Transform(Convert.FromBase64String(text), false);
            try { return Encoding.UTF8.GetString(bytes); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        static byte[] Transform(byte[] bytes, bool protect) {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("此平台请使用环境变量提供 API Key。");
            var input = new Blob { Size = bytes.Length, Data = Marshal.AllocHGlobal(bytes.Length) };
            Blob output = default;
            try {
                Marshal.Copy(bytes, 0, input.Data, bytes.Length);
                bool ok = protect ? CryptProtectData(ref input, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output)
                    : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output);
                if (!ok) throw new CryptographicException("无法读取或保护当前 Windows 用户的渠道密钥。");
                var result = new byte[output.Size];
                Marshal.Copy(output.Data, result, 0, output.Size);
                return result;
            } finally {
                CryptographicOperations.ZeroMemory(bytes);
                Marshal.Copy(bytes, 0, input.Data, input.Size);
                Marshal.FreeHGlobal(input.Data);
                if (output.Data != IntPtr.Zero) {
                    if (!protect && output.Size > 0) Marshal.Copy(new byte[output.Size], 0, output.Data, output.Size);
                    LocalFree(output.Data);
                }
            }
        }
    }
}
