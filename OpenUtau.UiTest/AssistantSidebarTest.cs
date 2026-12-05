using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using OpenUtau.App.Views;
using OpenUtau.App.ViewModels;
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
                    ((MainWindowViewModel)window.DataContext!).Page = 1;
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
        public void WelcomePageHidesAndGuardsTheAssistantButKeepsItsDraft() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var window = new MainWindow { Width = 1280, Height = 800 };
            try {
                window.Show();
                window.InitProject();
                var model = (MainWindowViewModel)window.DataContext!;
                var toggle = window.FindControl<Button>("AssistantToggleButton")!;
                var sidebar = window.FindControl<AssistantSidebar>("AssistantPanel")!;
                var chat = sidebar.ViewModel.Chat;
                void RequestOpen() => toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                model.Page = 0;
                HeadlessUi.Flush();
                Assert.False(toggle.IsEffectivelyVisible);
                RequestOpen();
                Assert.False(sidebar.IsVisible);

                model.Page = 1;
                HeadlessUi.Flush();
                Assert.True(toggle.IsEffectivelyVisible);
                RequestOpen();
                Assert.True(sidebar.IsVisible);
                chat.Input = "Keep this draft";

                // Leave during the open animation: it must not reclaim focus or reopen.
                model.Page = 0;
                HeadlessUi.Flush();
                Assert.False(toggle.IsEffectivelyVisible);
                Assert.False(sidebar.IsVisible);
                Assert.False(toggle.Classes.Contains("active"));
                Assert.Null(AssistantToolRegistry.Context?.Project);
                RequestOpen();
                Assert.False(sidebar.IsVisible);

                model.Page = 1;
                HeadlessUi.Flush();
                Assert.False(sidebar.IsVisible);
                RequestOpen();
                Assert.True(sidebar.IsVisible);
                Assert.Equal("Keep this draft", chat.Input);
            } finally { window.Close(); }
        });

        [Fact]
        public void SidebarTabsAndComposerStayUsable() {
            HeadlessUi.Run(() => {
                MainWindowTest.InitCore();
                HeadlessUi.Errors.Clear();
                var window = new MainWindow { Width = 1280, Height = 800 };
                try {
                    window.Show();
                    window.InitProject();
                    ((MainWindowViewModel)window.DataContext!).Page = 1;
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
                    DocManager.Inst.ExecuteCmd(new LoadProjectNotification(OpenUtau.Core.Format.Ustx.Create()));
                    HeadlessUi.Flush();
                    var project = DocManager.Inst.Project;
                    var part = new UVoicePart { trackNo = 0, name = "旋律 A", Duration = 1920 };
                    var first = project.CreateNote(60, 29, 60);
                    var second = project.CreateNote(62, 151, 60);
                    part.notes.Add(first);
                    part.notes.Add(second);
                    DocManager.Inst.StartUndoGroup();
                    DocManager.Inst.ExecuteCmd(new AddPartCommand(project, part));
                    DocManager.Inst.EndUndoGroup();
                    var context = new AssistantContext { Project = project, Part = part, SelectedNotes = new[] { first } };
                    panel.UpdateContext(context);
                    var chat = panel.ViewModel.Chat;
                    chat.RefreshContext = () => panel.UpdateContext(context);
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
                    var result = Assert.Single(chat.Messages);
                    Assert.False(result.IsError, result.Text);
                    Assert.Contains("对齐", result.Text);
                    Assert.Equal(0, first.position);
                    Assert.Equal(151, second.position);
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
                    ((MainWindowViewModel)window.DataContext!).Page = 1;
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
        public void TrackTimeRangeCutCopyPasteAndUndoKeepOtherContentInPlace() {
            HeadlessUi.Run(() => {
                MainWindowTest.InitCore();
                var project = OpenUtau.Core.Format.Ustx.Create();
                var doc = DocManager.Inst;
                var saved = AssistantToolRegistry.Context;
                var notesClipboard = doc.NotesClipboard;
                var temporary = System.IO.Directory.CreateTempSubdirectory("nextutau-range-test-");
                try {
                    doc.ExecuteCmd(new LoadProjectNotification(project));
                    project.tracks.Add(new UTrack(project) { TrackNo = 1 });
                    var original = new UVoicePart { name = "主唱", position = 0, trackNo = 0, Duration = 600 };
                    foreach (int position in new[] { 20, 180, 350 }) original.notes.Add(project.CreateNote(60, position, 100));
                    var untouched = new UVoicePart { name = "和声", position = 260, trackNo = 1, Duration = 500 };
                    var wavePath = System.IO.Path.Combine(temporary.FullName, "test.wav");
                    OpenUtau.Core.Format.Wave.WriteMono16Wav(wavePath, new float[44100]);
                    var audio = new UWavePart { FilePath = wavePath, trackNo = 0, position = 960 };
                    audio.Load(project); audio.Peaks.GetAwaiter().GetResult(); audio.Validate(new ValidateOptions(), project, project.tracks[0]);
                    doc.StartUndoGroup();
                    doc.ExecuteCmd(new AddPartCommand(project, original)); doc.ExecuteCmd(new AddPartCommand(project, untouched));
                    doc.ExecuteCmd(new AddPartCommand(project, audio)); doc.EndUndoGroup();
                    AssistantToolRegistry.Context = new AssistantContext { Project = project };
                    void Call(string name, string args) { var result = AssistantToolRegistry.InvokeJson(name, args); Assert.True(result.Ok, result.Summary); }

                    Call("copy_track_range", """{"track":0,"start_tick":100,"end_tick":400}""");
                    Assert.Equal(3, project.parts.Count);
                    Call("paste_track_range", """{"track":1,"tick":1000}""");
                    var pasted = Assert.IsType<UVoicePart>(project.parts.Last());
                    Assert.Equal(1000, pasted.position);
                    Assert.Equal(300, pasted.Duration);
                    Assert.Equal(new[] { 0, 80, 250 }, pasted.notes.Select(n => n.position));
                    Assert.Equal(new[] { 20, 100, 50 }, pasted.notes.Select(n => n.duration));
                    doc.Undo();
                    Call("delete_track_range", """{"track":0,"start_tick":100,"end_tick":400}""");
                    var fragments = project.parts.OfType<UVoicePart>().Where(x => x.trackNo == 0).OrderBy(x => x.position).ToArray();
                    Assert.Equal(2, fragments.Length);
                    Assert.Equal(100, fragments[0].End);
                    Assert.Equal(400, fragments[1].position);
                    Assert.Equal(50, Assert.Single(fragments[1].notes).duration);
                    Assert.Contains(untouched, project.parts);
                    Assert.Same(audio, project.parts.Single(x => x is UWavePart));
                    doc.Undo();
                    Assert.Same(original, project.parts[0]);

                    Call("delete_track_range", """{"track":0,"start_seconds":1.25,"end_seconds":1.50}""");
                    var waveFragments = project.parts.OfType<UWavePart>().OrderBy(x => x.position).ToArray();
                    Assert.Equal(2, waveFragments.Length);
                    Assert.Equal(project.timeAxis.MsPosToTickPos(1250), waveFragments[0].End);
                    Assert.Equal(project.timeAxis.MsPosToTickPos(1500), waveFragments[1].position);
                    Assert.All(waveFragments, x => Assert.Equal(wavePath, x.FilePath));
                    Assert.Same(audio.Samples, waveFragments[1].Samples);
                    Assert.Equal(500, waveFragments[1].GetSkipMs(project), 2);
                    doc.Undo();
                    Assert.Same(audio, project.parts[2]);

                    Call("copy_notes", """{"part":0,"note_indices":[1]}""");
                    Call("paste_notes", """{"part":1,"tick":700}""");
                    Assert.Equal(440, Assert.Single(untouched.notes).position);
                    doc.Undo();
                    Assert.Empty(untouched.notes);
                } finally {
                    doc.NotesClipboard = notesClipboard;
                    doc.ExecuteCmd(new LoadProjectNotification(OpenUtau.Core.Format.Ustx.Create()));
                    AssistantToolRegistry.Context = saved;
                    temporary.Delete(true);
                }
            });
        }

        [Fact]
        public void AssistantAttachmentIsNotSentAndSpaceDoesNotTriggerTransport() {
            HeadlessUi.Run(() => {
                MainWindowTest.InitCore();
                var project = OpenUtau.Core.Format.Ustx.Create();
                var doc = DocManager.Inst;
                var window = new MainWindow { Width = 1100, Height = 750 };
                try {
                    window.Show(); doc.ExecuteCmd(new LoadProjectNotification(project)); HeadlessUi.Flush();
                    ((MainWindowViewModel)window.DataContext!).Page = 1;
                    var part = new UVoicePart { name = "参考唱段", Duration = 480, trackNo = 0 };
                    var note = project.CreateNote(60, 0, 120);
                    part.notes.Add(note);
                    doc.StartUndoGroup(); doc.ExecuteCmd(new AddPartCommand(project, part)); doc.EndUndoGroup();
                    var panel = window.FindControl<AssistantSidebar>("AssistantPanel")!;
                    window.AddPianoRollNotesToAssistant(part, new[] { note });
                    Assert.True(SpinWait.SpinUntil(() => { HeadlessUi.Flush(); return panel.ViewModel.Chat.HasNoteAttachment; }, 5000));
                    Assert.Contains("参考唱段", panel.ViewModel.Chat.NoteAttachmentLabel);
                    Assert.Empty(panel.ViewModel.Chat.Messages);
                    var input = panel.FindControl<TextBox>("ChatInputBox")!;
                    Assert.True(input.Focus());
                    HeadlessUi.Flush();
                    // The window's routed handler must leave Space unhandled; text input is a separate event.
                    var space = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Space, Source = input };
                    typeof(MainWindow).GetMethod("OnKeyDown", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly)!
                        .Invoke(window, new object[] { window, space });
                    Assert.False(space.Handled);
                    input.Text = "audio";
                    input.CaretIndex = input.Text.Length;
                    window.KeyTextInput(" ");
                    HeadlessUi.Flush();
                    Assert.Equal("audio ", input.Text);
                } finally {
                    doc.ExecuteCmd(new LoadProjectNotification(OpenUtau.Core.Format.Ustx.Create()));
                    window.Close();
                }
            });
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
                    Assert.Equal(75, Sample("voic", 50));
                    Assert.Equal(75, Sample("voic", 360));
                    Assert.Equal(65, Sample("voic", 160));
                    Assert.Equal(20, Sample("brec", 50));
                    Assert.Equal(-20, Sample("tenc", 50));
                    Assert.Equal(69, picked.phonemeExpressions.First(e => e.abbr == "norm").value);
                    Assert.DoesNotContain(other.phonemeExpressions, e => e.abbr == "norm");
                    Assert.DoesNotContain(picked.phonemeExpressions, e => e.abbr == "vol");
                    var repeated = AssistantToolRegistry.InvokeJson("apply_whisper_tuning", "{}");
                    Assert.True(repeated.Ok, repeated.Summary);
                    Assert.Equal(75, Sample("voic", 50));
                    Assert.Equal(20, Sample("brec", 50));
                    Assert.Equal(69, picked.phonemeExpressions.First(e => e.abbr == "norm").value);
                    DocManager.Inst.Undo();
                    DocManager.Inst.Undo();
                    Assert.Equal(65, Sample("voic", 160));
                    Assert.Single(part.curves);
                    Assert.DoesNotContain(picked.phonemeExpressions, e => e.abbr == "norm");
                    track.ExpressionDefaultOverrides["voic"] = 80;
                    track.ExpressionDefaultOverrides["brec"] = 10;
                    track.ExpressionDefaultOverrides["tenc"] = 20;
                    track.ExpressionDefaultOverrides["norm"] = 90;
                    var boosted = AssistantToolRegistry.InvokeJson("apply_whisper_tuning", """{"vol_boost":5}""");
                    Assert.True(boosted.Ok, boosted.Summary);
                    Assert.Equal(60, Sample("voic", 50));
                    Assert.Equal(28, Sample("brec", 50));
                    Assert.Equal(-4, Sample("tenc", 50));
                    Assert.Equal(72, picked.phonemeExpressions.First(e => e.abbr == "norm").value);
                    Assert.Equal(105, picked.phonemeExpressions.First(e => e.abbr == "vol").value);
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
        public void AgentSetsWhisperCurvesDirectlyWithoutOpeningPianoRoll() {
            HeadlessUi.Run(() => {
                MainWindowTest.InitCore();
                var saved = AssistantToolRegistry.Context;
                try {
                    DocManager.Inst.ExecuteCmd(new LoadProjectNotification(OpenUtau.Core.Format.Ustx.Create()));
                    HeadlessUi.Flush();
                    var project = DocManager.Inst.Project;
                    var track = project.tracks[0];
                    track.Singer = new TestClassicSinger();
                    track.RendererSettings.renderer = OpenUtau.Core.Render.Renderers.CLASSIC;
                    track.RendererSettings.Validate(track);
                    project.RegisterExpression(new UExpressionDescriptor("unsupported curve", "zzzz", 0, 100, 0) { type = UExpressionType.Curve });
                    var part = new UVoicePart { trackNo = 0, position = 480, name = "气声", Duration = 1920 };
                    part.notes.Add(project.CreateNote(60, 120, 120));
                    part.notes.Add(project.CreateNote(62, 360, 120));
                    var original = new UCurve(project.expressions["brec"]) { xs = new() { 20, 50 }, ys = new() { 25, 25 } };
                    part.curves.Add(original);
                    DocManager.Inst.StartUndoGroup();
                    DocManager.Inst.ExecuteCmd(new AddPartCommand(project, part));
                    DocManager.Inst.EndUndoGroup();
                    AssistantToolRegistry.Context = new AssistantContext { Project = project, Part = part };

                    AssistantToolResult Edit(string args) => AssistantToolRegistry.InvokeJson("set_expression_curve", args);
                    Assert.False(Edit("""{"part":0,"abbr":"BREC","value":12.5}""").Ok);
                    Assert.False(Edit("""{"part":0,"abbr":"BREC","value":101,"all":true}""").Ok);
                    Assert.False(Edit("""{"part":0,"abbr":"BREC","value":12.5,"start_tick":100,"end_tick":80}""").Ok);
                    Assert.False(Edit("""{"part":0,"abbr":"BREC","value":12.5,"start_tick":100,"end_tick":150,"all":true}""").Ok);
                    Assert.Contains("set_note_expression", Edit("""{"part":0,"abbr":"VOL","value":100,"all":true}""").Summary);
                    Assert.Contains("不支持 ZZZZ", Edit("""{"part":0,"abbr":"zzzz","value":1,"all":true}""").Summary);
                    Assert.Same(original, Assert.Single(part.curves));
                    Assert.Contains("set_expression_curve", AssistantToolRegistry.InvokeJson("set_note_expression",
                        """{"part":0,"abbr":"BREC","value":12.5}""").Summary);

                    var brec = Edit("""{"part":0,"abbr":"BREC","value":12.5,"note_indices":[0,1]}""");
                    Assert.True(brec.Ok, brec.Summary);
                    Assert.Contains("BREC 曲线设为 13（原请求 12.5", brec.Summary);
                    int Sample(string abbr, int at) => part.curves.Single(c => c.abbr == abbr).Sample(at);
                    Assert.Equal(25, Sample("brec", 35));
                    Assert.Equal(0, Sample("brec", 80)); // Must not interpolate beyond the original anchors.
                    Assert.Equal(13, Sample("brec", 150));
                    Assert.Equal(0, Sample("brec", 300));
                    Assert.Equal(13, Sample("brec", 450));

                    var tenc = Edit("""{"part":0,"abbr":"tenc","value":-50,"start_tick":150,"end_tick":280}""");
                    Assert.True(tenc.Ok, tenc.Summary);
                    Assert.Equal(0, Sample("tenc", 149));
                    Assert.Equal(-50, Sample("tenc", 279));
                    Assert.Equal(0, Sample("tenc", 280));
                    var voic = Edit("""{"part":0,"abbr":"VOIC","value":75,"all":true}""");
                    Assert.True(voic.Ok, voic.Summary);
                    Assert.Equal(75, Sample("voic", 300)); // Includes the gap between notes.
                    Assert.Equal(13, Sample("brec", 150));
                    Assert.Empty(part.notes.First().phonemeExpressions); // Stored as curves, not note flags.
                    DocManager.Inst.Undo();
                    Assert.DoesNotContain(part.curves, c => c.abbr == "voic");
                    DocManager.Inst.Undo();
                    DocManager.Inst.Undo();
                    Assert.Same(original, Assert.Single(part.curves));
                } finally { AssistantToolRegistry.Context = saved; }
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
                    var body = window.FindControl<OpenUtau.App.Controls.MarkdownView>("SkillBodyText")!;
                    Assert.Contains(body.GetVisualDescendants().OfType<SelectableTextBlock>(), t =>
                        t.Inlines?.Text?.Contains("VOIC 75、NORM 69、TENC -20、BREC 20") == true);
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
        public void ToolSummaryKeepsGroupsAndReversesTheSharedFold() {
            AssistantSidebar? panel = null;
            Window? window = null;
            AssistantMessageViewModel? card = null;
            OpenUtau.App.Controls.ToolActivityFold? fold = null;
            try {
                HeadlessUi.Run(() => {
                    MainWindowTest.InitCore();
                    panel = new AssistantSidebar();
                    window = new Window { Width = 330, Height = 490, Content = panel };
                    window.Show(); HeadlessUi.Flush();
                    card = AssistantMessageViewModel.Assistant("");
                    card.AddToolStart("1", "copy_notes");
                    card.AddToolResult("1", "OK: 已复制音符", true);
                    card.AddToolStart("2", "paste_notes");
                    string secondTool = Assert.Single(card.ToolSummary, choice => choice.Key == "paste_notes").Title;
                    card.AddToolStart("3", "copy_notes");
                    Assert.Equal("×2", card.ToolSummary[0].CountSuffix);
                    Assert.Equal(secondTool, card.ToolSummary[1].Title);
                    panel.ViewModel.Chat.Messages.Add(card);
                    HeadlessUi.Flush();
                    fold = panel.GetVisualDescendants().OfType<OpenUtau.App.Controls.ToolActivityFold>().First();
                    Assert.InRange(fold.Bounds.Height, 0, .5);
                    card.IsExpanded = true; HeadlessUi.Flush();
                    card.IsExpanded = false; HeadlessUi.Flush();
                    card.IsExpanded = true; HeadlessUi.Flush();
                    Assert.True(fold.IsExpanded);
                });
                Thread.Sleep(350); // Allow the headless dispatcher to deliver its native timer between UI turns.
                HeadlessUi.Run(() => {
                    HeadlessUi.Flush();
                    Assert.True(fold!.Bounds.Height > 60, $"Expanded height: {fold.Bounds.Height}; desired: {fold.DesiredSize.Height}; content: {fold.Child?.DesiredSize.Height}");
                    card!.AddToolResult("2", "ERROR: 目标位置无效\n完整说明", false);
                    Assert.True(card.IsExpanded);
                    card.IsExpanded = false;
                    HeadlessUi.Flush();
                });
                Thread.Sleep(350);
                HeadlessUi.Run(() => { HeadlessUi.Flush(); Assert.InRange(fold!.Bounds.Height, 0, .5); });
            } finally { HeadlessUi.Run(() => window?.Close()); }
        }

        [Fact]
        public void ReasoningSliderSnapsToDeclaredOptionsAndCommitsToSession() {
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
                        var slider = picker.FindControl<Slider>("EffortSlider")!;
                        Assert.Equal(4, slider.Maximum);
                        Assert.Equal(0, slider.Value);
                        Assert.Equal(1, slider.TickFrequency);
                        Assert.True(slider.IsSnapToTickEnabled);
                        var reset = picker.FindControl<Button>("ResetEffortButton")!;
                        Assert.False(reset.IsEnabled);
                        Assert.Null(picker.FindControl<Button>("ApplyEffortButton"));
                        bool hide = false;
                        picker.HideRequested += (_, _) => hide = true;
                        Point At(double ratio) => slider.TranslatePoint(new Point(14 + ratio * (slider.Bounds.Width - 28), slider.Bounds.Height / 2), window)!.Value;
                        window.MouseDown(At(0), MouseButton.Left);
                        window.MouseMove(At(.75), RawInputModifiers.LeftMouseButton);
                        HeadlessUi.Flush();
                        Assert.Equal("高", picker.FindControl<TextBlock>("EffortReadout")!.Text);
                        Assert.Null(runtime.CurrentModel?.ReasoningEffort);
                        window.MouseUp(At(.75), MouseButton.Left);
                        HeadlessUi.Flush();
                        Assert.False(hide);
                        Assert.Equal("high", runtime.CurrentModel?.ReasoningEffort);
                        Assert.True(reset.IsEnabled);
                        slider.Focus();
                        window.KeyPress(Key.End, RawInputModifiers.None, PhysicalKey.End, null);
                        HeadlessUi.Flush();
                        Assert.Equal("high", runtime.CurrentModel?.ReasoningEffort);
                        window.KeyRelease(Key.End, RawInputModifiers.None, PhysicalKey.End, null);
                        HeadlessUi.Flush();
                        Assert.Equal("custom", runtime.CurrentModel?.ReasoningEffort);
                        Assert.True(Assert.IsType<OpenUtau.App.Controls.AssistantEffortSlider>(slider).IsMaximum);
                        HeadlessUi.SaveScreenshot(window, "AssistantReasoningPicker");
                        Click(window, reset);
                        Assert.Null(runtime.CurrentModel?.ReasoningEffort);
                        Assert.Equal(0, slider.Value);
                        Assert.False(hide);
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
