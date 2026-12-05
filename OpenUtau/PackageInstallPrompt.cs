using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using OpenUtau.App.Views;
using OpenUtau.Core;
using Serilog;

namespace OpenUtau.App {
    /// <summary>
    /// Installs missing registry packages on the user's confirmation, for those in
    /// <see cref="PackageRequirements.Installable"/>; others are left to the Package Manager.
    /// </summary>
    static class PackageInstallPrompt {
        static bool busy;
        static readonly HashSet<string> declined = new HashSet<string>();

        // Explicit transcription requests never redirect to a browser or to the package manager.
        public static async Task<bool> DownloadForTranscriptionAsync(Window parent, IEnumerable<string> ids,
                CancellationToken token = default) {
            var title = ThemeManager.GetString("dialogs.transcribe.caption");
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
            deadline.CancelAfter(TimeSpan.FromMinutes(15));
            var dialog = new Views.MessageBox { Title = title };
            var button = new Button { Content = ThemeManager.GetString("button.cancel"), IsCancel = true };
            dialog.Buttons.Children.Add(button);
            button.Click += (_, _) => {
                button.IsEnabled = false;
                cancel.Cancel();
                dialog.SetProgress("正在取消模型下载…", -1);
            };
            void OnClosing(object? sender, WindowClosingEventArgs e) => cancel.Cancel();
            dialog.Closing += OnClosing;
            dialog.SetProgress("正在获取扒谱模型…", -1);
            _ = dialog.ShowDialog(parent);
            string? error = null;
            try {
                var registry = await PackageManager.Inst.FetchRegistryAsync(deadline.Token);
                foreach (var id in ids.Distinct()) {
                    var software = registry.FirstOrDefault(entry => entry.id == id)
                        ?? throw new InvalidOperationException($"软件包目录没有模型：{id}");
                    dialog.SetProgress($"正在连接下载服务器：{id}", -1);
                    var progress = new Progress<int>(p => {
                        if (!cancel.IsCancellationRequested && dialog.IsVisible) {
                            dialog.SetProgress(p == 100 ? $"正在校验并安装：{id}" : $"正在下载模型：{id}", p == 100 ? -1 : p);
                        }
                    });
                    await PackageManager.Inst.InstallAsync(software, progress, deadline.Token);
                }
                return !cancel.IsCancellationRequested;
            } catch (OperationCanceledException) when (cancel.IsCancellationRequested) {
                return false;
            } catch (Exception e) {
                Log.Error(e, "Failed to download transcription models {ids}", ids);
                error = e is OperationCanceledException or TimeoutException
                    ? "模型下载超时。请检查网络后重试。" : $"无法下载或安装扒谱模型：{e.Message}";
            } finally {
                dialog.Closing -= OnClosing;
                if (dialog.IsVisible) dialog.Close();
            }
            if (error != null && parent.IsVisible) await Views.MessageBox.Show(parent, error, title, Views.MessageBox.MessageBoxButtons.Ok);
            return false;
        }

        /// <summary>
        /// Offers to install whichever of the packages are missing, then pre-renders again. One prompt
        /// at a time; after a failure, packages the user declined this session are not offered again.
        /// </summary>
        public static async Task EnsureInstalledAsync(Window parent, IEnumerable<string> packageIds, bool afterFailure) {
            var missing = packageIds.Distinct().Where(id => PackageManager.Inst.GetInstalledPath(id) == null).ToArray();
            if (missing.Length == 0 || busy || afterFailure && missing.All(declined.Contains)) {
                return;
            }
            busy = true;
            try {
                var registry = missing.All(PackageRequirements.Installable.Contains)
                    ? await PackageManager.Inst.FetchRegistryAsync()
                    : new List<RegistrySoftware>();
                var software = missing.Select(id => registry.FirstOrDefault(s => s.id == id)).ToArray();
                if (software.Contains(null)) {
                    await MessageBox.ShowError(parent, new MissingPackageException(missing));
                    return;
                }
                var result = await MessageBox.Show(parent,
                    string.Format(ThemeManager.GetString("packages.confirm.install.message"), string.Join(", ", software.Select(s => s!.LocalizedName()))),
                    ThemeManager.GetString("packages.confirm.install.caption"),
                    MessageBox.MessageBoxButtons.OkCancel);
                if (result != MessageBox.MessageBoxResult.Ok) {
                    declined.UnionWith(missing);
                    return;
                }
                foreach (var s in software) {
                    string status = string.Format(ThemeManager.GetString("packages.status.installing"), s!.LocalizedName());
                    await PackageManager.Inst.InstallAsync(s, new Progress<int>(p => DocManager.Inst.ExecuteCmd(new ProgressBarNotification(p, $"{status} {p}%"))));
                }
                DocManager.Inst.ExecuteCmd(new PreRenderNotification());
            } catch (Exception e) {
                Log.Error(e, "Failed to install packages {ids}", missing);
                await MessageBox.ShowError(parent, e, ThemeManager.GetString("packages.status.installfailed"));
            } finally {
                busy = false;
            }
        }
    }
}
