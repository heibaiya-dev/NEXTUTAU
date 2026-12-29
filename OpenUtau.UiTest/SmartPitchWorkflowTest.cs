using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.VisualTree;
using OpenUtau.App.Controls;
using OpenUtau.App.Views;
using OpenUtau.Classic;
using OpenUtau.Core;
using OpenUtau.Core.Assistant;
using OpenUtau.Core.Assistant.Agents;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Ustx;
using Xunit;
using Expr = OpenUtau.Core.Format.Ustx;

namespace OpenUtau.UiTest {
    public class SmartPitchWorkflowTest {
        [Theory]
        [InlineData(1.5)]
        [InlineData(2.0)]
        public void DialogFitsChineseOptionsSlidersAndProgress(double scale) => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var project = Expr.Create();
            var part = new UVoicePart { trackNo = 0, name = "Pitch", Duration = 2400 };
            part.notes.Add(project.CreateNote(60, 0, 900));
            project.parts.Add(part);
            var dialog = new SmartPitchDialog(project, part, part.notes.ToArray());
            const string correctionText = "\u542F\u7528\u97F3\u9AD8\u8865\u6B63";
            const string replaceText = "包含手绘音高的音符";
            dialog.Resources["smartpitch.title"] = "\u667A\u80FD\u97F3\u9AD8\u7EBF";
            dialog.Resources["smartpitch.correction"] = correctionText;
            dialog.Resources["smartpitch.replace"] = replaceText;
            dialog.SetRenderScaling(scale);
            try {
                dialog.Show();
                HeadlessUi.Flush();
                var caption = dialog.FindControl<IntegratedWindowCaption>("DialogCaption")!;
                if (OperatingSystem.IsWindows()) {
                    Assert.True(caption.IsVisible);
                    Assert.Equal(WindowDecorations.BorderOnly, dialog.WindowDecorations);
                    Assert.Equal(dialog.Title, caption.FindControl<TextBlock>("IntegratedWindowTitle")!.Text);
                    Assert.True(caption.FindControl<Button>("WindowCloseButton")!.IsVisible);
                    Assert.False(caption.FindControl<Button>("WindowMinimizeButton")!.IsVisible);
                    Assert.False(caption.FindControl<Button>("WindowMaximizeButton")!.IsVisible);
                }

                AssertLabelFits(dialog.FindControl<CheckBox>("Correction")!, correctionText);
                AssertLabelFits(dialog.FindControl<CheckBox>("ReplaceExisting")!, replaceText);
                foreach (string name in new[] { "Strength", "Vibrato1", "Vibrato2", "TransitionStrength" }) {
                    var slider = dialog.FindControl<Slider>(name)!;
                    var thumb = Assert.Single(slider.GetVisualDescendants().OfType<Thumb>().Where(t => t.IsEffectivelyVisible));
                    Assert.True(thumb.Bounds.Height > 0);
                    AssertVerticallyInside(thumb, slider);
                }
                HeadlessUi.SaveScreenshot(dialog, $"SmartPitchOptions-{scale * 100:0}");

                // Simulate a short work area while generation is in progress.
                dialog.MaxHeight = 350;
                dialog.FindControl<StackPanel>("GenerationProgress")!.IsVisible = true;
                var progress = dialog.FindControl<ProgressBar>("PitchProgress")!;
                progress.Value = 62;
                HeadlessUi.Flush();
                var scroll = dialog.FindControl<ScrollViewer>("SettingsScroll")!;
                Assert.True(scroll.Extent.Height > scroll.Viewport.Height);
                Assert.True(progress.Bounds.Height >= 8);
                AssertVerticallyInside(progress, dialog);
                AssertVerticallyInside(dialog.FindControl<Button>("CancelButton")!, dialog);
                AssertVerticallyInside(dialog.FindControl<Button>("GenerateButton")!, dialog);
                HeadlessUi.SaveScreenshot(dialog, $"SmartPitchProgress-{scale * 100:0}");
            } finally { dialog.Close(); }
        });

        private static void AssertLabelFits(CheckBox checkbox, string expected) {
            var presenter = Assert.Single(checkbox.GetVisualDescendants().OfType<ContentPresenter>());
            var label = Assert.IsAssignableFrom<TextBlock>(presenter.Child);
            Assert.Equal(expected, label.Text);
            Assert.True(presenter.Bounds.Width >= label.TextLayout.Width && label.TextLayout.Width > 20);
            AssertVerticallyInside(label, checkbox);
        }

        private static void AssertVerticallyInside(Control child, Control container) {
            var position = child.TranslatePoint(default, container)!.Value;
            double height = container is Window window ? window.ClientSize.Height : container.Bounds.Height;
            Assert.True(position.Y >= -1 && position.Y + child.Bounds.Height <= height + 1,
                $"{child.Name ?? child.GetType().Name} at {position.Y:F1} with height {child.Bounds.Height:F1} is clipped by a {height:F1} DIP container.");
        }

        [Fact]
        public void PresetsPreviewAnActualNoteWithoutChangingItOrResettingTheSeed() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var project = Expr.Create();
            project.tracks[0].RendererSettings.Renderer = new WorldlineRenderer(10);
            var part = new UVoicePart { trackNo = 0, Duration = 1200 };
            part.notes.Add(project.CreateNote(60, 0, 960));
            project.parts.Add(part);
            var dialog = new SmartPitchDialog(project, part, part.notes.ToArray());
            try {
                dialog.Show();
                var plot = dialog.FindControl<PitchPreviewPlot>("PreviewPlot")!;
                var seed = dialog.FindControl<TextBox>("Seed")!;
                seed.Text = "42";
                HeadlessUi.Flush();
                int natural = plot.Preview!.PeakCents;
                int Pick(string name) {
                    dialog.FindControl<Button>(name)!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    HeadlessUi.Flush();
                    return plot.Preview!.PeakCents;
                }
                Assert.True(Pick("StrongButton") > natural);
                Assert.True(Pick("GentleButton") < natural);
                Assert.Equal(natural, Pick("NaturalButton"));
                Assert.Equal("42", seed.Text);
                Assert.Empty(part.curves);
                Assert.False(dialog.FindControl<CheckBox>("ReplaceExisting")!.IsChecked);
            } finally { dialog.Close(); }
        });

        [Fact]
        public void DirectDrawingAndFormulaAreScopedAtomicAndUndoable() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var project = Expr.Create();
            var part = new UVoicePart { position = 960, trackNo = 0, Duration = 2400 };
            part.notes.Add(project.CreateNote(60, 20, 241));
            part.notes.Add(project.CreateNote(62, 261, 120));
            part.notes.Add(project.CreateNote(64, 720, 481));
            project.parts.Add(part);
            DocManager.Inst.ExecuteCmd(new LoadProjectNotification(project));
            project.tracks[0].RendererSettings.Renderer = new WorldlineRenderer(10);
            using var context = AssistantToolRegistryPort.Shared.PushContext(new AssistantContext { Project = project });
            var before = new UCurve(project.expressions[Expr.PITD]) { xs = { 0, 19, 261, 400, 719 }, ys = { 1, 1, 1, 1, 1 } };
            part.curves.Add(before);
            const string draw = "draw_pitch_curve", formula = "apply_pitch_formula";
            AssistantToolResult Run(string name, string args) {
                var result = AssistantToolRegistry.InvokeJson(name, args);
                Assert.True(result.Ok, result.Summary);
                return result;
            }
            string points = """
                {"part":0,"note_indices":[0,2],"interpolation":"smooth","points":[{"t":0,"cents":0},{"t":0.5,"cents":-40},{"t":1,"cents":8}]}
                """;
            Assert.False(AssistantToolRegistry.InvokeJson(formula, """{"formula":"20"}""").Ok);
            Assert.False(AssistantToolRegistry.InvokeJson(formula, """{"formula":"20","all":true,"dryrun":true}""").Ok);
            Assert.False(AssistantToolRegistry.InvokeJson(draw,
                """{"all":true,"points":[{"tick":20,"cents":4},{"tick":50,"cents":8}]}""").Ok);
            Assert.False(AssistantToolRegistry.InvokeJson(draw,
                """{"points":[{"tick":20,"cents":4},{"tick":20,"cents":8}]}""").Ok);
            var preview = Run(draw, points.Insert(1, "\"dry_run\":true,"));
            Assert.True(preview.PitchPreview!.DryRun);
            Assert.Equal(40, preview.PitchPreview.PeakCents);
            Assert.InRange(preview.PitchPreview.Points.Count, 2, 82);
            Assert.Contains(preview.PitchPreview.Points, p => p.Tick >= 130 && p.Tick <= 150 && p.Cents == -40);
            Assert.Same(before, Assert.Single(part.curves));
            Run(draw, points);
            var painted = Assert.Single(part.curves);
            Assert.Equal(-40, painted.Sample(140));
            Assert.Equal(-40, painted.Sample(960));
            Assert.Equal(8, painted.Sample(260));
            Assert.Equal(1, painted.Sample(261));
            Assert.Equal(1, painted.Sample(530));
            var check = Run("inspect_pitch_curve", """{"part":0,"note_indices":[2,0],"samples":3}""");
            using var inspection = JsonDocument.Parse(check.Detail!);
            var examples = inspection.RootElement.GetProperty("examples");
            Assert.Equal(0, examples[0].GetProperty("note_index").GetInt32());
            Assert.Equal(2, examples[1].GetProperty("note_index").GetInt32());
            Assert.Equal(64, examples[1].GetProperty("tone").GetDouble());
            Assert.False(AssistantToolRegistry.InvokeJson(formula,
                """{"start_tick":0,"end_tick":100,"formula":"tone-60"}""").Ok);

            Assert.False(AssistantToolRegistry.InvokeJson(formula,
                """{"all":true,"formula":"1/(tick-960)"}""").Ok);
            Assert.False(AssistantToolRegistry.InvokeJson(formula,
                """{"all":true,"formula":"20","dry_run":true,"dry_run":false}""").Ok);
            Assert.False(AssistantToolRegistry.InvokeJson(formula,
                """{"note_indices":[0,2],"formula":"tick*5"}""").Ok);
            Assert.Same(painted, Assert.Single(part.curves));
            Run(formula, """{"note_indices":[0],"formula":"p*1.5 + 8*sin(pi*t)"}""");
            var edited = Assert.Single(part.curves);
            Assert.Equal(-52, edited.Sample(140));
            Assert.Equal(-40, edited.Sample(960));
            Assert.Equal(1, edited.Sample(261));
            Run(formula, """{"note_indices":[0],"formula":"p"}""");
            Assert.Same(edited, Assert.Single(part.curves));
            var batch = Run(formula, """{"note_indices":[2,0],"formula":"(tone-60)+20*i+n","dry_run":true}""");
            using var batchResult = JsonDocument.Parse(batch.Detail!);
            Assert.Equal(2, batchResult.RootElement.GetProperty("min_cents").GetInt32());
            Assert.Equal(26, batchResult.RootElement.GetProperty("max_cents").GetInt32());
            Assert.Same(edited, Assert.Single(part.curves));
            var report = Run("inspect_pitch_curve", """{"start_tick":20,"end_tick":261,"samples":3}""");
            using var detail = JsonDocument.Parse(report.Detail!);
            Assert.Equal(-52, detail.RootElement.GetProperty("examples")[0].GetProperty("samples")[1][1].GetInt32());
            DocManager.Inst.Undo();
            Assert.Same(painted, Assert.Single(part.curves));
            DocManager.Inst.Undo();
            Assert.Same(before, Assert.Single(part.curves));
        });

        [Fact]
        public void AbsolutePointsIncludeBothEndsAndSecondsFollowProjectTempoChanges() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var project = Expr.Create();
            project.tempos.Add(new UTempo(1440, 60));
            project.timeAxis.BuildSegments(project);
            var part = new UVoicePart { trackNo = 0, position = 960, Duration = 1440 };
            part.notes.Add(project.CreateNote(60, 0, 1200));
            project.parts.Add(part);
            DocManager.Inst.ExecuteCmd(new LoadProjectNotification(project));
            project.tracks[0].RendererSettings.Renderer = new WorldlineRenderer(10);
            using var scope = AssistantToolRegistryPort.Shared.PushContext(new AssistantContext { Project = project });
            var draw = AssistantToolRegistry.InvokeJson("draw_pitch_curve",
                """{"part":0,"points":[{"tick":120,"cents":-25},{"tick":480,"cents":35},{"tick":720,"cents":10}]}""");
            Assert.True(draw.Ok, draw.Summary);
            var curve = Assert.Single(part.curves);
            Assert.Equal(0, curve.Sample(119));
            Assert.Equal(-25, curve.Sample(120));
            Assert.Equal(5, curve.Sample(300));
            Assert.Equal(35, curve.Sample(480));
            Assert.Equal(10, curve.Sample(720));
            Assert.Equal(0, curve.Sample(721));
            var add = AssistantToolRegistry.InvokeJson("apply_pitch_formula",
                """{"part":0,"start_tick":0,"end_tick":1000,"mode":"add","formula":"100*s"}""");
            Assert.True(add.Ok, add.Summary);
            var after = Assert.Single(part.curves);
            Assert.Equal(85, after.Sample(480));
            Assert.Equal(110, after.Sample(720));
            Assert.Equal(150, after.Sample(960));
            Assert.Equal(0, after.Sample(1000));
            DocManager.Inst.Undo();
            Assert.Same(curve, Assert.Single(part.curves));
            DocManager.Inst.Undo();
            Assert.Empty(part.curves);
        });

        [Fact]
        public void TensionDialogPreviewsAppliesAndUndoesWithoutChangingPitch() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var project = Expr.Create();
            var part = new UVoicePart { trackNo = 0, name = "Tension", Duration = 2400 };
            part.notes.Add(project.CreateNote(60, 0, 480));
            part.notes.Add(project.CreateNote(64, 480, 480));
            part.notes.Add(project.CreateNote(62, 960, 960));
            project.parts.Add(part);
            DocManager.Inst.ExecuteCmd(new LoadProjectNotification(project));
            project.tracks[0].RendererSettings.Renderer = new WorldlineRenderer(10);
            var before = new UCurve(project.expressions[Expr.PITD]) { xs = { 10, 80 }, ys = { -7, 0 } };
            part.curves.Add(before);
            var owner = new Window();
            var dialog = new SmartPitchDialog(project, part, part.notes.ToArray(), tension: true);
            try {
                owner.Show();
                var completion = dialog.ShowDialog<bool>(owner);
                HeadlessUi.Flush();
                Assert.False(dialog.FindControl<StackPanel>("PitchControls")!.IsVisible);
                Assert.True(dialog.FindControl<StackPanel>("TensionControls")!.IsVisible);
                var plot = dialog.FindControl<PitchPreviewPlot>("PreviewPlot")!;
                var natural = plot.Preview!.PeakCents;
                void Press(string name) {
                    dialog.FindControl<Button>(name)!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    HeadlessUi.Flush();
                }
                HeadlessUi.SaveScreenshot(dialog, "SmartTension");
                Press("StrongButton");
                var preview = plot.Preview!;
                Assert.True(preview.PeakCents > natural);
                Assert.Same(before, Assert.Single(part.curves));
                Press("GenerateButton");
                Assert.True(SpinWait.SpinUntil(() => { HeadlessUi.Flush(); return completion.IsCompleted; }, TimeSpan.FromSeconds(5)));
                Assert.True(completion.GetAwaiter().GetResult());
                var tenc = part.curves.Single(c => c.abbr == Expr.TENC);
                Assert.All(preview.Points, p => Assert.Equal(p.Cents, tenc.Sample(p.Tick)));
                Assert.Contains(before, part.curves);
                DocManager.Inst.Undo();
                Assert.Same(before, Assert.Single(part.curves));
            } finally { dialog.Close(); owner.Close(); }
        });

        [Fact]
        public void SingingDraftCommitAndTakeSwitchPreserveControlsOnReload() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var project = Expr.Create();
            var part = new UVoicePart { trackNo = 0, name = "Verse", Duration = 1920 };
            part.notes.Add(project.CreateNote(60, 0, 480));
            part.notes.Add(project.CreateNote(62, 480, 480));
            project.parts.Add(part);
            var dm = DocManager.Inst;
            dm.ExecuteCmd(new LoadProjectNotification(project));
            project.tracks[0].RendererSettings.Renderer = new WorldlineRenderer(10);
            var manual = new UCurve(project.expressions[Expr.PITD]) { xs = [0, 235, 479], ys = [0, 29, 0] };
            part.curves.Add(manual);
            var notes = part.notes.ToArray();
            var settings = new SmartPitchSettings(Seed: 180, ReplaceExisting: true);
            Assert.True(SmartPitch.Prepare(project, part, notes, settings).Generate().Apply().Ok);
            var initial = new SingingSession(project, part, notes);
            initial.AddAnchor(235, 85);
            var stale = new SingingSession(project, part, notes);
            stale.AddAnchor(235, -44);
            initial.SetPad(-30, 85);
            initial.CopyStyleToSelection();
            Assert.Single(part.maskedCurves);
            var p = initial.Preview().Points.Single(sample => sample.Tick == 235);
            Assert.Equal(85f, p.Guided, 2);
            Assert.Equal(114f, p.WithManual, 2);
            Assert.True(initial.Apply().Ok);
            Assert.False(stale.Apply().Ok);
            dm.Undo();
            Assert.Single(part.maskedCurves);
            dm.Redo();
            Assert.True(PitchTakes.Select(part, 0).Ok);
            var switched = new SingingSession(project, part, notes);
            Assert.Equal(85, Assert.Single(switched.Anchors).Cents);
            Assert.Equal(114f, switched.Preview().Points.Single(sample => sample.Tick == 235).WithManual, 2);
            Assert.Same(manual, Assert.Single(part.curves));
            string path = Path.Combine(Path.GetTempPath(), $"singing-controls-{Guid.NewGuid():N}.ustx");
            try {
                project.ustxVersion = Expr.kUstxVersion;
                project.BeforeSave();
                try { File.WriteAllText(path, Yaml.DefaultSerializer.Serialize(project)); }
                finally { project.AfterSave(); }
                var reopened = Expr.Load(path);
                var voice = Assert.IsType<UVoicePart>(Assert.Single(reopened.parts));
                var restored = new SingingSession(reopened, voice, voice.notes.ToArray());
                Assert.Equal(new SingingAnchor(235, 85), Assert.Single(restored.Anchors));
                Assert.Equal(-30, restored.Precision);
                Assert.Equal(85, restored.Energy);
                restored.Index = 1;
                Assert.Empty(restored.Anchors);
                Assert.Equal(-30, restored.Precision);
                Assert.Equal(85, restored.Energy);
                Assert.True(PitchTakes.List(voice)[0].Active);
            } finally { File.Delete(path); }
        });

        [Fact]
        public void SingingDialogEditsLocallyAndCancelLeavesNoCurves() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var project = Expr.Create();
            var part = new UVoicePart { trackNo = 0, name = "Chorus", Duration = 1920 };
            part.notes.Add(project.CreateNote(60, 0, 480));
            part.notes.Add(project.CreateNote(62, 480, 480));
            project.parts.Add(part);
            DocManager.Inst.ExecuteCmd(new LoadProjectNotification(project));
            project.tracks[0].RendererSettings.Renderer = new WorldlineRenderer(10);
            var owner = new Window();
            var dialog = new SingingDialog(project, part, part.notes.ToArray(), false, () => true);
            try {
                owner.Show();
                var completion = dialog.ShowDialog<bool>(owner);
                HeadlessUi.Flush();
                var editor = dialog.FindControl<SingingEditor>("ControlsEditor")!;
                var session = editor.Session!;
                var apply = dialog.FindControl<Button>("ApplySinging")!;
                Assert.False(apply.IsEnabled);
                var surface = editor.FindControl<SingingPitchSurface>("AnchorPlot")!;
                var center = surface.TranslatePoint(new Point(surface.Bounds.Width / 2, surface.Bounds.Height / 2), dialog)!.Value;
                dialog.MouseDown(center, Avalonia.Input.MouseButton.Left);
                dialog.MouseMove(center + new Vector(12, -20), Avalonia.Input.RawInputModifiers.LeftMouseButton);
                dialog.MouseUp(center + new Vector(12, -20), Avalonia.Input.MouseButton.Left);
                HeadlessUi.Flush();
                Assert.True(Assert.Single(session.Anchors).Cents > 0);
                Assert.True(apply.IsEnabled);
                session.SetPad(70, 42);
                editor.FindControl<Button>("CopyStyleButton")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(2, session.ChangedNotes);
                HeadlessUi.Flush();
                HeadlessUi.SaveScreenshot(dialog, "SingingControls");
                dialog.FindControl<Button>("Dismiss")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                HeadlessUi.Flush();
                Assert.True(completion.IsCompletedSuccessfully && !completion.GetAwaiter().GetResult());
                Assert.Empty(part.maskedCurves);
                Assert.Empty(part.curves);
            } finally { dialog.Close(); owner.Close(); }
        });

        [Fact]
        public void TakesSwitchMergeDeleteUndoAndRoundTripWithoutReplacingPitd() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var project = Expr.Create();
            var part = new UVoicePart { trackNo = 0, name = "Verse", Duration = 1920 };
            for (int i = 0; i < 3; i++) part.notes.Add(project.CreateNote(60 + i, 480 * i, 480));
            project.parts.Add(part);
            DocManager.Inst.ExecuteCmd(new LoadProjectNotification(project));
            var notes = part.notes.ToArray();
            var pitd = new UCurve(project.expressions[Expr.PITD]) { xs = [0, 350, 460], ys = [0, 27, 0] };
            part.curves.Add(pitd);
            SmartPitch.Result Generate(SmartPitchSettings preset, int seed) {
                project.tracks[0].RendererSettings.Renderer = new WorldlineRenderer(10);
                return SmartPitch.Prepare(project, part, notes, preset with { Seed = seed, ReplaceExisting = true }).Generate();
            }
            int Active() => PitchTakes.List(part).Single(t => t.Active).Id;
            Assert.True(Generate(SmartPitchSettings.Gentle, 7).Apply().Ok);
            var early = part.maskedCurves[0].ToSteps();
            Assert.True(Generate(SmartPitchSettings.Strong, 19).Apply().Ok);
            var late = part.maskedCurves[1].ToSteps();
            var pending = Generate(SmartPitchSettings.Natural, 91);
            Assert.Equal(2, Active());
            Assert.False(PitchTakes.Delete(part, 0).Ok);
            Assert.False(PitchTakes.Select(part, 27).Ok);
            var owner = new Window();
            owner.Show();
            void Use(int index, string action) {
                project.tracks[0].RendererSettings.Renderer = new WorldlineRenderer(10);
                var dialog = new SmartPitchDialog(project, part, [notes[1]]);
                try {
                    var completion = dialog.ShowDialog<bool>(owner);
                    HeadlessUi.Flush();
                    var list = dialog.FindControl<ComboBox>("VersionBox")!;
                    Assert.True(list.IsEffectivelyVisible);
                    Assert.Equal(Active(), PitchTakes.List(part)[list.SelectedIndex].Id);
                    int current = Active();
                    list.SelectedIndex = index;
                    HeadlessUi.Flush();
                    Assert.Equal(current, Active());
                    if (index == 0) Assert.False(dialog.FindControl<Button>("DeleteVersion")!.IsEnabled);
                    var button = dialog.FindControl<Button>(action)!;
                    Assert.True(button.IsEnabled && button.IsEffectivelyVisible);
                    if (action == "UseSelection") {
                        var whole = dialog.FindControl<Button>("UseVersion")!;
                        Assert.True(whole.Bounds.Right <= button.Bounds.Left);
                        AssertVerticallyInside(button, dialog);
                        HeadlessUi.SaveScreenshot(dialog, "PitchTakes");
                    }
                    button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    HeadlessUi.Flush();
                    Assert.True(completion.IsCompleted && completion.GetAwaiter().GetResult());
                    Assert.Same(pitd, Assert.Single(part.curves));
                } finally { dialog.Close(); }
            }
            try {
                Use(1, "UseSelection");
                Assert.Equal(3, Active());
                var combined = part.maskedCurves[2].ToSteps();
                Assert.Contains(early, p => p.Key is > 480 and < 960 && p.Value != late[p.Key]);
                foreach (var (tick, value) in combined)
                    Assert.Equal(tick is > 480 and < 960 ? early[tick] : late[tick], value);
                Assert.False(pending.Apply().Ok);
                Use(0, "UseVersion");
                Assert.Equal(0, Active());
                Use(1, "UseVersion");
                Assert.Equal(1, Active());
                Use(1, "DeleteVersion");
                Assert.Equal(0, Active());
                Assert.DoesNotContain(PitchTakes.List(part), t => t.Id == 1);
                DocManager.Inst.Undo();
                Assert.Equal(1, Active());
                DocManager.Inst.Redo();
                Assert.Equal(0, Active());
                DocManager.Inst.Undo();
                Assert.Equal(1, Active());
            } finally { owner.Close(); }
            string path = Path.Combine(Path.GetTempPath(), $"nextutau-pitch-{Guid.NewGuid():N}.ustx");
            try {
                project.ustxVersion = Expr.kUstxVersion;
                project.BeforeSave();
                try { File.WriteAllText(path, Yaml.DefaultSerializer.Serialize(project)); }
                finally { project.AfterSave(); }
                var loaded = Expr.Load(path);
                var saved = Assert.IsType<UVoicePart>(Assert.Single(loaded.parts));
                Assert.Equal(PitchTakes.List(part), PitchTakes.List(saved));
                Assert.Equal(3, saved.maskedCurves.Count);
                Assert.Equal(27, Assert.Single(saved.curves).Sample(350));
                Assert.Equal(early, saved.maskedCurves[0].ToSteps());
                Assert.Equal(late, saved.maskedCurves[1].ToSteps());
                Assert.Equal(part.maskedCurves[2].ToSteps(), saved.maskedCurves[2].ToSteps());
            } finally { File.Delete(path); }
        });

        [Fact]
        public void SmartPitchStartsFromLiveAndKeepsItsOwnDraft() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var project = Expr.Create();
            var part = new UVoicePart { trackNo = 0, name = "Live 01", Duration = 1920 };
            part.notes.Add(project.CreateNote(60, 0, 480));
            part.notes.Add(project.CreateNote(61, 480, 480));
            part.notes.Add(project.CreateNote(65, 960, 480));
            project.parts.Add(part);
            project.tracks[0].RendererSettings.Renderer = new WorldlineRenderer(10);
            var options = new SmartPitchSettings(91, 36, 24, 18, PitchCorrection: false) { VibratoStart = 12, VibratoPeriod = 136 };
            ClassicLivePitch.SetSettings(part, options).Execute();
            var live = ClassicLivePitch.PreparePreview(project, part)!.Preview(options with { ReplaceExisting = true })!;
            var dialog = new SmartPitchDialog(project, part, part.notes);
            try {
                dialog.Show();
                HeadlessUi.Flush();
                var plot = dialog.FindControl<PitchPreviewPlot>("PreviewPlot")!;
                Assert.Equal(live.Points, plot.Preview!.Points);
                Assert.Equal("42", dialog.FindControl<TextBox>("Seed")!.Text);
                Assert.False(dialog.FindControl<CheckBox>("Correction")!.IsChecked);
                Assert.Equal(12, dialog.FindControl<Slider>("VibratoStart")!.Value);
                var period = dialog.FindControl<Slider>("VibratoPeriod")!;
                Assert.Equal(136, period.Value);
                HeadlessUi.SaveScreenshot(dialog, "SmartPitchFromLive");
                period.Value = 180;
                HeadlessUi.Flush();
                Assert.NotEqual(live.Points, plot.Preview!.Points);
                Assert.Equal(options, ClassicLivePitch.GetSettings(part));
                Assert.Single(PitchTakes.List(part));
            } finally { dialog.Close(); }
        });

        [Fact]
        public void DialogAndAgentGenerateTheSameSeededCurveAndCanUndo() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var project = Expr.Create();
            var part = new UVoicePart { trackNo = 0, name = "Pitch", Duration = 2400 };
            part.notes.Add(project.CreateNote(60, 0, 900));
            part.notes.Add(project.CreateNote(64, 900, 900));
            part.notes.Add(project.CreateNote(67, 1920, 420));
            project.parts.Add(part);
            DocManager.Inst.ExecuteCmd(new LoadProjectNotification(project));
            project.tracks[0].RendererSettings.Renderer = new WorldlineRenderer(10);
            using var context = AssistantToolRegistryPort.Shared.PushContext(new AssistantContext { Project = project });
            const string tool = "generate_smart_pitch";
            var before = new UCurve(project.expressions[Expr.PITD]) { xs = { 1920, 2000, 2339 }, ys = { 0, 37, 0 } };
            part.curves.Add(before);
            Assert.False(AssistantToolRegistry.InvokeJson(tool, """{"part":0,"all":true,"expression":101}""").Ok);
            Assert.False(AssistantToolRegistry.InvokeJson(tool, """{"part":0,"all":true,"seed":"repeatable"}""").Ok);
            Assert.False(AssistantToolRegistry.InvokeJson(tool, """{"part":0,"all":true,"seed":2147483648}""").Ok);
            var preview = AssistantToolRegistry.InvokeJson(tool, """{"part":0,"all":true,"dry_run":true}""");
            Assert.True(preview.Ok, preview.Summary);
            using var previewDetail = JsonDocument.Parse(preview.Detail!);
            Assert.True(previewDetail.RootElement.GetProperty("seed").GetInt32() >= 0);
            Assert.Same(before, Assert.Single(part.curves));
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            var job = SmartPitch.Prepare(project, part, part.notes.ToArray(), new SmartPitchSettings());
            Assert.Throws<OperationCanceledException>(() => job.Generate(cancel.Token));
            var result = AssistantToolRegistry.InvokeJson(tool, """{"part":0,"all":true,"seed":123456}""");
            Assert.True(result.Ok, result.Summary);
            using var resultDetail = JsonDocument.Parse(result.Detail!);
            Assert.Equal(123456, resultDetail.RootElement.GetProperty("seed").GetInt32());
            Assert.Same(before, Assert.Single(part.curves));
            var curve = Assert.Single(part.maskedCurves);
            Assert.Contains(curve.runs.SelectMany(run => run.ys), y => y != 0 && y != 37);
            Assert.False(curve.TrySample(2000, out _));
            Assert.Equal(37, before.Sample(2000));
            var expected = curve.ToSteps().ToArray();
            DocManager.Inst.Undo();
            Assert.Same(before, Assert.Single(part.curves));
            Assert.Empty(part.maskedCurves);

            // Undo revalidates singerless tracks and may select a preference-dependent fallback.
            project.tracks[0].RendererSettings.Renderer = new WorldlineRenderer(10);
            var owner = new Window();
            var dialog = new SmartPitchDialog(project, part, part.notes.ToArray());
            try {
                owner.Show();
                var completion = dialog.ShowDialog<bool>(owner);
                var seedBox = dialog.FindControl<TextBox>("Seed")!;
                var generate = dialog.FindControl<Button>("GenerateButton")!;
                Assert.True(int.TryParse(seedBox.Text, out int initialSeed) && initialSeed >= 0);
                seedBox.Text = "3.5";
                generate.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Assert.True(dialog.FindControl<TextBlock>("Status")!.IsVisible);
                Assert.Same(before, Assert.Single(part.curves));
                seedBox.Text = "123456";
                generate.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Assert.True(SpinWait.SpinUntil(() => { HeadlessUi.Flush(); return completion.IsCompleted; }, TimeSpan.FromSeconds(5)));
                Assert.True(completion.GetAwaiter().GetResult());
                Assert.Equal(expected, Assert.Single(part.maskedCurves).ToSteps().ToArray());
                Assert.Same(before, Assert.Single(part.curves));
                DocManager.Inst.Undo();
                Assert.Same(before, Assert.Single(part.curves));
                Assert.Empty(part.maskedCurves);
            } finally { dialog.Close(); owner.Close(); }
        });
    }
}
