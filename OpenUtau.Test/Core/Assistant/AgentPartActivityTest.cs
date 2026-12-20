using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Classic;
using OpenUtau.Core.Assistant.Agents;
using OpenUtau.Core.Assistant.Tools;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Core.Assistant.Tests {
    [Collection(RenderSingletonCollection.Name)]
    public sealed class AgentPartActivityTest : IDisposable {
        readonly UProject project = Format.Ustx.Create();
        readonly UProject previousProject;
        readonly AssistantContext previousContext = AssistantToolRegistry.Context;
        readonly List<UNote> previousClipboard = DocManager.Inst.NotesClipboard;
        readonly List<AssistantPartActivity> events = new();

        public AgentPartActivityTest() {
            previousProject = DocManager.Inst.TakeProjectForTest(project);
            AssistantToolRegistry.Context = new AssistantContext { Project = project };
            AssistantToolRegistry.PartActivity += events.Add;
        }

        public void Dispose() {
            AssistantToolRegistry.PartActivity -= events.Add;
            AssistantToolRegistry.Context = previousContext;
            DocManager.Inst.NotesClipboard = previousClipboard;
            DocManager.Inst.TakeProjectForTest(previousProject);
        }

        UVoicePart AddPart(int position, params int[] ticks) {
            var part = new UVoicePart { position = position, Duration = 1920 };
            foreach (var tick in ticks) part.notes.Add(project.CreateNote(60, tick, 120));
            project.parts.Add(part);
            return part;
        }

        static void Call(string name, string args) {
            var result = AssistantToolRegistry.InvokeJson(name, args);
            Assert.True(result.Ok, result.Summary);
        }

        [Fact]
        public void ReadsReportActualPageAndOriginalClipboardNotesWithoutChangingSelection() {
            var first = AddPart(0, 120);
            var selected = first.notes.Single();
            selected.Selected = true;
            var other = AddPart(3840, 960, 0, 480);
            AssistantToolRegistry.Context = new AssistantContext { Project = project, Part = first, SelectedNotes = new[] { selected } };

            Call("INSPECT_SELECTION", """{"part":1,"offset":1,"limit":1,"agent_id":"forged"}""");
            var page = Assert.Single(events);
            Assert.Same(project, page.Project);
            Assert.Same(other, page.Part);
            Assert.Same(other.notes.ElementAt(1), Assert.Single(page.Notes));
            Assert.Equal(480, page.Tick);
            Assert.Equal("inspect_selection", page.ToolName);
            Assert.Equal("lead", page.AgentId);
            Assert.Equal("主智能体", page.AgentName);
            Assert.Null(page.SessionId);
            Assert.False(page.IsEdit);

            Call("copy_notes", "{}");
            Assert.Same(selected, Assert.Single(events[1].Notes));
            Assert.NotSame(selected, Assert.Single(DocManager.Inst.NotesClipboard));
            Call("copy_notes", """{"part":1,"note_indices":[2,0,2]}""");
            Assert.Equal(new[] { other.notes.First(), other.notes.Last() }, events[2].Notes);
            Assert.True(selected.Selected);
            Assert.All(other.notes, n => Assert.False(n.Selected));
        }

        [Fact]
        public void RangeCopyUsesLiveOverlappingPartsAndRelativeTicks() {
            var first = AddPart(1920, 0, 480);
            var second = AddPart(3840, 0, 240);
            AddPart(5760, 0);
            Call("copy_track_range", """{"track":0,"start_tick":2460,"end_tick":4080}""");
            Assert.Collection(events, a => {
                Assert.Same(first, a.Part);
                Assert.Equal(540, a.Tick);
                Assert.Same(first.notes.Last(), Assert.Single(a.Notes));
                Assert.False(a.IsEdit);
            }, a => {
                Assert.Same(second, a.Part);
                Assert.Equal(0, a.Tick);
                Assert.Same(second.notes.First(), Assert.Single(a.Notes));
            });
        }

        [Fact]
        public void OnlyPartSpecificDiagnosticsReportTheRequestedErrorPage() {
            var part = AddPart(3840, 0, 960);
            foreach (var note in part.notes) {
                part.phonemes.Add(new UPhoneme { Error = true, Parent = note, position = note.position + 30, phoneme = "a" });
            }
            Call("inspect_phoneme_errors", "{}");
            Call("inspect_phoneme_errors", """{"track":0}""");
            Assert.Empty(events);
            Call("inspect_phoneme_errors", """{"part":0,"offset":1}""");
            var activity = Assert.Single(events);
            Assert.Equal(990, activity.Tick);
            Assert.Same(part.notes.Last(), Assert.Single(activity.Notes));
        }

        [Fact]
        public void NoActivityForOverviewAudioAmbiguousOrFailedCallsNoOpsAndPreview() {
            var part = AddPart(0, 0, 480);
            AddPart(3840, 120);
            project.parts.Add(new UWavePart());
            project.tracks[0].RendererSettings.Renderer = new WorldlineRenderer(10);
            Call("get_project_info", "{}");
            Assert.False(AssistantToolRegistry.InvokeJson("inspect_selection", "{}").Ok);
            Assert.False(AssistantToolRegistry.InvokeJson("inspect_selection", """{"part":2}""").Ok);
            Assert.False(AssistantToolRegistry.InvokeJson("copy_notes", """{"part":0,"note_indices":[9]}""").Ok);
            Assert.False(AssistantToolRegistry.InvokeJson("compare_audio_timing", """{"part":0}""").Ok);
            Call("move_voice_part", """{"part":0,"position":0}""");
            Call("generate_smart_pitch", """{"part":0,"all":true,"dry_run":true,"seed":17}""");
            Assert.Empty(part.curves);
            Assert.Empty(events);
        }

        [Fact]
        public async Task CancelledOrStalePitchJobsCannotCommitOrMoveTheViewport() {
            var part = AddPart(0, 0, 480);
            var port = AssistantToolRegistryPort.Shared;
            project.tracks[0].RendererSettings.Renderer = new WorldlineRenderer(10);
            var saved = AssistantToolRegistry.Context;
            var input = new AssistantContext { Project = project, Part = part, SelectedNotes = new[] { part.notes.First() } };
            using var gate = new SemaphoreSlim(1, 1);
            using var cancel = new CancellationTokenSource();
            int dispatches = 0;
            Task CancelBeforeCommit(Action body) {
                Assert.Equal(0, gate.CurrentCount);
                if (++dispatches == 2) cancel.Cancel();
                body();
                return Task.CompletedTask;
            }
            var args = AssistantJson.Parse("""{"formula":"30*sin(pi*t)"}""");
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => port.InvokeOnEditorAsync(
                "apply_pitch_formula", args, () => input, AssistantToolSource.Lead(), CancelBeforeCommit, gate, cancel.Token));
            Assert.Equal(2, dispatches);
            Assert.Empty(part.curves);
            Assert.Equal(1, gate.CurrentCount);
            Assert.Same(saved, AssistantToolRegistry.Context);

            dispatches = 0;
            Task ChangeProject(Action body) {
                if (++dispatches == 2) part.position += 480;
                body();
                return Task.CompletedTask;
            }
            var rejected = await port.InvokeOnEditorAsync("apply_pitch_formula", args, () => input,
                AssistantToolSource.Lead(), ChangeProject, gate, CancellationToken.None);
            Assert.False(rejected.Ok);
            Assert.Contains("发生变化", rejected.Summary);
            Assert.Empty(part.curves);
            Assert.Empty(events);
            Assert.Same(saved, AssistantToolRegistry.Context);
            Assert.Equal(1, gate.CurrentCount);
        }

        [Fact]
        public async Task LegacyExecutorCarriesEachTaskAcrossDispatchAndRestoresTheEditorContext() {
            var first = AddPart(0, 240);
            var second = AddPart(1920, 480);
            var original = AssistantToolRegistry.Context;
            using var gate = new SemaphoreSlim(1, 1);
            var executor = new AgentExecutor(AssistantToolRegistryPort.Shared, new InspectPlanner(), action => Task.Run(action));
            var a = new SubAgentTask("a", "主唱", "inspect") { SessionId = "s1" };
            var b = new SubAgentTask("b", "和声", "inspect") { SessionId = "s2" };
            await Task.WhenAll(
                executor.RunAsync(a, new AssistantContext { Project = project, Part = first }, gate, CancellationToken.None),
                executor.RunAsync(b, new AssistantContext { Project = project, Part = second }, gate, CancellationToken.None));
            Assert.Equal(SubAgentState.Succeeded, a.State);
            Assert.Equal(SubAgentState.Succeeded, b.State);
            Assert.Same(original, AssistantToolRegistry.Context);
            Assert.Equal(2, events.Count);
            foreach (var (task, part) in new[] { (a, first), (b, second) }) {
                var activity = events.Single(e => e.AgentId == task.Id);
                Assert.Same(part, activity.Part);
                Assert.Equal(task.Title, activity.AgentName);
                Assert.Equal(task.SessionId, activity.SessionId);
            }
            Call("inspect_selection", """{"part":0}""");
            Assert.Equal("lead", events.Last().AgentId);
            Assert.Null(events.Last().SessionId);
        }

        [Fact]
        public void CommandsAreGroupedByLivePartAndKeepTheDeletedTickButNotStaleNotes() {
            var first = AddPart(1920, 0, 480);
            var second = AddPart(3840, 120);
            var deleted = project.CreateNote(60, 720, 120);
            var wave = new UWavePart();
            project.parts.Add(wave);
            Simulate(capture => {
                capture.OnNext(new PinPhonemesCommand(first, first.notes), false);
                capture.OnNext(new ChangeNoteLyricCommand(first, first.notes.Last(), "la"), false);
                capture.OnNext(new SetVibratoCommand(first, first.notes.Last(), new UVibrato()), false);
                capture.OnNext(new RemoveNoteCommand(second, deleted), false);
                capture.OnNext(new AddPartCommand(project, wave), false);
                capture.OnNext(new RemovePartCommand(project, new UVoicePart()), false);
            });
            Assert.Collection(events, a => {
                Assert.True(a.IsEdit);
                Assert.Equal("main-session", a.SessionId);
                Assert.Same(first, a.Part);
                Assert.Same(first.notes.Last(), Assert.Single(a.Notes));
                Assert.Equal(480, a.Tick);
            }, a => {
                Assert.Same(second, a.Part);
                Assert.Empty(a.Notes);
                Assert.Equal(720, a.Tick);
            });
        }

        [Fact]
        public void ExpressionActivityIncludesOnlyPaintedNotesAndUsesTheReplacementPart() {
            var part = AddPart(1920, 0, 480, 960);
            var old = new UVoicePart { position = 3840, Duration = 1920 };
            var slice = AddPart(3840, 0);
            slice.Duration = 600;
            Simulate(capture => {
                capture.ResolvedNotes(part, part.notes.ToArray());
                var desc = project.expressions[Format.Ustx.PITD];
                var curve = ExpressionCurveEdit.OverlayShapes(desc, null,
                    new[] { new ExpressionCurveShape(480, 600, new[] { (480, 0), (559, 25), (599, 0) }) }, 0);
                capture.OnNext(ExpressionCurveEdit.Replace(part, null, curve), false);
                capture.OnNext(new ReplacePartCommand(project, old, slice), false);
            });
            Assert.Collection(events, a => {
                Assert.Same(part.notes.ElementAt(1), Assert.Single(a.Notes));
                Assert.Equal(480, a.Tick);
            }, a => {
                Assert.Same(slice, a.Part);
                Assert.Equal(600, a.Tick);
            });
        }

        [Fact]
        public void RollbackFailureAndCancellationSuppressEventsAndBrokenObserversCannotFailATool() {
            var part = AddPart(0, 0);
            var command = new RenamePartCommand(project, part, "new");
            Simulate(capture => { capture.OnNext(command, false); capture.OnNext(command, true); });
            Simulate(capture => capture.OnNext(command, false), success: false);
            Simulate(capture => capture.OnNext(command, false), token: new CancellationToken(true));
            Assert.Empty(events);
            Action<AssistantPartActivity> report = _ => throw new InvalidOperationException("observer");
            report += events.Add;
            var result = AssistantPartActivityCapture.Invoke(new SimulatedTool(c => c.OnNext(command, false), true),
                default, AssistantToolSource.Lead(), default, report);
            Assert.True(result.Ok);
            Assert.Same(part, Assert.Single(events).Part);
            Assert.Null(AssistantPartActivityCapture.Current);
        }

        // Exercise document notifications without touching the singleton undo history.
        void Simulate(Action<AssistantPartActivityCapture> commands, bool success = true, CancellationToken token = default) =>
            AssistantPartActivityCapture.Invoke(new SimulatedTool(commands, success), default,
                AssistantToolSource.Lead("main-session"), token, events.Add);

        sealed class SimulatedTool(Action<AssistantPartActivityCapture> commands, bool success) : IAssistantTool {
            public AssistantToolSpec Spec { get; } = new("test_edit", AssistantToolCategory.Edit, "", "", "{}");
            public AssistantToolResult Invoke(JsonElement arguments) {
                commands(AssistantPartActivityCapture.Current);
                return new AssistantToolResult(success, "test");
            }
        }

        sealed class InspectPlanner : IAssistantPlanner {
            public string Id => "test";
            public string Name => "test";
            public bool CanHandle(string instruction, AssistantContext context) => true;
            public Task<AssistantPlan> PlanAsync(string instruction, AssistantContext context, CancellationToken cancellationToken) =>
                Task.FromResult(new AssistantPlan("inspect", new[] { new AssistantStep("inspect_selection", AssistantJson.Parse("{}")) }));
        }
    }
}
