using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using OpenUtau.App.Views;
using OpenUtau.Core;
using Serilog;

namespace OpenUtau.App {
    internal static class ModelResourcePrompt {
        public static string Size(long bytes) => bytes >= 1024L * 1024 * 1024
            ? $"{bytes / 1073741824.0:0.00} GiB" : bytes >= 1024 * 1024 ? $"{bytes / 1048576.0:0.#} MiB" : $"{bytes / 1024.0:0.#} KiB";

        // For an explicit action, wait for exactly its missing assets and resume it in place.
        public static async Task<bool> EnsureAsync(Window owner, IEnumerable<string> ids, CancellationToken token = default) {
            if (token.IsCancellationRequested) return false;
            var items = ids.Distinct().Select(ModelCatalog.Get).Where(item => !ModelAssets.IsReady(item.Id)).ToArray();
            if (items.Length == 0) return true;
            if (!owner.IsVisible) return false;
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
            var dialog = new MessageBox { Title = "下载所需模型" };
            var button = new Button { Content = ThemeManager.GetString("button.cancel"), IsCancel = true };
            dialog.Buttons.Children.Add(button);
            button.Click += (_, _) => { button.IsEnabled = false; cancel.Cancel(); };
            void Stop(object? sender, WindowClosingEventArgs e) => cancel.Cancel();
            dialog.Closing += Stop;
            dialog.SetProgress("正在准备模型资源…", -1);
            _ = dialog.ShowDialog(owner);
            string? error = null;
            try {
                foreach (var item in items) {
                    string label = $"{item.Name}  ·  {Size(item.Bytes)}";
                    dialog.SetProgress(label, 0);
                    await ModelAssets.EnsureAsync(item.Id, new Progress<double>(p => {
                        if (dialog.IsVisible && !cancel.IsCancellationRequested)
                            dialog.SetProgress(p >= .97 ? $"正在校验并安装 {item.Name}…" : label, p * 100);
                    }), cancel.Token);
                }
                return !cancel.IsCancellationRequested;
            } catch (OperationCanceledException) when (cancel.IsCancellationRequested) {
                return false;
            } catch (Exception ex) {
                Log.Warning(ex, "On-demand model installation failed");
                error = ex.Message;
            } finally {
                dialog.Closing -= Stop;
                if (dialog.IsVisible) dialog.Close();
            }
            if (owner.IsVisible && !token.IsCancellationRequested) {
                await MessageBox.Show(owner, $"{error}\n可从“帮助 → 模型资源”重新下载。", "下载未完成", MessageBox.MessageBoxButtons.Ok);
            }
            return false;
        }

        // Synchronous G2P requests can arrive once per note. Do not block the audio/phonemizer
        // thread or show a modal dialog for each character. Refresh the current project only.
        public static void Attach(MainWindow window) {
            var lifetime = new CancellationTokenSource();
            var pending = new ConcurrentDictionary<string, byte>();
            var paused = new ConcurrentDictionary<string, DateTime>();
            var sequential = new SemaphoreSlim(1, 1);
            var token = lifetime.Token;
            void Request(string id) {
                if (token.IsCancellationRequested || paused.TryGetValue(id, out var until) && until > DateTime.UtcNow
                    || !pending.TryAdd(id, 0)) return;
                Dispatcher.UIThread.Post(async () => {
                    try {
                        await sequential.WaitAsync(token);
                        try {
                            var item = ModelCatalog.Get(id);
                            var progress = new Progress<double>(p => {
                                if (!token.IsCancellationRequested && pending.ContainsKey(id)) {
                                    DocManager.Inst.ExecuteCmd(new ProgressBarNotification(p * 100, $"正在下载 {item.Name}…"));
                                }
                            });
                            await ModelAssets.EnsureAsync(id, progress, token);
                            if (token.IsCancellationRequested) return;
                            DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, $"{item.Name} 已就绪", autoClearSeconds: 3));
                            DocManager.Inst.ExecuteCmd(new ValidateProjectNotification());
                        } finally { sequential.Release(); }
                    } catch (OperationCanceledException) when (token.IsCancellationRequested) {
                    } catch (Exception ex) {
                        paused[id] = DateTime.UtcNow.AddSeconds(30);
                        Log.Warning(ex, "Could not load model {Model}", id);
                        DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0,
                            $"{ModelCatalog.Get(id).Name} 下载失败，请从“帮助 → 模型资源”重试。", autoClearSeconds: 10));
                    } finally { pending.TryRemove(id, out _); }
                });
            }
            ModelAssets.Requested += Request;
            window.Closed += (_, _) => {
                ModelAssets.Requested -= Request;
                lifetime.Cancel();
                lifetime.Dispose();
            };
        }
    }
}
