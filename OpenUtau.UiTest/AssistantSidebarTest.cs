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
using OpenUtau.Core.Assistant.Agents;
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

        static void AssertButtonLabelFits(Button button) {
            Assert.True(double.IsNaN(button.Height), $"'{button.Content}' still has a fixed {button.Height}px height.");
            var probe = new TextBlock {
                Text = Assert.IsType<string>(button.Content), FontFamily = button.FontFamily,
                FontSize = button.FontSize, FontWeight = button.FontWeight,
            };
            probe.Measure(Size.Infinity);
            double width = button.Bounds.Width - button.Padding.Left - button.Padding.Right - button.BorderThickness.Left - button.BorderThickness.Right;
            double height = button.Bounds.Height - button.Padding.Top - button.Padding.Bottom - button.BorderThickness.Top - button.BorderThickness.Bottom;
            Assert.True(width + 1 >= probe.DesiredSize.Width && height + 1 >= probe.DesiredSize.Height,
                $"'{button.Content}' needs {probe.DesiredSize}, but its button only has {width}×{height} for the label.");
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
                    Assert.Null(panel.FindControl<Viewbox>("AssistantMascot"));
                    var heading = panel.GetVisualDescendants().OfType<TextBlock>()
                        .Single(text => text.Text == "智能助手");
                    Assert.True(heading.IsEffectivelyVisible);
                    Assert.True(heading.Bounds.Height > 0);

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

                    Assert.Null(panel.FindControl<RadioButton>("AgentSubagentsTab"));
                    var taskCenter = Assert.IsType<Button>(panel.FindControl<Button>("AgentTaskCenterButton"));
                    Click(window, taskCenter);
                    Assert.True(panel.ViewModel.IsTaskCenterOpen);
                    Assert.Equal(AssistantSidebarTab.Operate, panel.ViewModel.SelectedTab);
                    Assert.True(panel.FindControl<Grid>("AgentsDrawer")!.IsEffectivelyVisible);
                    HeadlessUi.SaveScreenshot(window, "AssistantTaskCenter");
                    Click(window, Assert.IsType<Button>(panel.FindControl<Button>("CloseTaskCenterButton")));
                    Assert.False(panel.ViewModel.IsTaskCenterOpen);
                    Click(window, Assert.IsType<Button>(panel.FindControl<Button>("AssistantTranscribeEntry")));
                    Assert.Equal(AssistantSidebarTab.Transcribe, panel.ViewModel.SelectedTab);
                    Click(window, Assert.IsType<Button>(panel.FindControl<Button>("AssistantBackToChat")));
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
        public void NarrowSidebarKeepsComposerVisibleWithDrawersOpen() {
            HeadlessUi.Run(() => {
                MainWindowTest.InitCore();
                var panel = new AssistantSidebar();
                var window = new Window { Width = 300, Height = 400, Content = panel };
                try {
                    window.Show();
                    panel.ViewModel.Chat.ShowHistory = true;
                    panel.ViewModel.Chat.ShowTools = true;
                    Assert.False(panel.ViewModel.Chat.ShowHistory);
                    HeadlessUi.Flush();
                    var send = panel.FindControl<Button>("AgentSendButton")!;
                    var point = send.TranslatePoint(new Point(send.Bounds.Width, send.Bounds.Height), window)!.Value;
                    Assert.InRange(point.X, 1, window.Bounds.Width);
                    Assert.InRange(point.Y, 1, window.Bounds.Height);
                    Assert.True(panel.FindControl<ScrollViewer>("AgentCommandScroller")!.Viewport.Height > 40);
                    Assert.True(panel.FindControl<TextBox>("AgentToolSearch")!.IsEffectivelyVisible);
                    HeadlessUi.SaveScreenshot(window, "AssistantSidebarCompactCommands");
                } finally { window.Close(); }
            });
        }

        [Fact]
        public void SlashCommandsFilterDraftAndEditWithoutAModel() {
            HeadlessUi.Run(() => {
                MainWindowTest.InitCore();
                var oldContext = AssistantToolRegistry.Context;
                var panel = new AssistantSidebar();
                var window = new Window { Width = 460, Height = 720, Content = panel };
                try {
                    window.Show();
                    var project = DocManager.Inst.Project;
                    var part = new UVoicePart { trackNo = 0, name = "旋律 A", Duration = 1920 };
                    var first = project.CreateNote(60, 29, 60);
                    var second = project.CreateNote(62, 151, 60);
                    part.notes.Add(first);
                    part.notes.Add(second);
                    DocManager.Inst.StartUndoGroup();
                    DocManager.Inst.ExecuteCmd(new AddPartCommand(project, part));
                    DocManager.Inst.EndUndoGroup();
                    panel.UpdateContext(new AssistantContext { Project = project, Part = part, SelectedNotes = new[] { first } });
                    var chat = panel.ViewModel.Chat;
                    var input = panel.FindControl<TextBox>("ChatInputBox")!;
                    input.Text = "/quantize_selection";
                    HeadlessUi.Flush();
                    Assert.True(chat.ShowTools);
                    Assert.False(chat.HasInput);
                    var quantize = panel.GetVisualDescendants().OfType<Button>().Single(b =>
                        Avalonia.Automation.AutomationProperties.GetName(b) == "对齐到十六分音符");
                    Assert.True(double.IsNaN(quantize.Height));
                    Assert.True(quantize.Bounds.Height >= 39, "A title and its description must fit in the same command row.");
                    Click(window, quantize);
                    Assert.False(chat.ShowTools);
                    Assert.Empty(chat.Input);
                    Assert.Equal(0, first.position);
                    Assert.Equal(151, second.position);
                    Assert.Contains("对齐", chat.Messages.Last().Text);
                    DocManager.Inst.Undo();
                    Assert.Equal(29, first.position);

                    var legato = AssistantToolRegistry.InvokeJson("legato_selection", "{}");
                    Assert.True(legato.Ok, legato.Summary);
                    Assert.Equal(151, first.End);
                    DocManager.Inst.Undo();
                    Assert.Equal(60, first.duration);
                    var rename = AssistantToolRegistry.InvokeJson("rename_voice_part", "{\"name\":\"主旋律\"}");
                    Assert.True(rename.Ok, rename.Summary);
                    Assert.Equal("主旋律", part.name);
                    DocManager.Inst.Undo();
                    Assert.Equal("旋律 A", part.name);

                    panel.UpdateContext(new AssistantContext { Project = project, Part = part, SelectedNotes = new[] { second } });
                    var collision = AssistantToolRegistry.InvokeJson("quantize_selection", "{\"denominator\":4}");
                    Assert.False(collision.Ok);
                    Assert.Equal(151, second.position);
                    DocManager.Inst.Undo(); // Remove the test part.

                    input.Text = "/rename_voice_part";
                    HeadlessUi.Flush();
                    var draft = chat.ToolGroups.SelectMany(group => group.Items).Single(item => item.Name == "rename_voice_part");
                    draft.RunCommand.Execute(null);
                    Assert.Contains("rename_voice_part", chat.Input);
                    Assert.False(chat.IsRunning);
                } finally { window.Close(); AssistantToolRegistry.Context = oldContext; }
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
        sealed class TestClassicSinger : USinger {
            public TestClassicSinger() { found = loaded = true; }
            public override string Name => "Test UTAU";
            public override string Id => "test-utau";
            public override USingerType SingerType => USingerType.Classic;
            public override System.Collections.Generic.IList<USubbank> Subbanks => Array.Empty<USubbank>();
        }

        [Fact]
        public void AgentCanCreateTrackAndDrawNotesWithoutPianoRollSelection() {
            HeadlessUi.Run(() => {
                MainWindowTest.InitCore();
                var saved = AssistantToolRegistry.Context;
                var window = new MainWindow { Width = 1280, Height = 800 };
                try {
                    window.Show();
                    var project = OpenUtau.Core.Format.Ustx.Create();
                    DocManager.Inst.ExecuteCmd(new LoadProjectNotification(project));
                    HeadlessUi.Flush();
                    AssistantToolRegistry.Context = new AssistantContext { Project = project };
                    void Invoke(string name, string args) {
                        var result = AssistantToolRegistry.InvokeJson(name, args);
                        Assert.True(result.Ok, result.Summary);
                    }
                    Invoke("add_track", """{"name":"副歌"}""");
                    Invoke("create_voice_part", """{"track":1,"bar":3,"name":"副歌旋律"}""");
                    Invoke("add_notes", """{"part":0,"notes":[{"position":0,"tone":60,"duration":120},{"position":120,"tone":62,"duration":120}]}""");
                    var part = Assert.IsType<UVoicePart>(Assert.Single(project.parts));
                    Assert.Equal(project.timeAxis.BarBeatToTickPos(2, 0), part.position);
                    var inspected = AssistantToolRegistry.InvokeJson("inspect_selection", """{"part":0}""");
                    Assert.True(inspected.Ok, inspected.Summary);
                    using var data = System.Text.Json.JsonDocument.Parse(inspected.Detail!);
                    Assert.Equal(2, data.RootElement.GetProperty("total").GetInt32());
                    Invoke("transpose_notes", """{"part":0,"note_indices":[1],"semitones":2}""");
                    Assert.Equal(new[] { 60, 64 }, part.notes.Select(n => n.tone).ToArray());
                    var invalid = AssistantToolRegistry.InvokeJson("move_notes", """{"part":0,"note_indices":[2],"delta_ticks":30}""");
                    Assert.False(invalid.Ok);
                    Invoke("move_voice_part", """{"part":0,"bar":4}""");
                    Assert.Equal(project.timeAxis.BarBeatToTickPos(3, 0), part.position);
                    Invoke("create_voice_part", """{"track":1,"bar":6,"name":"另一个片段"}""");
                    Assert.False(AssistantToolRegistry.InvokeJson("move_notes", """{"track":1,"all":true,"delta_ticks":20}""").Ok);
                    Assert.Equal(new[] { 0, 120 }, part.notes.Select(n => n.position).ToArray());
                } finally { window.Close(); AssistantToolRegistry.Context = saved; }
            });
        }

        [Fact]
        public void WhisperTuningEditsCurvesAndNoteExpressionsInOneUndo() {
            HeadlessUi.Run(() => {
                MainWindowTest.InitCore();
                var saved = AssistantToolRegistry.Context;
                var window = new MainWindow { Width = 1280, Height = 800 };
                try {
                    window.Show();
                    DocManager.Inst.ExecuteCmd(new LoadProjectNotification(OpenUtau.Core.Format.Ustx.Create()));
                    HeadlessUi.Flush();
                    var project = DocManager.Inst.Project;
                    var track = project.tracks[0];
                    track.Singer = new TestClassicSinger();
                    track.RendererSettings.renderer = OpenUtau.Core.Render.Renderers.CLASSIC;
                    track.RendererSettings.Validate(track);
                    var part = new UVoicePart { trackNo = 0, name = "测试耳语", Duration = 1920 };
                    var picked = project.CreateNote(60, 0, 120);
                    var other = project.CreateNote(62, 120, 120);
                    var pickedAfterGap = project.CreateNote(64, 300, 180);
                    part.notes.Add(picked); part.notes.Add(other); part.notes.Add(pickedAfterGap);
                    var voic = new UCurve(project.expressions["voic"]) { xs = new() { 125, 200 }, ys = new() { 65, 65 } };
                    part.curves.Add(voic);
                    DocManager.Inst.StartUndoGroup();
                    DocManager.Inst.ExecuteCmd(new AddPartCommand(project, part));
                    DocManager.Inst.EndUndoGroup();
                    AssistantToolRegistry.Context = new AssistantContext { Project = project, Part = part };
                    Assert.False(AssistantToolRegistry.InvokeJson("apply_whisper_tuning", "{}").Ok);
                    AssistantToolRegistry.Context = new AssistantContext { Project = project, Part = part, SelectedNotes = new[] { picked, pickedAfterGap } };
                    Assert.False(AssistantToolRegistry.InvokeJson("set_note_expression", """{"abbr":"voic","value":0}""").Ok);
                    var result = AssistantToolRegistry.InvokeJson("apply_whisper_tuning", "{}");
                    Assert.True(result.Ok, result.Summary);
                    Assert.Contains("VOL 未改", result.Summary);
                    int Sample(string abbr, int at) => part.curves.Single(c => c.abbr == abbr).Sample(at);
                    Assert.Equal(0, Sample("voic", 50));
                    Assert.Equal(0, Sample("voic", 360));
                    Assert.Equal(65, Sample("voic", 160));
                    Assert.Equal(25, Sample("brec", 50));
                    Assert.Equal(-100, Sample("tenc", 50));
                    Assert.Equal(0, picked.phonemeExpressions.First(e => e.abbr == "norm").value);
                    Assert.DoesNotContain(other.phonemeExpressions, e => e.abbr == "norm");
                    Assert.DoesNotContain(picked.phonemeExpressions, e => e.abbr == "vol");
                    DocManager.Inst.Undo();
                    Assert.Equal(65, Sample("voic", 160));
                    Assert.Single(part.curves);
                    Assert.DoesNotContain(picked.phonemeExpressions, e => e.abbr == "norm");
                    var boosted = AssistantToolRegistry.InvokeJson("apply_whisper_tuning", """{"vol_boost":10}""");
                    Assert.True(boosted.Ok, boosted.Summary);
                    Assert.Equal(110, picked.phonemeExpressions.First(e => e.abbr == "vol").value);
                    Assert.DoesNotContain(other.phonemeExpressions, e => e.abbr == "vol");
                    DocManager.Inst.Undo();
                    Assert.DoesNotContain(picked.phonemeExpressions, e => e.abbr == "vol");
                    track.RendererSettings.renderer = OpenUtau.Core.Render.Renderers.WORLDLINE_R;
                    track.RendererSettings.Validate(track);
                    var compatibleOnly = AssistantToolRegistry.InvokeJson("apply_whisper_tuning", "{}");
                    Assert.True(compatibleOnly.Ok, compatibleOnly.Summary);
                    Assert.Contains("已跳过：NORM", compatibleOnly.Summary);
                } finally { window.Close(); AssistantToolRegistry.Context = saved; }
            });
        }

        [Fact]
        public void ExtensionSettingsShowsReadOnlyBuiltInWhisperSkill() {
            HeadlessUi.Run(() => {
                MainWindowTest.InitCore();
                var folder = System.IO.Directory.CreateTempSubdirectory("whisper-ui-");
                var window = new AssistantExtensionsDialog(new AgentSkillRegistry(System.IO.Path.Combine(folder.FullName, "skills")),
                    new OpenUtau.Core.Assistant.Extensions.AgentMcpStore(System.IO.Path.Combine(folder.FullName, "mcp.json")),
                    new Preferences.SerializablePreferences(), () => { }, (_, _) => throw new InvalidOperationException("Opening settings must not connect"));
                try {
                    window.Show(); HeadlessUi.Flush();
                    Assert.Contains("耳语调音", window.FindControl<TextBlock>("SkillTitle")!.Text);
                    Assert.Null(window.FindControl<TextBox>("SkillBodyBox"));
                    Assert.Contains("BREC 取 25", window.FindControl<SelectableTextBlock>("SkillBodyText")!.Text);
                    Assert.Equal("添加 skill", window.FindControl<Button>("AddSkillButton")!.Content);
                    Assert.False(window.FindControl<Button>("DeleteSkillButton")!.IsVisible);
                } finally { window.Close(); folder.Delete(true); }
            });
        }

        [Fact]
        public void RendererToolChecksCompatibilityAndCanBeUndone() {
            HeadlessUi.Run(() => {
                MainWindowTest.InitCore();
                var saved = AssistantToolRegistry.Context;
                var window = new MainWindow { Width = 1200, Height = 760 };
                try {
                    window.Show();
                    DocManager.Inst.ExecuteCmd(new LoadProjectNotification(OpenUtau.Core.Format.Ustx.Create()));
                    HeadlessUi.Flush();
                    var project = DocManager.Inst.Project;
                    var track = project.tracks[0];
                    AssistantToolRegistry.Context = new AssistantContext { Project = project };
                    Assert.False(AssistantToolRegistry.InvokeJson("set_track_renderer", """{"track":0,"renderer":"WORLDLINE-R"}""").Ok);
                    Assert.True(AssistantToolRegistry.InvokeJson("add_track", """{"name":"另一个轨道"}""").Ok);
                    track.Singer = new TestClassicSinger();
                    track.RendererSettings.renderer = OpenUtau.Core.Render.Renderers.WORLDLINE_R11;
                    Assert.False(AssistantToolRegistry.InvokeJson("set_track_renderer", """{"renderer":"WORLDLINE-R"}""").Ok);
                    Assert.False(AssistantToolRegistry.InvokeJson("set_track_renderer", """{"track":0,"renderer":"DIFFSINGER"}""").Ok);
                    Assert.Equal(OpenUtau.Core.Render.Renderers.WORLDLINE_R11, track.RendererSettings.renderer);
                    var changed = AssistantToolRegistry.InvokeJson("set_track_renderer", """{"track":0,"renderer":"worldline-r"}""");
                    Assert.True(changed.Ok, changed.Summary);
                    Assert.Equal(OpenUtau.Core.Render.Renderers.WORLDLINE_R, track.RendererSettings.renderer);
                    var info = AssistantToolRegistry.InvokeJson("get_project_info", "{}");
                    Assert.True(info.Ok, info.Summary);
                    using var document = System.Text.Json.JsonDocument.Parse(info.Detail!);
                    var record = document.RootElement.GetProperty("tracks")[0];
                    Assert.Equal("WORLDLINE-R", record.GetProperty("renderer").GetString());
                    Assert.Contains(record.GetProperty("supported_renderers").EnumerateArray(), renderer => renderer.GetString() == "CLASSIC");
                    DocManager.Inst.Undo();
                    Assert.Equal(OpenUtau.Core.Render.Renderers.WORLDLINE_R11, track.RendererSettings.renderer);
                    var fx = AssistantToolRegistry.InvokeJson("set_mix_fx", """{"track":0,"eq_enabled":true,"eq_high_db":3}""");
                    Assert.True(fx.Ok, fx.Summary);
                    Assert.True(track.MixFx.EqEnabled);
                    Assert.Equal(3, track.MixFx.EqHighDb);
                    Assert.Equal(OpenUtau.Core.Render.Renderers.WORLDLINE_R11, track.RendererSettings.renderer);
                    DocManager.Inst.Undo();
                } finally { window.Close(); AssistantToolRegistry.Context = saved; }
            });
        }

        [Fact]
        public void ReasoningPickerShowsDeclaredDiscreteOptionsAndCommitsToSession() {
            HeadlessUi.Run(() => {
                MainWindowTest.InitCore();
                var prefs = Preferences.Default;
                var saved = (prefs.AssistantModelRegistry, prefs.AssistantSelectedModelId, prefs.ThemeName, prefs.FollowSystemTheme);
                var directory = System.IO.Directory.CreateTempSubdirectory("agent-effort-ui-");
                try {
                    prefs.FollowSystemTheme = false;
                    prefs.ThemeName = "Dark";
                    OpenUtau.App.App.SetTheme();
                    var config = new AgentModelConfiguration("https://unit.invalid/v1", "示例模型", "unit-key", true) {
                        Id = "effort-ui", Provider = "测试渠道", ReasoningEfforts = new[] { "low", "medium", "high", "custom" },
                    };
                    prefs.AssistantModelRegistry = System.Text.Json.JsonSerializer.Serialize(new[] { config });
                    prefs.AssistantSelectedModelId = config.Id;
                    using var runtime = new AgentLoopRuntime(SubAgentManager.Shared, DelegateToolPort.Names(),
                        sessions: new AgentSessionStore(directory.FullName), modelFactory: _ => throw new InvalidOperationException("Changing effort must not call a model"));
                    using var chat = new AssistantChatViewModel(runtime) { IsEffortOpen = true };
                    var picker = new ReasoningEffortPopover(chat);
                    var window = new Window { Width = 300, SizeToContent = SizeToContent.Height, Content = picker, RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark };
                    try {
                        HeadlessUi.Errors.Clear();
                        window.Show(); HeadlessUi.Flush();
                        var levels = picker.FindControl<StackPanel>("EffortItems")!.Children.OfType<Button>().ToArray();
                        Assert.Equal(5, levels.Length);
                        Assert.Equal("跟随模型设置，已选中", Avalonia.Automation.AutomationProperties.GetName(levels[0]));
                        Assert.True(levels[0].GetVisualDescendants().OfType<PathIcon>().Single().Data != null);
                        Assert.All(levels, level => Assert.True(level.Bounds.Height >= 36));
                        bool hide = false;
                        picker.HideRequested += (_, _) => hide = true;
                        Click(window, levels[3]);
                        Assert.True(hide);
                        Assert.Equal("high", runtime.CurrentModel?.ReasoningEffort);
                        window.Content = picker = new ReasoningEffortPopover(chat);
                        HeadlessUi.Flush();
                        window.MouseMove(new Point(4, 4));
                        HeadlessUi.Flush();
                        HeadlessUi.SaveScreenshot(window, "AssistantReasoningPicker");
                        var current = picker.FindControl<StackPanel>("EffortItems")!.Children.OfType<Button>().Single(b => b.Classes.Contains("selected"));
                        Assert.Equal("高，已选中", Avalonia.Automation.AutomationProperties.GetName(current));
                        var modelButton = picker.FindControl<Button>("ModelButton")!;
                        Click(window, modelButton);
                        Assert.True(chat.IsModelListOpen);
                        Click(window, picker.FindControl<Button>("BackToEffortButton")!);
                        Assert.False(chat.IsModelListOpen);
                        Assert.Empty(HeadlessUi.Errors.Snapshot());
                    } finally { window.Close(); }
                } finally {
                    (prefs.AssistantModelRegistry, prefs.AssistantSelectedModelId, prefs.ThemeName, prefs.FollowSystemTheme) = saved;
                    OpenUtau.App.App.SetTheme();
                    directory.Delete(true);
                }
            });
        }

        [Fact]
        public void ModelServiceShowsChannelsAndSeparateModelAssignments() {
            HeadlessUi.Run(() => {
                MainWindowTest.InitCore();
                var prefs = Preferences.Default;
                var saved = (prefs.AssistantModelRegistry, prefs.AssistantModelChannels, prefs.AssistantSummaryModelId,
                    prefs.AssistantSelectedModelId, prefs.AssistantSubAgentModels);
                var channel = new AgentModelChannel("test-channel", "Studio Local", "http://localhost:11434/v1", AllowAnonymous: true);
                var model = new AgentModelConfiguration("", "unit", "", true) { Id = "visual-test", ChannelId = channel.Id };
                try {
                    prefs.AssistantModelChannels = System.Text.Json.JsonSerializer.Serialize(new[] { channel });
                    prefs.AssistantModelRegistry = System.Text.Json.JsonSerializer.Serialize(new[] { model });
                    prefs.AssistantSelectedModelId = prefs.AssistantSummaryModelId = model.Id;
                    prefs.AssistantSubAgentModels = "[]";
                    HeadlessUi.Errors.Clear();
                    var overview = new AssistantModelDialog();
                    var editor = new AssistantChannelDialog(channel);
                    overview.Show(); editor.Show();
                    try {
                        HeadlessUi.Flush();
                        Assert.Equal("Studio Local", editor.FindControl<TextBox>("ChannelNameBox")?.Text);
                        Assert.Single(overview.FindControl<ItemsControl>("ChannelList")!.Items);
                        Assert.Single(editor.FindControl<ItemsControl>("ChannelModelList")!.Items);
                        Assert.NotNull(overview.FindControl<ComboBox>("SummaryModelBox")!.SelectedItem);
                        Assert.Empty(HeadlessUi.Errors.Snapshot());
                        HeadlessUi.SaveScreenshot(overview, "AssistantModelChannels");
                        HeadlessUi.SaveScreenshot(editor, "AssistantChannelEditor");
                        overview.Width = overview.MinWidth;
                        editor.Width = editor.MinWidth;
                        HeadlessUi.Flush();
                        foreach (var button in new Window[] { overview, editor }.SelectMany(current => current.GetVisualDescendants().OfType<Button>())
                            .Where(button => button.IsEffectivelyVisible && button.Content is string text && text.Length > 1)) {
                            AssertButtonLabelFits(button);
                        }
                    } finally { editor.Close(); overview.Close(); }
                } finally {
                    (prefs.AssistantModelRegistry, prefs.AssistantModelChannels, prefs.AssistantSummaryModelId,
                        prefs.AssistantSelectedModelId, prefs.AssistantSubAgentModels) = saved;
                }
            });
        }

        [Fact]
        public void ChatAndCatalogRequireValidModelConfiguration() {
            HeadlessUi.Run(() => {
                MainWindowTest.InitCore();
                var prefs = Preferences.Default;
                var previous = prefs.AssistantModelRegistry;
                var directory = System.IO.Directory.CreateTempSubdirectory("agent-ui-");
                var model = new AgentModelConfiguration("https://example.invalid/v1", "test-model", "", true) { Id = "test" };
                void Configure(AgentModelConfiguration entry) => prefs.AssistantModelRegistry = System.Text.Json.JsonSerializer.Serialize(new[] { entry });
                void WaitFor(Func<bool> ready) {
                    Assert.True(SpinWait.SpinUntil(() => { HeadlessUi.Flush(); return ready(); }, TimeSpan.FromSeconds(5)));
                }
                try {
                    Configure(model);
                    int requests = 0;
                    using var chat = new AssistantChatViewModel(new AgentLoopRuntime(SubAgentManager.Shared,
                        DelegateToolPort.Names(), sessions: new AgentSessionStore(directory.FullName), modelFactory: _ => {
                            requests++;
                            throw new AgentModelException("模型请求失败", 502, "mock provider detail");
                        }));
                    Assert.False(chat.IsModelConfigured);
                    chat.Input = "测试指令";
                    chat.Send();
                    WaitFor(() => chat.Messages.LastOrDefault()?.IsError == true);
                    Assert.Contains("API Key", chat.Messages.Last().Text);
                    Assert.Equal("测试指令", chat.Input);
                    Assert.Equal(0, requests);
                    chat.NewSessionAsync().GetAwaiter().GetResult();
                    WaitFor(() => chat.IsEmpty);
                    Assert.Empty(chat.Input);
                    var tool = chat.ToolGroups.SelectMany(group => group.Items).First(item => item.Name == "get_project_info");
                    tool.RunCommand.Execute(null);
                    Assert.Contains("get_project_info", chat.Input);
                    Assert.Empty(chat.Messages);
                    Assert.Equal(0, requests);
                    Configure(model with { ApiKey = "unit-key" });
                    chat.RefreshModelStatus();
                    Assert.True(chat.IsModelConfigured);
                    chat.Input = "测试指令";
                    chat.Send();
                    WaitFor(() => chat.Messages.LastOrDefault()?.HasDiagnostic == true);
                    Assert.Contains("mock provider detail", chat.Messages.Last().Diagnostic);
                    Assert.Equal(1, requests);
                    Assert.DoesNotContain("mock provider detail", string.Concat(System.IO.Directory.GetFiles(directory.FullName).Select(System.IO.File.ReadAllText)));
                    Configure(model with { Endpoint = "not-an-address", ApiKey = "unit-key" });
                    chat.RefreshModelStatus();
                    Assert.False(chat.IsModelConfigured);
                    Assert.Contains("地址", chat.ModelStatus);
                } finally { prefs.AssistantModelRegistry = previous; directory.Delete(true); }
            });
        }

        [Fact]
        public void QueueCanRemoveOneWaitingRequestWithoutStoppingActiveTurn() {
            HeadlessUi.Run(() => {
                MainWindowTest.InitCore();
                var prefs = Preferences.Default;
                var previous = prefs.AssistantModelRegistry;
                var directory = System.IO.Directory.CreateTempSubdirectory("agent-queue-");
                using var release = new ManualResetEventSlim();
                using var started = new ManualResetEventSlim();
                try {
                    prefs.AssistantModelRegistry = System.Text.Json.JsonSerializer.Serialize(new[] {
                        new AgentModelConfiguration("https://example.invalid/v1", "unit", "test-key", true) { Id = "queue-test" },
                    });
                    using var runtime = new AgentLoopRuntime(SubAgentManager.Shared, DelegateToolPort.Names(),
                        sessions: new AgentSessionStore(directory.FullName), modelFactory: _ => {
                        started.Set(); release.Wait(TimeSpan.FromSeconds(5)); throw new AgentModelException("Mock failure");
                    });
                    try {
                        runtime.Send("运行中");
                        Assert.True(started.Wait(TimeSpan.FromSeconds(5)));
                        runtime.Send("移除这条");
                        runtime.Send("保留这条");
                        var item = runtime.QueuedInputs[0];
                        Assert.True(runtime.RemoveQueuedInput(item.Id));
                        Assert.False(runtime.RemoveQueuedInput(item.Id));
                        Assert.Equal("保留这条", Assert.Single(runtime.QueuedInputs).Text);
                        Assert.True(runtime.IsRunning);
                    } finally {
                        runtime.Cancel();
                        release.Set();
                        Assert.True(SpinWait.SpinUntil(() => !runtime.IsRunning, TimeSpan.FromSeconds(5)));
                    }
                } finally { prefs.AssistantModelRegistry = previous; directory.Delete(true); }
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
