using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Styling;
using OpenUtau.App;
using OpenUtau.App.Views;
using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.UiTest {
    public class CrashWindowTest : IDisposable {
        readonly DirectoryInfo temp = Directory.CreateTempSubdirectory("nextutau-crash-ui-");
        public void Dispose() => temp.Delete(recursive: true);

        [Fact]
        public void RecoveryFromHomeLeavesCrashCopyIntactAndRequiresSaveAs() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var doc = Core.DocManager.Inst;
            var previous = doc.Project;
            var oldPath = Preferences.Default.RecoveryPath;
            bool recovered = doc.Recovered;
            var project = Core.Format.Ustx.Create();
            project.name = "副歌草稿";
            var backup = CrashRecovery.SaveProject(project, temp.FullName);
            Assert.Equal(CrashSaveState.Saved, backup.State);
            var bytes = File.ReadAllBytes(backup.FilePath!);
            var host = new MainWindow();
            try {
                Preferences.Default.RecoveryPath = backup.FilePath!;
                host.Show(); host.InitProject(); host.ShowFirstRunGuide();
                HeadlessUi.Flush();
                Assert.Empty(host.OwnedWindows);
                host.OnWelcomeRecovery(host, new RoutedEventArgs());
                HeadlessUi.Flush();
                Assert.Equal("副歌草稿", doc.Project.name);
                Assert.True(doc.Recovered);
                Assert.False(doc.Project.Saved);
                Assert.True(string.IsNullOrEmpty(doc.Project.FilePath));
                Assert.Equal(bytes, File.ReadAllBytes(backup.FilePath!));
            } finally {
                doc.Recovered = false;
                doc.ExecuteCmd(new Core.LoadProjectNotification(previous));
                host.Close();
                doc.Recovered = recovered;
                Preferences.Default.RecoveryPath = oldPath;
            }
        });

        [Fact]
        public void CrashReportShowsTheCopyAndAvailableActions() => HeadlessUi.Run(() => {
            var notice = new CrashNotice("NEXTUTAU crash report\nreason=application\nrecovery=Saved\n\nSystem.InvalidOperationException\n    at Example.LoadProject()",
                new(CrashSaveState.Saved, Path.Combine("Projects", "副歌草稿-Crashsave.ustx")));
            var viewer = new CrashWindow(notice);
            try {
                viewer.Show();
                HeadlessUi.Flush();
                HeadlessUi.SaveScreenshot(viewer, "CrashReportPreview");
                viewer.FindControl<Button>("CloseButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.False(viewer.IsVisible);
            } finally { if (viewer.IsVisible) viewer.Close(); }
        });

        [Theory]
        [InlineData(320, 430, 1.5, true)]
        [InlineData(660, 544, 1, false)]
        public void ReportAndRecoveryPathStayReadableWithAllActionsOnScreen(int width, int height, double scale, bool dark)
            => HeadlessUi.Run(() => {
                string path = Path.Combine(temp.FullName, new string('长', 75) + CrashRecovery.Suffix);
                var notice = new CrashNotice("NEXTUTAU\n" + new string('A', 2048), new(CrashSaveState.Saved, path));
                var window = new CrashWindow(notice) {
                    Width = width, Height = height,
                    RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light,
                };
                window.SetRenderScaling(scale);
                try {
                    window.Show();
                    HeadlessUi.Flush();
                    Assert.Equal("崩溃了！", window.Title);
                    Assert.Equal("文件已自动保存至\n" + path, window.FindControl<SelectableTextBlock>("RecoveryText")!.Text);
                    Assert.Equal(notice.Report, window.FindControl<SelectableTextBlock>("ReportText")!.Text);
                    Assert.True(HeadlessUi.CountRenderedColors(window) > 10);
                    foreach (var name in new[] { "ExportButton", "RestartButton", "CloseButton" }) {
                        var button = window.FindControl<Button>(name)!;
                        var start = button.TranslatePoint(default, window)!.Value;
                        Assert.True(button.IsVisible && button.Bounds.Height > 0 && button.Bounds.Width > 0);
                        Assert.InRange(start.X, 0, window.Bounds.Width - button.Bounds.Width + 1);
                        Assert.InRange(start.Y, 0, window.Bounds.Height - button.Bounds.Height + 1);
                    }
                } finally { window.Close(); }
            });

        [Theory]
        [InlineData(CrashSaveState.NoProject, "没有打开的工程")]
        [InlineData(CrashSaveState.Failed, "自动保存失败")]
        [InlineData(CrashSaveState.NativeCrash, "上次运行意外中断")]
        public void OnlyARealCopyGetsASuccessMessage(CrashSaveState state, string message) => HeadlessUi.Run(() => {
            var window = new CrashWindow(new CrashNotice("report", new(state)));
            try {
                var text = window.FindControl<SelectableTextBlock>("RecoveryText")!.Text;
                Assert.Contains(message, text);
                Assert.DoesNotContain("文件已自动保存至", text);
                Assert.DoesNotContain("saved", window.FindControl<Border>("RecoveryCard")!.Classes);
            } finally { window.Close(); }
        });

        [Fact]
        public void ExportWritesOnlyTheDisplayedReportAndHandlesCancelOrFailure() => HeadlessUi.Run(() => {
            var project = Path.Combine(temp.FullName, "demo-Crashsave.ustx");
            File.WriteAllText(project, "keep");
            string? destination = null;
            var notice = new CrashNotice("NEXTUTAU\n诊断信息", new(CrashSaveState.Saved, project));
            var window = new CrashWindow(notice, () => Task.FromResult(destination));
            try {
                window.Show();
                var button = window.FindControl<Button>("ExportButton")!;
                var status = window.FindControl<TextBlock>("StatusText")!;
                void Export() => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Export();
                Assert.False(status.IsVisible);
                destination = project;
                Export();
                Assert.Equal("keep", File.ReadAllText(project));
                destination = Path.Combine(temp.FullName, "missing", "report.txt");
                Export();
                Assert.Contains("未能导出", status.Text);
                Assert.True(button.IsEnabled);
                destination = Path.Combine(temp.FullName, "report.txt");
                Export();
                Assert.Equal(notice.Report, File.ReadAllText(destination));
                Assert.Contains("已导出", status.Text);
                Assert.True(window.IsVisible);
            } finally { window.Close(); }
        });

        [Fact]
        public void RestartFailureKeepsViewerOpenForRetry() => HeadlessUi.Run(() => {
            int attempts = 0;
            var window = new CrashWindow(new CrashNotice("report", new(CrashSaveState.NoProject)), restart: () => {
                if (++attempts == 1) throw new IOException();
            });
            try {
                window.Show();
                var button = window.FindControl<Button>("RestartButton")!;
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.True(window.IsVisible);
                Assert.True(button.IsEnabled);
                Assert.Contains("未能重启", window.FindControl<TextBlock>("StatusText")!.Text);
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(2, attempts);
                Assert.False(window.IsVisible);
            } finally { if (window.IsVisible) window.Close(); }
        });

        [Fact]
        public void HandoffConsumesOneNoticeAndNeverPassesReportDataToTheCommandLine() {
            var notice = new CrashNotice("diagnostic information", new(CrashSaveState.Saved, "项目-Crashsave.ustx"), true);
            var token = CrashViewer.WriteNotice(temp.FullName, notice).ToString("N");
            var viewer = CrashViewer.StartInfo("NEXTUTAU.exe", "NEXTUTAU.dll", CrashViewer.ViewerSwitch, token);
            Assert.False(viewer.UseShellExecute);
            Assert.Equal(new[] { "--crash-viewer", token }, viewer.ArgumentList);
            Assert.Null(CrashViewer.ReadNotice(temp.FullName, "../other.txt"));
            Assert.Equal(notice, CrashViewer.ReadNotice(temp.FullName, token));
            Assert.Null(CrashViewer.ReadNotice(temp.FullName, token));
            Assert.Empty(temp.GetFiles());
            var restart = CrashViewer.StartInfo("dotnet.exe", "app dir/NEXTUTAU.dll", CrashViewer.RestartSwitch, "123");
            Assert.Equal(new[] { "app dir/NEXTUTAU.dll", "--restart-after-crash", "123" }, restart.ArgumentList);
        }

        [Fact]
        public void NormalErrorsAndCancellationStayOutOfTheFatalUiPath() {
            var cancelled = new AggregateException(new TaskCanceledException(), new OperationCanceledException());
            Assert.True(UnhandledExceptionGuard.IsCancellation(cancelled));
            Assert.False(UnhandledExceptionGuard.IsNonRecoverable(cancelled));
            Assert.False(UnhandledExceptionGuard.IsNonRecoverable(new InvalidOperationException()));
            Assert.False(UnhandledExceptionGuard.IsNonRecoverable(new IOException()));
            var mixed = new AggregateException(cancelled, new BadImageFormatException());
            Assert.False(UnhandledExceptionGuard.IsCancellation(mixed));
            Assert.True(UnhandledExceptionGuard.IsNonRecoverable(mixed));
            Assert.True(UnhandledExceptionGuard.IsNonRecoverable(new Exception("wrapper", new OutOfMemoryException())));
        }
    }
}
