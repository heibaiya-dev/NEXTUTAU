using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Assistant.Extensions;
using Xunit;

namespace OpenUtau.Core.Assistant.Agents.Tests {
    public class WebToolsTest {
        sealed class FakeHandler : HttpMessageHandler {
            readonly string responseBody;
            readonly HttpStatusCode status;
            public string Method = "", Uri = "", Body = "";
            public Dictionary<string, string> Headers = new(StringComparer.OrdinalIgnoreCase);

            public FakeHandler(string responseBody, HttpStatusCode status = HttpStatusCode.OK) {
                this.responseBody = responseBody;
                this.status = status;
            }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
                Method = request.Method.Method;
                Uri = request.RequestUri!.AbsoluteUri;
                Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var header in request.Headers) Headers[header.Key] = string.Join(",", header.Value);
                Body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
                return new HttpResponseMessage(status) {
                    Content = new StringContent(responseBody, Encoding.UTF8, "application/json"),
                };
            }
        }

        static AgentWebSearchConfig Api(AgentWebSearchProvider provider, string key = "",
                string customUrl = "", AgentSearchApiProtocol protocol = AgentSearchApiProtocol.Brave) =>
            new(true, AgentWebSearchMode.Api, provider, key, customUrl, protocol, "cn");

        static async Task<AssistantToolResult> SearchAsync(AgentWebSearchConfig config, FakeHandler handler,
                string query = "测试", int? limit = null) {
            using var client = new HttpClient(handler);
            using var document = JsonDocument.Parse(JsonSerializer.Serialize(new { query, limit }));
            return await AgentWebTools.ExecuteAsync(AgentWebTools.Search, document.RootElement.Clone(), client,
                CancellationToken.None, config);
        }

        [Fact]
        public async Task KeenableKeylessUsesThePublicRouteAndParsesResults() {
            var handler = new FakeHandler("""{"results":[{"title":"标题","url":"https://example.com/a","snippet":"摘要"}]}""");
            var result = await SearchAsync(Api(AgentWebSearchProvider.Keenable), handler);
            Assert.True(result.Ok, result.Summary);
            Assert.Equal("POST", handler.Method);
            Assert.Equal("https://api.keenable.ai/v1/search/public", handler.Uri);
            Assert.Equal("NEXTUTAU", handler.Headers["X-Keenable-Title"]);
            Assert.False(handler.Headers.ContainsKey("X-API-Key"));
            Assert.Contains("\"max_results\":5", handler.Body);
            Assert.Contains("\"snippet_max_length\":400", handler.Body);
            Assert.Contains("example.com/a", result.Detail);
        }

        [Fact]
        public async Task KeenableWithKeyUsesTheKeyedRouteAndClampsTheLimit() {
            var handler = new FakeHandler("""{"results":[{"title":"A","url":"https://example.com/a","snippet":"S"}]}""");
            var result = await SearchAsync(Api(AgentWebSearchProvider.Keenable, "secret"), handler, limit: 99);
            Assert.True(result.Ok, result.Summary);
            Assert.Equal("https://api.keenable.ai/v1/search", handler.Uri);
            Assert.Equal("secret", handler.Headers["X-API-Key"]);
            Assert.Contains("\"max_results\":10", handler.Body);
        }

        [Fact]
        public async Task BraveUsesGetAndTheSubscriptionHeader() {
            var handler = new FakeHandler("""{"web":{"results":[{"title":"Brave","url":"https://brave.example/a","description":"描述"}]}}""");
            var result = await SearchAsync(Api(AgentWebSearchProvider.Brave, "brave-key"), handler, query: "你好 世界");
            Assert.True(result.Ok, result.Summary);
            Assert.Equal("GET", handler.Method);
            Assert.StartsWith("https://api.search.brave.com/res/v1/web/search?", handler.Uri, StringComparison.Ordinal);
            Assert.Contains("q=%E4%BD%A0%E5%A5%BD%20%E4%B8%96%E7%95%8C", handler.Uri);
            Assert.Equal("brave-key", handler.Headers["X-Subscription-Token"]);
            Assert.Contains("描述", result.Detail);
        }

        [Fact]
        public async Task BraveWithoutAKeyFailsBeforeSending() {
            var handler = new FakeHandler("{}");
            var result = await SearchAsync(Api(AgentWebSearchProvider.Brave), handler);
            Assert.False(result.Ok);
            Assert.Contains("Brave", result.Summary);
            Assert.Equal("", handler.Uri);
        }

        [Fact]
        public async Task TavilyKeylessAddsTheAccessModeHeaderAndNoEmptyKeyField() {
            var handler = new FakeHandler("""{"results":[{"title":"T","url":"https://tavily.example/a","content":"正文"}]}""");
            var result = await SearchAsync(Api(AgentWebSearchProvider.Tavily), handler);
            Assert.True(result.Ok, result.Summary);
            Assert.Equal("POST", handler.Method);
            Assert.Equal("https://api.tavily.com/search", handler.Uri);
            Assert.Equal("keyless", handler.Headers["X-Tavily-Access-Mode"]);
            Assert.DoesNotContain("api_key", handler.Body);
            Assert.Contains("正文", result.Detail);
        }

        [Fact]
        public async Task DeepSeekUsesBearerAndPrefersTheLongSummary() {
            var handler = new FakeHandler("""{"results":[{"title":"D","url":"https://deepseek.example/a","summary":"长摘要","snippet":"短摘要"}]}""");
            var result = await SearchAsync(Api(AgentWebSearchProvider.Deepseek, "ds-key"), handler);
            Assert.True(result.Ok, result.Summary);
            Assert.Equal("POST", handler.Method);
            Assert.Equal("https://api.deepseek.com/v1/tools/search", handler.Uri);
            Assert.Equal("Bearer ds-key", handler.Headers["Authorization"]);
            Assert.Contains("\"count\":5", handler.Body);
            Assert.Contains("长摘要", result.Detail);
        }

        [Theory]
        [InlineData(AgentSearchApiProtocol.Brave, "GET")]
        [InlineData(AgentSearchApiProtocol.Tavily, "POST")]
        [InlineData(AgentSearchApiProtocol.Deepseek, "POST")]
        public async Task CustomProtocolsAreSentToTheConfiguredUrlWithoutAKey(AgentSearchApiProtocol protocol, string method) {
            string body = protocol == AgentSearchApiProtocol.Brave
                ? """{"web":{"results":[{"title":"C","url":"https://custom.example/a","description":"D"}]}}"""
                : """{"results":[{"title":"C","url":"https://custom.example/a","content":"D","summary":"D"}]}""";
            var handler = new FakeHandler(body);
            var result = await SearchAsync(Api(AgentWebSearchProvider.Custom, "", "https://search.example/v1", protocol), handler);
            Assert.True(result.Ok, result.Summary);
            Assert.Equal(method, handler.Method);
            Assert.StartsWith("https://search.example/v1", handler.Uri, StringComparison.Ordinal);
            Assert.False(handler.Headers.ContainsKey("Authorization"));
            Assert.False(handler.Headers.ContainsKey("X-Subscription-Token"));
        }

        [Fact]
        public async Task HttpErrorsAreReportedWithTheStatus() {
            var handler = new FakeHandler("""{"error":"rate limited"}""", HttpStatusCode.TooManyRequests);
            var result = await SearchAsync(Api(AgentWebSearchProvider.Keenable), handler);
            Assert.False(result.Ok);
            Assert.Contains("HTTP 429", result.Summary);
        }

        [Fact]
        public async Task InvalidJsonAndEmptyResultsFailWithoutThrowing() {
            var invalid = await SearchAsync(Api(AgentWebSearchProvider.Keenable), new FakeHandler("not json"));
            Assert.False(invalid.Ok);
            Assert.Contains("无效 JSON", invalid.Summary);

            var empty = await SearchAsync(Api(AgentWebSearchProvider.Keenable), new FakeHandler("""{"results":[]}"""));
            Assert.False(empty.Ok);
            Assert.Contains("没有返回可用结果", empty.Summary);
        }

        [Fact]
        public void FetchValidationRejectsLocalAndPrivateTargets() {
            Assert.Throws<InvalidOperationException>(() => AgentWebTools.Validate(new Uri("http://127.0.0.1/x")));
            Assert.Throws<InvalidOperationException>(() => AgentWebTools.Validate(new Uri("http://10.0.0.8/x")));
            Assert.Throws<InvalidOperationException>(() => AgentWebTools.Validate(new Uri("http://user:pass@example.com/x")));
            Assert.Throws<InvalidOperationException>(() => AgentWebTools.Validate(new Uri("http://example.com:8080/x")));
            Assert.True(AgentWebTools.IsPublic(IPAddress.Parse("1.1.1.1")));
            Assert.False(AgentWebTools.IsPublic(IPAddress.Parse("192.168.1.1")));
        }
    }
}
