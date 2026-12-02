using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using OpenUtau.App.ViewModels.Assistant;
using OpenUtau.App.Views;
using OpenUtau.Core.Assistant.Agents;
using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.UiTest {
    public class AssistantQuestionCardTest {
        sealed class Provider : HttpMessageHandler {
            public const string Question = """
                {"choices":[{"message":{"role":"assistant","tool_calls":[{"id":"question-id","type":"function","function":{
                  "name":"ask_user","arguments":"{\"questions\":[{\"header\":\"目标片段\",\"question\":\"需要调整哪几段？\",\"options\":[{\"label\":\"主歌\",\"description\":\"第一段主歌\"},{\"label\":\"副歌\"}],\"multiple\":true},{\"header\":\"风格\",\"question\":\"还有其他要求吗？\"}]}"}}]}}]}
                """;
            int requests;
            public string? AnswerBody;
            public int Requests => Volatile.Read(ref requests);
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) {
                int call = Interlocked.Increment(ref requests);
                if (call > 1) AnswerBody = await request.Content!.ReadAsStringAsync(token);
                string body = call == 1 ? Question : """{"choices":[{"message":{"role":"assistant","content":"已收到并继续。"}}]}""";
                return new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            }
        }
        static void Click(Window window, Control control) {
            var center = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window);
            Assert.NotNull(center);
            window.MouseDown(center.Value, MouseButton.Left); window.MouseUp(center.Value, MouseButton.Left); HeadlessUi.Flush();
        }
        static void WaitUntil(Func<bool> condition) => Assert.True(SpinWait.SpinUntil(() => {
            HeadlessUi.Flush(); return condition();
        }, TimeSpan.FromSeconds(8)));

        [Fact]
        public void QuestionCardKeepsItsDraftAcrossPagesAndResumesTheOriginalRequest() {
            HeadlessUi.Run(() => {
                MainWindowTest.InitCore();
                var prefs = Preferences.Default;
                var previous = (prefs.AssistantModelRegistry, prefs.AssistantSelectedModelId);
                var dir = System.IO.Directory.CreateTempSubdirectory("question-ui-");
                using var handler = new Provider(); using var http = new HttpClient(handler);
                var config = new AgentModelConfiguration("https://unit.invalid/v1", "unit", "test-key", true) { Id = "question-ui" };
                prefs.AssistantModelRegistry = JsonSerializer.Serialize(new[] { config }); prefs.AssistantSelectedModelId = config.Id;
                using var runtime = new AgentLoopRuntime(SubAgentManager.Shared, DelegateToolPort.Names(),
                    sessions: new AgentSessionStore(dir.FullName), modelFactory: model => new AgentModelClient(model, http));
                using var chat = new AssistantChatViewModel(runtime);
                var panel = new AssistantSidebar(new AssistantSidebarViewModel(chat));
                var window = new Window { Content = panel, Width = 340, Height = 550 };
                try {
                    window.Show(); HeadlessUi.Flush();
                    chat.Input = "请处理工程"; chat.Send();
                    var host = panel.FindControl<ContentControl>("QuestionHost")!;
                    WaitUntil(() => host.Content is AssistantQuestionCard);
                    Assert.True(runtime.IsRunning);
                    Assert.Equal(1, handler.Requests);
                    var card = Assert.IsType<AssistantQuestionCard>(host.Content);
                    var next = card.FindControl<Button>("QuestionNext")!;
                    var opts = card.FindControl<StackPanel>("QuestionOptions")!;
                    Assert.False(next.IsEnabled);
                    foreach (var option in opts.Children.ToArray()) Click(window, option);
                    Assert.All(opts.Children, option => Assert.True(((ToggleButton)option).IsChecked));
                    Click(window, next);
                    Assert.Equal("2/2", card.FindControl<TextBlock>("QuestionPage")!.Text);
                    var input = card.FindControl<TextBox>("QuestionInput")!;
                    input.Text = "不要改音量"; HeadlessUi.Flush();
                    Click(window, card.FindControl<Button>("QuestionBack")!);
                    Assert.All(opts.Children, option => Assert.True(((ToggleButton)option).IsChecked));
                    Click(window, next);
                    Assert.Equal("不要改音量", input.Text);
                    Assert.Equal("提交答案", next.Content);
                    HeadlessUi.SaveScreenshot(window, "AssistantQuestionCard");
                    Click(window, next);
                    WaitUntil(() => !runtime.IsRunning && host.Content == null && chat.Messages.Any(m => m.Text == "已收到并继续。"));
                    Assert.Equal(2, handler.Requests);
                    using var body = JsonDocument.Parse(handler.AnswerBody!);
                    var answer = body.RootElement.GetProperty("messages").EnumerateArray().Last(m => m.GetProperty("role").GetString() == "tool");
                    Assert.Contains("不要改音量", answer.GetProperty("content").GetString());
                    Assert.Contains("主歌", answer.GetProperty("content").GetString());
                    Assert.Contains("副歌", answer.GetProperty("content").GetString());
                    Assert.Single(runtime.Transcript.Where(item => item.Role == "user"));
                } finally {
                    window.Close(); runtime.Cancel(); WaitUntil(() => !runtime.IsRunning);
                    (prefs.AssistantModelRegistry, prefs.AssistantSelectedModelId) = previous; dir.Delete(true);
                }
            });
        }
    }
}
