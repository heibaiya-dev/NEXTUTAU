using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using OpenUtau.App.Controls;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.UiTest {
    public class WelcomeGuideTest {
        static void WaitFor(Func<bool> condition) {
            Assert.True(SpinWait.SpinUntil(() => { HeadlessUi.Flush(); return condition(); }, TimeSpan.FromSeconds(6)));
            HeadlessUi.Flush();
        }

        static void Click(Window guide, string name) {
            var button = guide.FindControl<Button>(name)!;
            Assert.True(button.IsEffectivelyVisible && button.IsEffectivelyEnabled);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            HeadlessUi.Flush();
        }

        [Fact]
        public void TutorialAnimatesThenTeachesWithoutChangingTheProject() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            HeadlessUi.Errors.Clear();
            var project = DocManager.Inst.Project;
            var revision = DocManager.Inst.Revision;
            var guide = new WelcomeGuide();
            try {
                guide.Show();
                var score = guide.FindControl<WelcomeScore>("Score")!;
                var actions = guide.FindControl<Grid>("Actions")!;
                if (!FluentMotion.ReducedMotion) {
                    Assert.False(actions.IsVisible);
                    WaitFor(() => score.Progress > .25);
                    Assert.InRange(score.Progress, .25, 1);
                }
                WaitFor(() => actions.IsVisible);
                Assert.Equal(1, score.Progress);
                HeadlessUi.SaveScreenshot(guide, "Welcome-1-Intro");
                Click(guide, "NextButton");
                Assert.Equal(1, guide.CurrentPage);
                guide.FindControl<Slider>("LessonSlider")!.Value = 2;
                HeadlessUi.Flush();
                Assert.Equal("最高", guide.FindControl<TextBlock>("EffortReadout")!.Text);
                HeadlessUi.SaveScreenshot(guide, "Welcome-2-Effort");
                Click(guide, "NextButton");
                Assert.Equal(2, guide.CurrentPage);
                guide.FindControl<Slider>("ExpressionSlider")!.Value = 90;
                HeadlessUi.Flush();
                Assert.True(score.IsEffectivelyVisible);
                HeadlessUi.SaveScreenshot(guide, "Welcome-3-Pitch");
                Click(guide, "NextButton");
                Assert.Equal(3, guide.CurrentPage);
                var picker = Assert.IsType<NextUtau.PerformanceUI.PerformancePicker>(guide.FindControl<Border>("PerformanceHost")!.Child);
                picker.Level = 4;
                HeadlessUi.Flush();
                Assert.False(picker.RequestRoot);
                HeadlessUi.SaveScreenshot(guide, "Welcome-4-Performance");
                Click(guide, "SkipButton");
                Assert.Equal(4, guide.CurrentPage);
                Assert.Null(guide.FindControl<Button>("PlatformLink"));
                Assert.Null(guide.FindControl<Button>("AuthorizeButton"));
                Assert.Null(guide.FindControl<StackPanel>("Registration"));
                Assert.Null(guide.FindControl<Control>("YegouSetup"));
                var services = guide.FindControl<ComboBox>("ServiceBox")!.ItemsSource?.Cast<object>().Select(item => item.ToString()) ?? [];
                Assert.DoesNotContain(services, item => item?.Contains("野狗 API") == true);
                HeadlessUi.SaveScreenshot(guide, "Welcome-5-Setup");
                Click(guide, "SkipButton");
                Assert.Equal(5, guide.CurrentPage);
                Click(guide, "SkipButton");
                Assert.Same(project, DocManager.Inst.Project);
                Assert.Equal(revision, DocManager.Inst.Revision);
                Assert.Empty(HeadlessUi.Errors.Snapshot());
            } finally { if (guide.IsVisible) guide.Close(); }
        });

        [Fact]
        public void FirstRunCanSkipLessonsAndCompleteOfflineOnlyOnce() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var prefs = Preferences.Default;
            var previous = (prefs.WelcomeGuideCompleted, prefs.ReduceAnimations);
            var originalChannels = prefs.AssistantModelChannels;
            prefs.WelcomeGuideCompleted = false;
            prefs.ReduceAnimations = true;
            var host = new MainWindow();
            try {
                host.Show();
                host.ShowFirstRunGuide();
                WaitFor(() => host.OwnedWindows.OfType<WelcomeGuide>().Any());
                var guide = Assert.Single(host.OwnedWindows.OfType<WelcomeGuide>());
                Click(guide, "SkipButton");
                Assert.Equal(3, guide.CurrentPage);
                Click(guide, "BackButton");
                Assert.Equal(0, guide.CurrentPage);
                Click(guide, "SkipButton");
                Assert.True(guide.FindControl<StackPanel>("PerformanceStep")!.IsEffectivelyVisible);
                Click(guide, "SkipButton");
                Assert.True(guide.FindControl<StackPanel>("Setup")!.IsEffectivelyVisible);
                Click(guide, "SkipButton");
                Assert.True(guide.FindControl<StackPanel>("ResourcesPage")!.IsEffectivelyVisible);
                Click(guide, "SkipButton");
                WaitFor(() => prefs.WelcomeGuideCompleted);
                host.ShowFirstRunGuide();
                HeadlessUi.Flush();
                Assert.Empty(host.OwnedWindows.OfType<WelcomeGuide>());
                Assert.Equal(originalChannels, prefs.AssistantModelChannels);
            } finally {
                host.Close();
                (prefs.WelcomeGuideCompleted, prefs.ReduceAnimations) = previous;
                Preferences.Save();
            }
        });

        [Fact]
        public void ResourcePageDoesNotDownloadUntilAskedAndRetriesOnlyFailures() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            HeadlessUi.Errors.Clear();
            var calls = new List<string>();
            var guide = new WelcomeGuide(resourcesOnly: true) {
                ResourceReady = id => false,
                InstallResource = (id, progress, token) => {
                    calls.Add(id);
                    progress.Report(.5);
                    if (id == "rmvpe" && calls.Count(x => x == id) == 1) throw new IOException("test");
                    return Task.CompletedTask;
                },
            };
            try {
                guide.Show();
                var next = guide.FindControl<Button>("NextButton")!;
                WaitFor(() => next.IsEnabled);
                var rows = guide.FindControl<StackPanel>("ResourceGroups")!.Children.OfType<CheckBox>().ToArray();
                Assert.Equal(ModelCatalog.All.Select(asset => asset.Group).Distinct().Count(), rows.Length);
                Assert.All(rows, row => Assert.True(row.IsChecked));
                Assert.Empty(calls);
                HeadlessUi.SaveScreenshot(guide, "Welcome-6-Models");
                Click(guide, "NextButton");
                Assert.Equal(ModelCatalog.All.Select(asset => asset.Id).Order(), calls.Order());
                Assert.True(guide.ProjectModelsAdded);
                Assert.True(guide.FindControl<TextBlock>("ResourceErrors")!.IsEffectivelyVisible);
                Assert.Equal("重试下载", next.Content);
                Click(guide, "NextButton");
                Assert.Equal(ModelCatalog.All.Count + 1, calls.Count);
                Assert.Equal("rmvpe", calls.Last());
                Assert.Equal("完成", next.Content);
                Click(guide, "NextButton");
                Assert.False(guide.IsVisible);
                Assert.Empty(HeadlessUi.Errors.Snapshot());
            } finally { if (guide.IsVisible) guide.Close(); }
        });

        [Fact]
        public void OnlySelectedGroupIsFetchedAndTheRestCanBeDeferred() => HeadlessUi.Run(() => {
            var calls = new List<string>();
            var guide = new WelcomeGuide(resourcesOnly: true) {
                ResourceReady = _ => false,
                InstallResource = (id, _, _) => { calls.Add(id); return Task.CompletedTask; },
            };
            try {
                guide.Show();
                var next = guide.FindControl<Button>("NextButton")!;
                WaitFor(() => next.IsEnabled);
                foreach (var row in guide.FindControl<StackPanel>("ResourceGroups")!.Children.OfType<CheckBox>().Skip(1)) row.IsChecked = false;
                HeadlessUi.Flush();
                Click(guide, "NextButton");
                Assert.Equal(ModelCatalog.Separation, Assert.Single(calls));
                Assert.False(guide.ProjectModelsAdded);
                Assert.Equal("完成", next.Content);
                Click(guide, "NextButton");
                Assert.False(guide.IsVisible);
                Assert.Single(calls);
            } finally { if (guide.IsVisible) guide.Close(); }
        });

        [Fact]
        public void CancellingLeavesReadyResourcesAloneAndRestoresSkip() => HeadlessUi.Run(() => {
            var calls = new List<string>();
            var guide = new WelcomeGuide(resourcesOnly: true) {
                ResourceReady = id => id != ModelCatalog.Separation,
                InstallResource = (id, progress, token) => {
                    calls.Add(id);
                    return Task.Delay(Timeout.Infinite, token);
                },
            };
            try {
                guide.Show();
                var next = guide.FindControl<Button>("NextButton")!;
                WaitFor(() => next.IsEnabled);
                Click(guide, "NextButton");
                Assert.Equal(ModelCatalog.Separation, Assert.Single(calls));
                Assert.Equal("取消下载", next.Content);
                Click(guide, "NextButton");
                WaitFor(() => guide.FindControl<Button>("SkipButton")!.IsEffectivelyVisible);
                Assert.Contains("已取消", guide.FindControl<TextBlock>("ResourceStatus")!.Text);
                Click(guide, "SkipButton");
                Assert.False(guide.IsVisible);
                Assert.Single(calls);
            } finally { if (guide.IsVisible) guide.Close(); }
        });

        [Fact]
        public void GuideShowsNoLoginOrRegistrationEntryPoints() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var guide = new WelcomeGuide();
            try {
                guide.Show();
                Assert.Null(guide.FindControl<Button>("PlatformLink"));
                Assert.Null(guide.FindControl<Button>("AuthorizeButton"));
                Assert.Null(guide.FindControl<StackPanel>("Registration"));
                WaitFor(() => guide.FindControl<Grid>("Actions")!.IsVisible);
                Click(guide, "SkipButton");
                Assert.Equal(3, guide.CurrentPage);
                Assert.Null(guide.FindControl<Control>("YegouSetup"));
                Assert.Empty(guide.GetVisualDescendants().OfType<Button>()
                    .Where(button => button.Content?.ToString() is "授权登录" or "注册账号"));
                Assert.Empty(guide.GetVisualDescendants().OfType<TextBlock>()
                    .Where(text => text.Text?.Contains("野狗 API") == true));
            } finally { if (guide.IsVisible) guide.Close(); }
        });

        [Fact]
        public void PerformanceScheduleButtonPreviewsAndCommitsOnlyOnApply() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var prefs = Preferences.Default;
            var previous = (prefs.Language, prefs.ReduceAnimations);
            int level = Core.DiffSinger.PerformanceProfile.Level;
            prefs.Language = "zh-CN";
            prefs.ReduceAnimations = true;
            var host = new MainWindow { Width = 1100, Height = 700 };
            try {
                host.Show();
                HeadlessUi.Flush();
                var caption = host.FindControl<TextBlock>("ScheduleLevel")!;
                string? original = caption.Text;
                Assert.Equal("性能调度", host.FindControl<TextBlock>("ScheduleTitle")!.Text);
                Click(host, "PerformanceScheduleButton");
                var preview = Assert.Single(host.OwnedWindows.OfType<PerformancePickerDialog>());
                var picker = preview.FindControl<NextUtau.PerformanceUI.PerformancePicker>("Picker")!;
                Assert.Equal(level, picker.Level);
                picker.Level = 4;
                Assert.False(picker.RequestRoot);
                Assert.Equal(original, caption.Text);
                WaitFor(() => picker.Bounds.Width > 270);
                if (OperatingSystem.IsWindows()) {
                    var permission = Assert.Single(picker.GetVisualDescendants().OfType<CheckBox>());
                    Assert.True(permission.Bounds.Width > 120, "The permission label must not be clipped by the app theme");
                }
                Assert.Contains(picker.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "狂暴");
                HeadlessUi.SaveScreenshot(preview, "Performance-AstraBoost");
                Click(preview, "CancelButton");
                Assert.Equal(level, Core.DiffSinger.PerformanceProfile.Level);
                Click(host, "PerformanceScheduleButton");
                var dialog = Assert.Single(host.OwnedWindows.OfType<PerformancePickerDialog>());
                var selection = dialog.FindControl<NextUtau.PerformanceUI.PerformancePicker>("Picker")!;
                Assert.Equal(level, selection.Level);
                selection.Level = level == 4 ? 0 : 4;
                Click(dialog, "ApplyButton");
                Assert.Equal(selection.Level, Core.DiffSinger.PerformanceProfile.Level);
                Assert.Equal(level == 4 ? "节能" : "AstraBoost", caption.Text);
                HeadlessUi.SaveScreenshot(host, "Performance-Button");
            } finally {
                host.Close();
                (prefs.Language, prefs.ReduceAnimations) = previous;
                Core.DiffSinger.PerformanceProfile.Apply(level);
            }
        });

        [Fact]
        public void CanaryV5NoticeShowsOnceOnStartup() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var prefs = Preferences.Default;
            var previous = (prefs.CanaryV5NoticeShown, prefs.WelcomeGuideCompleted, prefs.ReduceAnimations);
            prefs.CanaryV5NoticeShown = false;
            prefs.WelcomeGuideCompleted = true;
            prefs.ReduceAnimations = true;
            var host = new MainWindow();
            try {
                host.Show();
                host.ShowStartupNotices();
                WaitFor(() => host.OwnedWindows.OfType<MessageBox>().Any());
                var notice = Assert.Single(host.OwnedWindows.OfType<MessageBox>());
                Assert.Equal("NEXTUTAU · CanaryV5 更新提示", notice.Title);
                notice.Close();
                WaitFor(() => prefs.CanaryV5NoticeShown);
                Assert.Empty(host.OwnedWindows.OfType<WelcomeGuide>());
                host.ShowStartupNotices();
                HeadlessUi.Flush();
                Assert.Empty(host.OwnedWindows.OfType<MessageBox>());
            } finally {
                host.Close();
                (prefs.CanaryV5NoticeShown, prefs.WelcomeGuideCompleted, prefs.ReduceAnimations) = previous;
                Preferences.Save();
            }
        });
    }
}
