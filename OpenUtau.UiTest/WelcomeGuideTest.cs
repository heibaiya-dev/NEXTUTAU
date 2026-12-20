using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using OpenUtau.App.Controls;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Assistant.Agents;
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
                Assert.True(guide.FindControl<Button>("PlatformLink")!.IsEffectivelyVisible);
                Assert.True(guide.FindControl<Border>("Recommendation")!.IsEffectivelyVisible);
                Assert.Contains(YegouApi.Affiliate, guide.FindControl<TextBlock>("RegistrationHelp")!.Text);
                HeadlessUi.SaveScreenshot(guide, "Welcome-2-Yegou");
                Click(guide, "NextButton");
                guide.FindControl<Slider>("LessonSlider")!.Value = 2;
                HeadlessUi.Flush();
                Assert.Equal("最高", guide.FindControl<TextBlock>("EffortReadout")!.Text);
                HeadlessUi.SaveScreenshot(guide, "Welcome-3-Effort");
                Click(guide, "NextButton");
                guide.FindControl<Slider>("ExpressionSlider")!.Value = 90;
                HeadlessUi.Flush();
                Assert.True(score.IsEffectivelyVisible);
                HeadlessUi.SaveScreenshot(guide, "Welcome-4-Pitch");
                Click(guide, "NextButton");
                Assert.Equal(4, guide.CurrentPage);
                guide.FindControl<ComboBox>("ServiceBox")!.SelectedIndex = 0;
                Assert.Contains("野狗 API", guide.FindControl<ComboBox>("ServiceBox")!.SelectedItem?.ToString());
                Assert.True(guide.FindControl<YegouSetupPanel>("YegouSetup")!.IsEffectivelyVisible);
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
                Assert.Equal(4, guide.CurrentPage);
                Click(guide, "BackButton");
                Assert.Equal(0, guide.CurrentPage);
                Click(guide, "SkipButton");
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
        public void QuickSetupSavesProtectedYegouChannelWithoutSendingRequests() => HeadlessUi.Run(() => {
            if (!OperatingSystem.IsWindows()) return;
            MainWindowTest.InitCore();
            var previous = Preferences.Default;
            Preferences.Default = new Preferences.SerializablePreferences { ReduceAnimations = true };
            var guide = new WelcomeGuide();
            try {
                guide.Show();
                Click(guide, "SkipButton");
                Click(guide, "NextButton");
                Assert.True(guide.FindControl<TextBlock>("Problem")!.IsVisible);
                var panel = guide.FindControl<YegouSetupPanel>("YegouSetup")!;
                panel.FindControl<Button>("SwitchButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                HeadlessUi.Flush();
                var key = panel.FindControl<TextBox>("KeyBox")!;
                const string fakeKey = "test-onboarding-value-no-provider";
                Assert.NotEqual('\0', key.PasswordChar);
                key.Text = fakeKey;
                panel.FindControl<TextBox>("ModelId")!.Text = "deepseek-v4.1-flash";
                Click(guide, "NextButton");
                Assert.Equal(5, guide.CurrentPage);
                Click(guide, "SkipButton");
                Assert.False(guide.IsVisible);
                var selected = AgentModelCatalog.Selected!;
                Assert.Equal("deepseek-v4.1-flash", selected.Model);
                Assert.Equal("DeepSeek V4.1 Flash", selected.DisplayName);
                Assert.Equal(1000000, selected.ContextWindow);
                Assert.Equal(128000, selected.MaxOutputTokens);
                Assert.Equal(YegouApi.Endpoint, selected.Endpoint);
                Assert.Equal("low", selected.ReasoningEffort);
                Assert.Equal(new[] { "low", "high", "max" }, selected.ReasoningEfforts);
                Assert.Equal(fakeKey, selected.ApiKey);
                Assert.DoesNotContain(fakeKey, Preferences.Default.AssistantModelRegistry);
                Assert.DoesNotContain(fakeKey, Preferences.Default.AssistantModelChannels);
                Assert.Single(AgentModelCatalog.Models);
            } finally {
                if (guide.IsVisible) guide.Close();
                Preferences.Default = previous;
                Preferences.Save();
            }
        });
    }
}
