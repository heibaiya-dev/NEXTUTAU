using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.UiTest {
    public class DesktopLifetimeTest {
        // A mutex is recursive on its owning thread. Probe from a different thread while
        // keeping the owner alive, so thread exit cannot mask a missing ReleaseMutex.
        static bool CompetingLaunch(string name) {
            var probe = Task.Factory.StartNew(() => {
                bool ran = false;
                bool acquired = App.Program.RunWithInstanceLock(name, TimeSpan.Zero, () => ran = true);
                Assert.Equal(acquired, ran);
                return acquired;
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            return probe.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void InstanceLockExcludesDuplicatesAndReleasesOnReturnOrFailure(bool abandoned) {
            string name = $"NEXTUTAU.UiTest.{Guid.NewGuid():N}";
            using var keepNameAlive = new Mutex(false, name);
            if (abandoned) {
                var owner = new Thread(() => keepNameAlive.WaitOne()) { IsBackground = true };
                owner.Start();
                Assert.True(owner.Join(TimeSpan.FromSeconds(5)));
            }

            Assert.True(App.Program.RunWithInstanceLock(name, TimeSpan.Zero, () => {
                Assert.False(CompetingLaunch(name));
            }));
            Assert.True(CompetingLaunch(name));
            Assert.Throws<IOException>(() => {
                App.Program.RunWithInstanceLock(name, TimeSpan.Zero, () => throw new IOException());
            });
            Assert.True(CompetingLaunch(name));
        }

        [Fact]
        public void VetoedDiscardKeepsRecoveryAndPromptsAgain() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var doc = DocManager.Inst;
            var previous = doc.Project;
            var prefs = Preferences.Default;
            var saved = (prefs.RecoveryPath, prefs.ClearCacheOnQuit, prefs.DeleteAutoSaveOnClose, doc.Recovered);
            var window = new MainWindow();
            const string recovery = "pending-recovery.ustx";
            void Discard() {
                window.Close();
                var prompt = Assert.Single(window.OwnedWindows.OfType<MessageBox>());
                var no = Assert.Single(prompt.GetLogicalButtons(), b => Equals(b.Content, prompt.FindResource("button.no")));
                no.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                HeadlessUi.Flush();
            }
            void Veto(object? sender, WindowClosingEventArgs e) => e.Cancel = true;
            try {
                prefs.ClearCacheOnQuit = prefs.DeleteAutoSaveOnClose = false;
                doc.ExecuteCmd(new LoadProjectNotification(Core.Format.Ustx.Create()));
                doc.Recovered = true;
                prefs.RecoveryPath = recovery;
                window.Show();
                window.Closing += Veto;
                Discard();
                Assert.True(window.IsVisible);
                Assert.Equal(recovery, prefs.RecoveryPath);
                window.Closing -= Veto;
                Discard();
                Assert.False(window.IsVisible);
                Assert.Empty(prefs.RecoveryPath);
            } finally {
                window.Closing -= Veto;
                window.Closing -= window.WindowClosing;
                if (window.IsVisible) window.Close();
                doc.ExecuteCmd(new LoadProjectNotification(previous));
                (prefs.RecoveryPath, prefs.ClearCacheOnQuit, prefs.DeleteAutoSaveOnClose, doc.Recovered) = saved;
            }
        });

        [Fact]
        public async Task StalledNetMQCleanupCannotKeepTheEditorAlive() {
            using var release = new ManualResetEventSlim();
            var finished = new TaskCompletionSource<(bool Block, bool Background, bool Released)>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            try {
                App.Program.CleanupNetMQ(block => {
                    bool released = release.Wait(TimeSpan.FromSeconds(5));
                    finished.SetResult((block, Thread.CurrentThread.IsBackground, released));
                });
                Assert.False(finished.Task.IsCompleted);
            } finally {
                release.Set();
            }
            var result = await finished.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.False(result.Block);
            Assert.True(result.Background);
            Assert.True(result.Released);
        }
    }
}
