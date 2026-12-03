using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.VisualTree;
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
            const string replaceText = "\u8986\u76D6\u5DF2\u6709\u97F3\u9AD8\u7EBF";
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
            var curve = Assert.Single(part.curves);
            Assert.Contains(curve.ys, y => y != 0 && y != 37);
            Assert.Equal(37, curve.Sample(2000));
            var expectedX = curve.xs.ToArray();
            var expectedY = curve.ys.ToArray();
            DocManager.Inst.Undo();
            Assert.Same(before, Assert.Single(part.curves));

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
                Assert.Equal(expectedX, Assert.Single(part.curves).xs);
                Assert.Equal(expectedY, Assert.Single(part.curves).ys);
                DocManager.Inst.Undo();
                Assert.Same(before, Assert.Single(part.curves));
            } finally { dialog.Close(); owner.Close(); }
        });
    }
}
