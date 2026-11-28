using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using OpenUtau.App.Views;
using OpenUtau.App.ViewModels.Assistant;
using OpenUtau.Core;
using OpenUtau.Core.Assistant;
using OpenUtau.Core.Assistant.Transcribe;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.UiTest {
    /// <summary>
    /// NEXTUTAU 的 AI 侧边栏冒烟测试：真正的主窗口、真正点击、真正的工具调用。
    /// 侧边栏 XAML 的绑定错误会被 <see cref="HeadlessUi.Errors"/> 捕获，所以这里也顺带
    /// 验证「没有静默失败的绑定」。
    /// </summary>
    public class AssistantSidebarTest {
        static void Click(Window window, Control target) {
            var center = target.TranslatePoint(
                new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), window);
            Assert.NotNull(center);
            window.MouseDown(center.Value, MouseButton.Left);
            window.MouseUp(center.Value, MouseButton.Left);
            HeadlessUi.Flush();
        }

        [Fact]
        public void ToggleOpensAssistantSidebar() {
            HeadlessUi.Run(() => {
                MainWindowTest.InitCore();
                HeadlessUi.Errors.Clear();
                var window = new MainWindow { Width = 1440, Height = 900 };
                try {
                    window.Show();
                    window.InitProject();
                    HeadlessUi.Flush();

                    var toggle = window.FindControl<Button>("AssistantToggleButton");
                    Assert.NotNull(toggle);
                    var panel = window.FindControl<AssistantSidebar>("AssistantPanel");
                    Assert.NotNull(panel);
                    Assert.False(panel.IsVisible);

                    Click(window, toggle);

                    Assert.True(panel.IsVisible, "点击后侧边栏没有显示");
                    Assert.True(panel.Bounds.Width > 200, $"侧边栏宽度异常: {panel.Bounds.Width}");
                    var mascot = panel.FindControl<Viewbox>("AssistantMascot");
                    Assert.NotNull(mascot);
                    Assert.True(mascot.IsEffectivelyVisible);
                    Assert.True(mascot.Bounds.Width > 40 && mascot.Bounds.Height > 20);
                    Assert.True(panel.ViewModel.Chat.IsMascotIdle);

                    var errors = HeadlessUi.Errors.Snapshot();
                    Assert.True(errors.Count == 0, "侧边栏打开时报错:\n" + string.Join("\n", errors));
                } finally {
                    HeadlessUi.Flush();
                    HeadlessUi.SaveScreenshot(window, nameof(ToggleOpensAssistantSidebar));
                    window.Close();
                }
            });
        }

        [Fact]
        public void SidebarTabsAndComposerStayUsable() {
            HeadlessUi.Run(() => {
                MainWindowTest.InitCore();
                HeadlessUi.Errors.Clear();
                var window = new MainWindow { Width = 1280, Height = 800 };
                try {
                    window.Show();
                    window.InitProject();
                    HeadlessUi.Flush();
                    Click(window, Assert.IsType<Button>(window.FindControl<Button>("AssistantToggleButton")));
                    var panel = Assert.IsType<AssistantSidebar>(window.FindControl<AssistantSidebar>("AssistantPanel"));
                    Assert.True(panel.IsVisible);
                    var composer = Assert.IsType<TextBox>(panel.FindControl<TextBox>("ChatInputBox"));
                    Assert.True(composer.IsEffectivelyVisible);
                    Assert.True(composer.Bounds.Height >= 40);

                    var agents = Assert.IsType<RadioButton>(panel.FindControl<RadioButton>("AgentSubagentsTab"));
                    var transcribe = Assert.IsType<RadioButton>(panel.FindControl<RadioButton>("AgentTranscribeTab"));
                    var operate = Assert.IsType<RadioButton>(panel.FindControl<RadioButton>("AgentOperateTab"));
                    Click(window, agents);
                    Assert.Equal(AssistantSidebarTab.Agents, panel.ViewModel.SelectedTab);
                    Click(window, transcribe);
                    Assert.Equal(AssistantSidebarTab.Transcribe, panel.ViewModel.SelectedTab);
                    Click(window, operate);
                    Assert.Equal(AssistantSidebarTab.Operate, panel.ViewModel.SelectedTab);
                    HeadlessUi.Flush();
                    Assert.True(composer.IsEffectivelyVisible);

                    var errors = HeadlessUi.Errors.Snapshot();
                    Assert.True(errors.Count == 0, "侧栏交互报错:\n" + string.Join("\n", errors));
                    HeadlessUi.SaveScreenshot(window, nameof(SidebarTabsAndComposerStayUsable));
                } finally {
                    window.Close();
                }
            });
        }

        [Fact]
        public void SidebarUsesBothLightAndDarkThemes() {
            HeadlessUi.Run(() => {
                MainWindowTest.InitCore();
                HeadlessUi.Errors.Clear();
                var prefs = Preferences.Default;
                var originalTheme = prefs.ThemeName;
                var originalFollow = prefs.FollowSystemTheme;
                var window = new MainWindow { Width = 1280, Height = 800 };
                try {
                    prefs.FollowSystemTheme = false;
                    prefs.ThemeName = "Light";
                    OpenUtau.App.App.SetTheme();
                    window.Show();
                    window.InitProject();
                    HeadlessUi.Flush();
                    Click(window, Assert.IsType<Button>(window.FindControl<Button>("AssistantToggleButton")));
                    Assert.Equal(Avalonia.Styling.ThemeVariant.Light, window.ActualThemeVariant);
                    HeadlessUi.SaveScreenshot(window, "AgentsSidebarLight");

                    prefs.ThemeName = "Dark";
                    OpenUtau.App.App.SetTheme();
                    HeadlessUi.Flush();
                    Assert.Equal(Avalonia.Styling.ThemeVariant.Dark, window.ActualThemeVariant);
                    Assert.True(Assert.IsType<AssistantSidebar>(
                        window.FindControl<AssistantSidebar>("AssistantPanel")).IsVisible);
                    HeadlessUi.SaveScreenshot(window, "AgentsSidebarDark");
                    var errors = HeadlessUi.Errors.Snapshot();
                    Assert.True(errors.Count == 0, "主题切换报错:\n" + string.Join("\n", errors));
                } finally {
                    window.Close();
                    prefs.ThemeName = originalTheme;
                    prefs.FollowSystemTheme = originalFollow;
                    OpenUtau.App.App.SetTheme();
                }
            });
        }

        [Fact]
        public void ToolRegistryExposesCatalog() {
            HeadlessUi.Run(() => {
                MainWindowTest.InitCore();
                var specs = AssistantToolRegistry.Specs;
                Assert.True(specs.Count >= 22, $"工具太少: {specs.Count}");
                Assert.All(specs, spec => {
                    Assert.False(string.IsNullOrWhiteSpace(spec.Name));
                    Assert.False(string.IsNullOrWhiteSpace(spec.Title));
                    Assert.False(string.IsNullOrWhiteSpace(spec.Description));
                    Assert.False(string.IsNullOrWhiteSpace(spec.ParametersSchemaJson));
                });
                // 五个类别都要有工具，侧边栏的分组才不会空着。
                // （Transcribe 类别走侧边栏的专用扒谱页，不注册成同步工具。）
                var required = new[] {
                    AssistantToolCategory.Edit,
                    AssistantToolCategory.Tuning,
                    AssistantToolCategory.Mix,
                    AssistantToolCategory.Track,
                    AssistantToolCategory.Project,
                };
                Assert.All(required, category =>
                    Assert.Contains(specs, spec => spec.Category == category));
            });
        }

        [Fact]
        public void ToolsEditTheLiveProject() {
            HeadlessUi.Run(() => {
                MainWindowTest.InitCore();
                var window = new MainWindow { Width = 1440, Height = 900 };
                try {
                    window.Show();
                    window.InitProject();
                    HeadlessUi.Flush();
                    var project = DocManager.Inst.Project;
                    Assert.NotNull(project);

                    var info = AssistantToolRegistry.InvokeJson("get_project_info", "{}");
                    Assert.True(info.Ok, info.Summary);

                    var bpm = AssistantToolRegistry.InvokeJson("set_bpm", "{\"bpm\":138}");
                    Assert.True(bpm.Ok, bpm.Summary);
                    Assert.Equal(138, project.tempos[0].bpm, 3);

                    int tracksBefore = project.tracks.Count;
                    var addTrack = AssistantToolRegistry.InvokeJson(
                        "add_track", "{\"name\":\"NEXTUTAU 轨道\"}");
                    Assert.True(addTrack.Ok, addTrack.Summary);
                    Assert.Equal(tracksBefore + 1, project.tracks.Count);

                    var volume = AssistantToolRegistry.InvokeJson(
                        "set_track_volume", "{\"track\":0,\"db\":-3}");
                    Assert.True(volume.Ok, volume.Summary);
                    Assert.Equal(-3, project.tracks[0].Volume, 3);

                    // 未知工具必须是中文失败，而不是异常。
                    var unknown = AssistantToolRegistry.InvokeJson("no_such_tool", "{}");
                    Assert.False(unknown.Ok);
                    Assert.Contains("未知工具", unknown.Summary);
                } finally {
                    HeadlessUi.Flush();
                    window.Close();
                }
            });
        }
        sealed class CountingPlanner : IAssistantPlanner {
            public int Calls { get; private set; }
            public string Id => "test";
            public string Name => "test";
            public bool CanHandle(string instruction, AssistantContext context) => true;
            public Task<AssistantPlan> PlanAsync(string instruction, AssistantContext context, CancellationToken cancellationToken) {
                Calls++;
                return Task.FromResult(AssistantPlan.Empty("测试规划器"));
            }
        }

        [Fact]
        public void ChatAndCatalogRequireValidModelConfiguration() {
            HeadlessUi.Run(() => {
                MainWindowTest.InitCore();
                var prefs = Preferences.Default;
                var previous = (prefs.AssistantUseLlm, prefs.AssistantLlmEndpoint,
                    prefs.AssistantLlmModel, prefs.AssistantLlmKey);
                var oldContext = AssistantToolRegistry.Context;
                try {
                    prefs.AssistantUseLlm = true;
                    prefs.AssistantLlmEndpoint = "https://example.invalid/v1";
                    prefs.AssistantLlmModel = "test-model";
                    prefs.AssistantLlmKey = string.Empty;
                    var chat = new AssistantChatViewModel();
                    chat.UpdateContext(new AssistantContext { Project = new UProject() });
                    var planner = new CountingPlanner();
                    chat.SetPlanner(planner);

                    Assert.False(chat.IsModelConfigured);
                    Assert.Contains("API Key", chat.ModelStatus);
                    chat.Input = "测试指令";
                    chat.SendInputAsync().GetAwaiter().GetResult();
                    Assert.Equal("测试指令", chat.Input); // 未配置时保留草稿，避免输入丢失。
                    Assert.Equal(0, planner.Calls);
                    Assert.Contains("API Key", chat.Messages.Last().Text);
                    Assert.True(chat.IsMascotError);
                    string configuredEndpoint = prefs.AssistantLlmEndpoint;
                    chat.NewSession();
                    Assert.Empty(chat.Messages);
                    Assert.True(chat.IsEmpty);
                    Assert.Empty(chat.Input);
                    Assert.True(chat.IsMascotIdle);
                    Assert.Equal(configuredEndpoint, prefs.AssistantLlmEndpoint);

                    var tool = chat.ToolGroups.SelectMany(group => group.Items)
                        .First(item => item.Name == "get_project_info");
                    tool.RunCommand.Execute(null);
                    Assert.Contains("API Key", chat.Messages.Last().Text);
                    Assert.Empty(chat.Messages.Last().Steps);

                    prefs.AssistantLlmKey = "test-key";
                    chat.RefreshModelStatus();
                    Assert.True(chat.IsModelConfigured);
                    Assert.Contains("未验证", chat.ModelStatus);
                    chat.RunAsync("测试指令").GetAwaiter().GetResult();
                    Assert.Equal(1, planner.Calls);
                    Assert.Equal("测试规划器", chat.Messages.Last().Text);

                    prefs.AssistantLlmEndpoint = "not-an-address";
                    chat.RefreshModelStatus();
                    Assert.False(chat.IsModelConfigured);
                    chat.RunAsync("测试指令").GetAwaiter().GetResult();
                    Assert.Equal(1, planner.Calls);
                    Assert.Contains("地址", chat.Messages.Last().Text);
                } finally {
                    (prefs.AssistantUseLlm, prefs.AssistantLlmEndpoint,
                        prefs.AssistantLlmModel, prefs.AssistantLlmKey) = previous;
                    AssistantToolRegistry.Context = oldContext;
                }
            });
        }

        [Fact]
        public void RmvpeTranscribeProducesNotes() {
            HeadlessUi.Run(() => {
                MainWindowTest.InitCore();
                var window = new MainWindow { Width = 1440, Height = 900 };
                try {
                    window.Show();
                    window.InitProject();
                    HeadlessUi.Flush();
                    var project = DocManager.Inst.Project;
                    Assert.NotNull(project);

                    // Optional local integration fixture; personal audio is never part of the repository.
                    string? audio = Environment.GetEnvironmentVariable("NEXTUTAU_TEST_AUDIO");
                    if (string.IsNullOrWhiteSpace(audio) || !System.IO.File.Exists(audio)) {
                        return;
                    }

                    var request = new AssistantTranscribeRequest {
                        AudioPath = audio,
                        Target = TranscribeTarget.NewTrack,
                        MinNoteMs = 80,
                        SplitSemitones = 0.7,
                        Quantize = true,
                        QuantizeDivisor = 16,
                        DefaultLyric = "a",
                    };
                    var service = AssistantTranscribeService.Shared;
                    var result = System.Threading.Tasks.Task
                        .Run(() => service.TranscribeAsync(
                            request, project, null, System.Threading.CancellationToken.None))
                        .GetAwaiter().GetResult();

                    Assert.True(result.Ok, $"{result.Summary} / {result.Detail}");
                    Assert.True(result.Notes.Count > 100, $"扒出的音符太少: {result.Notes.Count}");
                    Assert.All(result.Notes, note => {
                        Assert.True(note.Duration > 0);
                        Assert.InRange(note.Tone, 0, 127);
                    });
                } finally {
                    HeadlessUi.Flush();
                    window.Close();
                }
            });
        }
    }
}
