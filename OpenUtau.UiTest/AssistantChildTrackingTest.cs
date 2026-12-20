using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Assistant;
using OpenUtau.Core.Assistant.Agents;
using OpenUtau.Core.Assistant.Extensions;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.UiTest {
    public class AssistantChildTrackingTest {
        sealed class MoveNoteModel : HttpMessageHandler {
            int round;

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
                string reply = round++ == 0 ? """
                    {"choices":[{"message":{"role":"assistant","tool_calls":[
                      {"id":"move","type":"function","function":{"name":"move_notes","arguments":"{\"part\":1,\"note_indices\":[0],\"delta_ticks\":120}"}}
                    ]}}]}
                    """ : """
                    {"choices":[{"message":{"role":"assistant","content":"已移动音符。"}}]}
                    """;
                return Task.FromResult(new HttpResponseMessage {
                    Content = new StringContent(reply, Encoding.UTF8, "application/json"),
                });
            }
        }

        static void RunChild(SubAgentTask child, AssistantContext context) {
            var configuration = new AgentModelConfiguration("https://unit.invalid/v1", "offline", "", true) { AllowAnonymous = true };
            using var http = new HttpClient(new MoveNoteModel());
            using var model = new AgentModelClient(configuration, http);
            using var gate = new SemaphoreSlim(1, 1);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var executor = new AutonomousAgentExecutor(model, AssistantToolRegistryPort.Shared, new AgentTeamRuntime(),
                async action => await Dispatcher.UIThread.InvokeAsync(action, DispatcherPriority.Normal, timeout.Token),
                (_, _, _, _) => throw new InvalidOperationException("Unexpected nested delegation")) {
                // An absent store keeps child startup from discovering locally configured servers.
                McpStore = new AgentMcpStore(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName(), "mcp.json")),
            };

            // Run on a worker like SubAgentManager, pumping the UI for snapshots and project commands.
            var run = Task.Run(() => executor.RunAsync(child, context, gate, timeout.Token), timeout.Token)
                .WaitAsync(timeout.Token);
            SpinWait.SpinUntil(() => {
                Dispatcher.UIThread.RunJobs();
                return run.IsCompleted;
            });
            var result = run.GetAwaiter().GetResult();
            Assert.True(result.State == SubAgentState.Succeeded, result.Result);
            Assert.DoesNotContain(result.Log, entry => entry.IsError);
            HeadlessUi.Flush();
        }

        // Headless windows have no desktop compositor. Place their independently rendered
        // frames at the actual top-level coordinates and assert the live layout is disjoint.
        static void SaveLayout(params Window[] windows) {
            var frames = windows.Select(TrackingWindowMotion.Frame).ToArray();
            for (int i = 0; i < frames.Length; i++) {
                Assert.DoesNotContain(frames.Skip(i + 1), frame => frame.Intersects(frames[i]));
            }
            int x = frames.Min(f => f.X) - 8, y = frames.Min(f => f.Y) - 8;
            var size = new PixelSize(frames.Max(f => f.Right) - x + 8, frames.Max(f => f.Bottom) - y + 8);
            using var preview = new RenderTargetBitmap(size);
            using (var drawing = preview.CreateDrawingContext()) {
                drawing.FillRectangle(new SolidColorBrush(Color.Parse("#CAD1DE")), new Rect(0, 0, size.Width, size.Height));
                for (int i = 0; i < windows.Length; i++) {
                    var frame = frames[i];
                    using var bitmap = windows[i].CaptureRenderedFrame();
                    Assert.NotNull(bitmap);
                    drawing.DrawImage(bitmap, new Rect(frame.X - x, frame.Y - y, frame.Width, frame.Height));
                }
            }
            var folder = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "ui-screenshots"));
            preview.Save(Path.Combine(folder.FullName, "Tracking-Windows.png"));
        }

        [Fact]
        public void ChildEditsOpenAndReuseTheTargetPianoRollAndIdentifyTheCurrentChild() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var doc = DocManager.Inst;
            var previousProject = doc.Project;
            var previousContext = AssistantToolRegistry.Context;
            var previousPreferences = Preferences.Default;
            bool recovered = doc.Recovered;
            MainWindow? window = null;
            try {
                Preferences.Default = new Preferences.SerializablePreferences {
                    ThemeHubCatalogUrl = "about:blank", // MainWindow attempts a catalog sync on construction.
                    AutosaveEnabled = false,
                    ReduceAnimations = true,
                    DetachPianoRoll = false,
                };
                var project = Core.Format.Ustx.Create();
                var verse = new UVoicePart { trackNo = 0, name = "主歌", Duration = 3840 };
                var chorus = new UVoicePart { trackNo = 0, name = "副歌", position = 3840, Duration = 3840 };
                var note = project.CreateNote(72, 480, 120);
                verse.notes.Add(project.CreateNote(60, 480, 120));
                chorus.notes.Add(note);
                int[] melody = [62, 64, 64, 65, 67, 65, 64, 62, 60, 62];
                for (int i = 0; i < melody.Length; i++) {
                    verse.notes.Add(project.CreateNote(melody[i], 720 + i * 240, 210));
                    chorus.notes.Add(project.CreateNote(melody[^(i + 1)] + 8, 1080 + i * 240, 180));
                }
                project.parts.Add(verse);
                project.parts.Add(chorus);

                window = new MainWindow();
                window.Show();
                doc.ExecuteCmd(new LoadProjectNotification(project));
                ((MainWindowViewModel)window.DataContext!).Page = 1;
                var sidebar = window.FindControl<AssistantSidebar>("AssistantPanel")!;
                window.FindControl<Button>("AssistantToggleButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                HeadlessUi.Flush();
                var sessionId = sidebar.ViewModel.Chat.SessionId;
                sidebar.FindControl<ToggleButton>("AgentTrackEditsToggle")!.IsChecked = true;
                HeadlessUi.Flush();
                var agent = Assert.IsAssignableFrom<Window>(TopLevel.GetTopLevel(sidebar));
                Assert.NotSame(window, agent);
                Assert.True(agent.Topmost);
                Assert.Null(window.FindPianoRoll(chorus).Window);

                // Explicit tool arguments target the chorus even though the child's context is the verse.
                var context = new AssistantContext { Project = project, Part = verse };
                void MoveNote(string id, string title) {
                    var child = new SubAgentTask(id, title, "将副歌的首个音符向后移动 120 tick。") {
                        ParentId = "lead", Depth = 1, SessionId = sessionId,
                    };
                    RunChild(child, context);
                    Assert.Same(agent, TopLevel.GetTopLevel(sidebar));
                    Assert.True(agent.IsVisible && agent.Topmost);
                    Assert.Contains(child.Title, agent.Title);
                    Assert.Null(window.FindPianoRoll(verse).Window);
                }

                MoveNote("child-1", "节奏校对");
                Assert.Equal(600, note.position);
                var (editor, floating) = window.FindPianoRoll(chorus);
                Assert.NotNull(editor);
                Assert.NotNull(floating);
                Assert.True(floating.IsVisible);
                Assert.Same(floating, TopLevel.GetTopLevel(editor));
                Assert.True(editor.FindControl<NotesCanvas>("NotesCanvas")!.IsTrackedNote(note));

                MoveNote("child-2", "起音微调");
                Assert.Equal(720, note.position);
                var reused = window.FindPianoRoll(chorus);
                Assert.Same(editor, reused.Editor);
                Assert.Same(floating, reused.Window);
                Assert.True(floating.IsVisible);
                Assert.True(editor.FindControl<NotesCanvas>("NotesCanvas")!.IsTrackedNote(note));
                HeadlessUi.SaveScreenshot(agent, "Tracking-ChildAgent");

                using (AssistantToolRegistryPort.Shared.PushContext(context)) {
                    var lead = AssistantToolRegistry.InvokeJson("move_notes", """{"part":0,"note_indices":[3,4,5],"delta_semitones":2}""");
                    Assert.True(lead.Ok, lead.Summary);
                }
                HeadlessUi.Flush();
                var leadWindow = window.FindPianoRoll(verse).Window!;
                Assert.True(leadWindow.IsVisible && floating.IsVisible);
                Assert.Contains("主智能体", agent.Title);
                RunChild(new SubAgentTask("child-3", "副歌节奏", "调整副歌的起音。") {
                    ParentId = "lead", Depth = 1, SessionId = sessionId,
                }, context);
                Assert.Same(floating, window.FindPianoRoll(chorus).Window);
                Assert.Contains("副歌节奏", agent.Title);
                Assert.Equal(840, note.position);
                HeadlessUi.Flush();
                SaveLayout(leadWindow, floating, agent);
            } finally {
                try {
                    // Close on a clean document even if a previous test left unsaved changes.
                    doc.Recovered = false;
                    doc.ExecuteCmd(new LoadProjectNotification(Core.Format.Ustx.Create()));
                    window?.Close();
                    HeadlessUi.Flush();
                } finally {
                    doc.ExecuteCmd(new LoadProjectNotification(previousProject));
                    doc.Recovered = recovered;
                    AssistantToolRegistry.Context = previousContext;
                    Preferences.Default = previousPreferences;
                    Preferences.Save();
                }
            }
        });
    }
}
