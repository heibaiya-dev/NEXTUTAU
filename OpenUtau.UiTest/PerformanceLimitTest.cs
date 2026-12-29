using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using OpenUtau.App.Performance;
using OpenUtau.App.ViewModels;
using OpenUtau.App.Views;
using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.UiTest {
    public class PerformanceLimitTest {
        [Fact]
        public void IgnoreIdleAndDistinguishThermalReasons() {
            Assert.Equal(WindowsLimitProbe.Cause.None, WindowsLimitProbe.Classify(0x20, 12));
            Assert.Equal(WindowsLimitProbe.Cause.None, WindowsLimitProbe.Classify(0x111, 90));
            Assert.Equal(WindowsLimitProbe.Cause.GpuThermalPolicy, WindowsLimitProbe.Classify(0x20, 90));
            Assert.Equal(WindowsLimitProbe.Cause.HardwareThermal, WindowsLimitProbe.Classify(0x60, 90));
            Assert.Equal(WindowsLimitProbe.Cause.GpuPower, WindowsLimitProbe.Classify(4, 90));
            Assert.Equal(2500, PreferencesViewModel.DiffSingerStepsChoices[^1]);
        }

        [Fact]
        public void LimitPromptChoiceSticksAcrossSchedulerLifetimesAndCauses() {
            WindowsPerformanceLimitSession.ResetForTests();
            try {
                Assert.True(WindowsPerformanceLimitSession.CanPrompt);
                Assert.True(WindowsPerformanceLimitSession.TryReservePrompt());
                Assert.False(WindowsPerformanceLimitSession.CanPrompt);
                Assert.Null(WindowsPerformanceLimitSession.Choice);
                Assert.False(WindowsPerformanceLimitSession.TryReservePrompt());

                // Closing the first dialog is the same session decision as declining it.
                WindowsPerformanceLimitSession.Complete(false);
                Assert.False(WindowsPerformanceLimitSession.CanPrompt);
                Assert.False(WindowsPerformanceLimitSession.Choice == true);
                Assert.False(WindowsPerformanceLimitSession.TryReservePrompt());

                // A fresh scheduler still sees the same in-memory decision; no cause can reopen it.
                WindowsPerformanceLimitSession.Complete(true);
                Assert.False(WindowsPerformanceLimitSession.Choice == true);
                Assert.False(WindowsPerformanceLimitSession.TryReservePrompt());
            } finally {
                WindowsPerformanceLimitSession.ResetForTests();
            }
        }

        [Fact]
        public async Task AcceptedLimitPromptRemainsTheForegroundReleaseChoice() {
            WindowsPerformanceLimitSession.ResetForTests();
            try {
                Assert.True(await WindowsPerformanceLimitSession.PromptOnceAsync(() => Task.FromResult(true)));
                Assert.True(WindowsPerformanceLimitSession.Choice);
                Assert.False(WindowsPerformanceLimitSession.CanPrompt);
                Assert.False(WindowsPerformanceLimitSession.TryReservePrompt());
            } finally {
                WindowsPerformanceLimitSession.ResetForTests();
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task FailedOrCancelledPromptKeepsLimitsWithoutAskingAgain(bool cancelled) {
            WindowsPerformanceLimitSession.ResetForTests();
            try {
                if (cancelled) {
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                        WindowsPerformanceLimitSession.PromptOnceAsync(() => Task.FromCanceled<bool>(new CancellationToken(true))));
                } else {
                    await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        WindowsPerformanceLimitSession.PromptOnceAsync(() => throw new InvalidOperationException("Owner closed")));
                }
                Assert.False(WindowsPerformanceLimitSession.Choice);
                Assert.False(WindowsPerformanceLimitSession.CanPrompt);
                Assert.False(await WindowsPerformanceLimitSession.PromptOnceAsync(() => throw new InvalidOperationException("Repeated prompt")));
            } finally {
                WindowsPerformanceLimitSession.ResetForTests();
            }
        }

        [Fact]
        public void OnlyExplicitAllowAcceptsTheLimitDialog() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            string language = Preferences.Default.Language;
            Preferences.Default.Language = "zh-CN";
            var owner = new Window { Width = 800, Height = 500 };
            try {
                owner.Show();
                foreach (string action in new[] { "Decline", "Close", "Allow" }) {
                    var sample = new WindowsLimitProbe.Sample(WindowsLimitProbe.Cause.GpuThermalPolicy, 1170, 75);
                    var prompt = new PerformanceLimitDialog(sample);
                    var answer = prompt.ShowDialog<bool>(owner);
                    HeadlessUi.Flush();
                    Assert.Contains("SW Thermal", prompt.FindControl<TextBlock>("Explanation")!.Text);
                    Assert.Contains("MHz", prompt.FindControl<TextBlock>("Explanation")!.Text);
                    Assert.False(answer.IsCompleted);
                    if (action == "Decline") HeadlessUi.SaveScreenshot(prompt, "Performance-Limit");
                    if (action == "Close") prompt.Close();
                    else prompt.FindControl<Button>(action)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.True(SpinWait.SpinUntil(() => { HeadlessUi.Flush(); return answer.IsCompleted; }, TimeSpan.FromSeconds(3)));
                    Assert.Equal(action == "Allow", answer.GetAwaiter().GetResult());
                }
            } finally {
                Preferences.Default.Language = language;
                owner.Close();
            }
        });
    }
}
