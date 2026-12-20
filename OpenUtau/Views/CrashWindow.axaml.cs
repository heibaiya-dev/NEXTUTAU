using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using OpenUtau.Core.Util;

namespace OpenUtau.App.Views {
    public partial class CrashWindow : Window {
        readonly CrashNotice notice;
        readonly Func<Task<string?>> chooseExportFile;
        readonly Action restart;

        public CrashWindow() : this(new CrashNotice(string.Empty, new(CrashSaveState.NoProject))) { }

        internal CrashWindow(CrashNotice notice, Func<Task<string?>>? chooseExportFile = null, Action? restart = null) {
            InitializeComponent();
            this.notice = notice;
            this.chooseExportFile = chooseExportFile ?? ChooseExportFile;
            this.restart = restart ?? CrashViewer.Restart;
            try { Icon = AppBuildAssets.WindowIcon; } catch { }
            if (notice.Recovery.State == CrashSaveState.NativeCrash) {
                Summary.Text = "NEXTUTAU 上次运行时意外退出。";
            }
            bool saved = notice.Recovery.State == CrashSaveState.Saved && !string.IsNullOrWhiteSpace(notice.Recovery.FilePath);
            RecoveryCard.Classes.Set("saved", saved);
            SavedIcon.IsVisible = saved;
            InfoIcon.IsVisible = !saved;
            RecoveryText.Text = notice.RecoveryMessage;
            ReportText.Text = notice.Report;
        }

        async Task<string?> ChooseExportFile() {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions {
                Title = "导出错误报告",
                SuggestedFileName = $"NEXTUTAU-crash-{DateTime.Now:yyyyMMdd-HHmmss}.txt",
                DefaultExtension = "txt",
                FileTypeChoices = [new FilePickerFileType("文本文件") { Patterns = ["*.txt"] }],
                ShowOverwritePrompt = true,
            });
            if (file == null) {
                return null;
            }
            return file.TryGetLocalPath() ?? throw new IOException();
        }

        async void ExportClick(object? sender, RoutedEventArgs args) {
            ExportButton.IsEnabled = false;
            StatusText.IsVisible = false;
            try {
                var path = await chooseExportFile();
                if (path == null) {
                    return;
                }
                // Never allow a text export to replace an original or recovered project.
                if (!string.Equals(Path.GetExtension(path), ".txt", StringComparison.OrdinalIgnoreCase)) {
                    ShowStatus("请选择 .txt 文本文件。");
                    return;
                }
                File.WriteAllText(path, notice.Report, Encoding.UTF8);
                ShowStatus("错误报告已导出。");
            } catch (OperationCanceledException) {
                // Closing the picker is not an error.
            } catch {
                ShowStatus("未能导出报告，请换一个保存位置。");
            } finally {
                ExportButton.IsEnabled = true;
            }
        }

        void RestartClick(object? sender, RoutedEventArgs args) {
            RestartButton.IsEnabled = false;
            try {
                restart();
                Close();
            } catch {
                RestartButton.IsEnabled = true;
                ShowStatus("未能重启应用。请关闭此窗口后手动启动 NEXTUTAU。");
            }
        }

        void CloseClick(object? sender, RoutedEventArgs args) => Close();

        void ShowStatus(string message) {
            StatusText.Text = message;
            StatusText.IsVisible = true;
        }
    }
}
