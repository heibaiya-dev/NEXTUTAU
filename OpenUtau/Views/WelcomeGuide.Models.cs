using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using OpenUtau.Core;
using Serilog;

namespace OpenUtau.App.Views {
    public partial class WelcomeGuide {
        const int DownloadPage = SetupPage + 1;
        internal Func<string, bool> ResourceReady { get; init; } = ModelAssets.IsReady;
        internal Func<string, IProgress<double>, CancellationToken, Task> InstallResource { get; init; } = ModelAssets.EnsureAsync;
        readonly List<(CheckBox Box, TextBlock Status, ModelResource[] Items)> resourceRows = new();
        readonly HashSet<string> ready = new();
        CancellationTokenSource? download;
        bool checking, retry;
        internal bool ProjectModelsAdded { get; private set; }

        async void ShowResources() {
            Section.Text = "本地资源";
            Headline.Text = "下载模型资源";
            SkipButton.IsVisible = true;
            SkipButton.Content = "跳过，使用时下载";
            BackButton.IsVisible = false;
            NextButton.Content = "开始下载";
            NextButton.IsEnabled = false;
            ResourceStatus.Text = "正在检查本机模型…";
            checking = true;
            foreach (var group in ModelCatalog.All.GroupBy(asset => asset.Group)) {
                var description = group.Key switch {
                    "音频分离" => "UVR-MDX · 提取人声或伴奏",
                    "扒谱与音高识别" => "GAME、RMVPE、CREPE",
                    "备用扒谱算法" => "SOME · 可选的音符识别算法",
                    "声库渲染与节奏" => "HN-SEP、声码器、梅尔频谱、中文节奏",
                    "多语言发音" => "多语种 G2P 模型及波兰语音素器组件",
                    "Vogen" => "普通话和粤语的发音、时长与音高",
                    _ => string.Join("、", group.Select(asset => asset.Name)),
                };
                var box = new CheckBox { IsChecked = true, IsEnabled = false, Classes = { "modelGroup" } };
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
                var labels = new StackPanel { Spacing = 2 };
                labels.Children.Add(new TextBlock { Text = group.Key, FontWeight = FontWeight.SemiBold });
                labels.Children.Add(new TextBlock { Text = description, FontSize = 12, Opacity = .73, TextWrapping = TextWrapping.Wrap });
                var status = new TextBlock { Text = "检查中", FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(status, 1);
                row.Children.Add(labels);
                row.Children.Add(status);
                box.Content = row;
                box.IsCheckedChanged += (_, _) => UpdateRows();
                ResourceGroups.Children.Add(box);
                resourceRows.Add((box, status, group.ToArray()));
            }
            var token = lifetime.Token;
            try {
                var available = await Task.Run(() => ModelCatalog.All.Where(r => ResourceReady(r.Id)).Select(r => r.Id).ToArray(), token);
                if (token.IsCancellationRequested) return;
                ready.UnionWith(available);
            } catch (OperationCanceledException) when (token.IsCancellationRequested) {
                return;
            } catch (Exception error) {
                Log.Warning(error, "Model availability check failed");
                ResourceErrors.Text = "无法检查部分模型，下载时会重新检查。";
                ResourceErrors.IsVisible = true;
            }
            checking = false;
            UpdateRows();
        }

        ModelResource[] SelectedResources() => resourceRows.Where(row => row.Box.IsChecked == true)
            .SelectMany(row => row.Items).Where(r => !ready.Contains(r.Id)).ToArray();

        void UpdateRows() {
            if (checking) return;
            foreach (var (box, status, items) in resourceRows) {
                long bytes = items.Where(item => !ready.Contains(item.Id)).Sum(item => item.Bytes);
                status.Text = bytes == 0 ? "已就绪" : ModelResourcePrompt.Size(bytes);
                box.IsEnabled = bytes > 0 && download == null;
            }
            if (download != null) return;
            var selected = SelectedResources();
            bool complete = ready.Count == ModelCatalog.All.Count;
            SkipButton.IsVisible = !complete;
            NextButton.IsEnabled = selected.Length > 0 || complete;
            NextButton.Content = complete ? "完成" : retry ? "重试下载" : "开始下载";
            ResourceStatus.Text = complete ? "全部模型已就绪，可离线使用这些功能。"
                : selected.Length == 0 ? "请选择要下载的功能，或跳过此步骤。"
                : $"已就绪 {ready.Count}/{ModelCatalog.All.Count} 项  ·  本次下载约 {ModelResourcePrompt.Size(selected.Sum(item => item.Bytes))}";
        }

        async void DownloadSelected() {
            if (download != null) { download.Cancel(); NextButton.IsEnabled = false; return; }
            if (checking) return;
            var selected = SelectedResources();
            if (selected.Length == 0) { Close(); return; }
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            download = cts;
            NextButton.Content = "取消下载";
            SkipButton.IsVisible = false;
            ResourceErrors.IsVisible = false;
            ResourceProgress.Value = 0;
            ResourceProgress.IsVisible = true;
            UpdateRows();
            ResourceStatus.BringIntoView();
            var failures = new List<string>();
            long completed = 0, total = selected.Sum(asset => asset.Bytes);
            try {
                for (int i = 0; i < selected.Length; ++i) {
                    cts.Token.ThrowIfCancellationRequested();
                    int index = i;
                    var asset = selected[i];
                    void Report(double value) {
                        if (download != cts || cts.IsCancellationRequested || i != index) return;
                        ResourceProgress.Value = (completed + asset.Bytes * value) * 100.0 / total;
                        ResourceStatus.Text = $"{i + 1}/{selected.Length}  ·  {asset.Name}  ·  {(value >= .97 ? "校验并安装…" : $"{value:P0}")}";
                    }
                    Report(0);
                    try {
                        await InstallResource(asset.Id, new Progress<double>(Report), cts.Token);
                        ready.Add(asset.Id);
                        ProjectModelsAdded |= asset.Id is not (ModelCatalog.Separation or "game" or "some" or "rmvpe" or Core.Analysis.Crepe.Crepe.ModelPath);
                        completed += asset.Bytes;
                        UpdateRows();
                    } catch (Exception error) when (!cts.IsCancellationRequested) {
                        failures.Add(asset.Name);
                        Log.Warning(error, "Could not prepare model {Id}", asset.Id);
                    }
                }
            } catch (Exception) when (cts.IsCancellationRequested) {
            } finally {
                download = null;
                if (IsVisible) {
                    retry = failures.Count > 0;
                    UpdateRows();
                    ResourceProgress.IsVisible = false;
                    if (cts.IsCancellationRequested) ResourceStatus.Text = "已取消。已完成的资源会保留，稍后可以继续下载。";
                    else if (retry) {
                        ResourceErrors.IsVisible = true;
                        ResourceErrors.Text = $"{failures.Count} 项未完成，请检查网络和磁盘空间后重试。\n{string.Join("、", failures)}";
                    } else if (ready.Count < ModelCatalog.All.Count) {
                        ResourceStatus.Text = "所选模型已就绪。其余资源可在使用时下载。";
                        NextButton.Content = "完成";
                        NextButton.IsEnabled = true;
                        SkipButton.IsVisible = false;
                    }
                }
            }
        }
    }
}
