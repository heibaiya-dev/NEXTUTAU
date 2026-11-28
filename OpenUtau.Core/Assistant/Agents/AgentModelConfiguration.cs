using System;
using OpenUtau.Core.Util;

namespace OpenUtau.Core.Assistant.Agents {
    /// <summary>统一的 Agents 模型配置与强制校验。</summary>
    public sealed record AgentModelConfiguration(
        string Endpoint,
        string Model,
        string ApiKey,
        bool Enabled) {
        public static AgentModelConfiguration Current => new(
            Preferences.Default.AssistantLlmEndpoint?.Trim() ?? string.Empty,
            Preferences.Default.AssistantLlmModel?.Trim() ?? string.Empty,
            Preferences.Default.AssistantLlmKey?.Trim() ?? string.Empty,
            Preferences.Default.AssistantUseLlm);

        public bool IsValid => Enabled
            && Uri.TryCreate(Endpoint, UriKind.Absolute, out _)
            && !string.IsNullOrWhiteSpace(Model)
            && !string.IsNullOrWhiteSpace(ApiKey);

        public string ValidationError {
            get {
                if (!Enabled) return "Agents 需要配置大模型。请点右上角「模型」完成设置。";
                if (string.IsNullOrWhiteSpace(Endpoint)) return "请填写大模型 API 地址。";
                if (!Uri.TryCreate(Endpoint, UriKind.Absolute, out _)) return "大模型 API 地址格式不正确。";
                if (string.IsNullOrWhiteSpace(Model)) return "请填写模型名称。";
                if (string.IsNullOrWhiteSpace(ApiKey)) return "必须填写 API Key 才能使用 Agents 和子智能体。";
                return string.Empty;
            }
        }

        public void ThrowIfInvalid() {
            if (!IsValid) throw new InvalidOperationException(ValidationError);
        }
    }
}
