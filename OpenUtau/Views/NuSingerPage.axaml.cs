using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using OpenUtau.App.ViewModels;
using OpenUtau.Classic;
using OpenUtau.Core;
using OpenUtau.Core.Nu;
using Serilog;

namespace OpenUtau.App.Views {
    public partial class NuSingerPage : UserControl {
        sealed record Installed(string Root, NuSingerDefinition Definition) {
            public string Label { get; set; } = string.IsNullOrWhiteSpace(Definition.Author)
                ? Definition.Name : $"{Definition.Name} · {Definition.Author}";
            public override string ToString() => Label;
        }

        static readonly FilePickerFileType ImageFiles = new("图片") {
            Patterns = ["*.png", "*.jpg", "*.jpeg", "*.bmp", "*.gif", "*.webp"],
        };
        readonly NuSingerPageViewModel model = new();
        NuSingerBank[] banks = [];
        Installed? current;
        Window Host => TopLevel.GetTopLevel(this) as Window ?? throw new InvalidOperationException("请重新打开设置窗口。");

        public NuSingerPage() {
            InitializeComponent();
            DataContext = model;
            SizeChanged += (_, e) => EditorPanel.Classes.Set("compact", e.NewSize.Width < 450);
            Loaded += async (_, _) => {
                if (Design.IsDesignMode) return;
                await RunAsync("读取声库", async () => {
                    if (model.IsDirty) await LoadPreviewsAsync();
                    else await LoadCatalogAsync(current);
                    return null;
                });
            };
            Unloaded += (_, _) => {
                foreach (var image in model.Artwork) image.SetImage(image.FilePath, null);
            };
        }

        async Task RunAsync(string action, Func<Task<string?>> run, bool footer = false) {
            if (model.IsBusy) return;
            model.IsBusy = true;
            model.FooterStatus = footer;
            model.IsError = false;
            model.Status = $"正在{action}…";
            try {
                model.Status = await run() ?? "";
            } catch (Exception error) {
                Log.Warning(error, "NU SINGER {Action}", action);
                var detail = error switch {
                    UnauthorizedAccessException => "没有权限访问所选文件或文件夹，请检查权限或改选其他位置。",
                    FileNotFoundException or DirectoryNotFoundException => "文件或文件夹已移动，请重新选择。",
                    InvalidDataException when action == "安装 NU SINGER" => "文件不完整或格式不受支持，请选择有效的 .nus 文件。",
                    _ => error.Message,
                };
                model.IsError = true;
                model.Status = $"{action}失败。{detail}";
            } finally {
                model.IsBusy = false;
            }
            if (footer && model.Status.Length > 0) {
                Dispatcher.UIThread.Post(() => FooterFeedback.BringIntoView(), DispatcherPriority.Loaded);
            }
        }

        async Task LoadCatalogAsync(Installed? selected) {
            var singers = SingerManager.Inst.Singers;
            var catalog = await Task.Run(() => {
                var installed = PathManager.Inst.SingersPaths.SelectMany(root => NuSingerPackage.LoadInstalled(root)
                    .Select(definition => new Installed(root, definition))).OrderBy(item => item.Label).ToArray();
                foreach (var item in installed.GroupBy(item => item.Label).Where(g => g.Count() > 1).SelectMany(g => g)) {
                    item.Label += $" · {item.Definition.Id[..8]}";
                }
                var local = singers.Values.Where(s => !s.Id.StartsWith("nu:", StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrEmpty(s.Location) && File.Exists(Path.Combine(s.Location, VoicebankLoader.kCharTxt)))
                    .OrderBy(s => s.LocalizedName)
                    .Select(s => new NuSingerBank(s.Id, s.LocalizedName == s.Id ? s.Id : $"{s.LocalizedName} · {s.Id}", s))
                    .ToArray();
                return (installed, local);
            });
            banks = catalog.local;
            InstalledBox.ItemsSource = catalog.installed;
            InstalledBox.IsEnabled = catalog.installed.Length > 0;
            InstalledBox.PlaceholderText = catalog.installed.Length == 0 ? "暂无已安装的聚合声库" : "选择已安装的聚合声库";
            var match = catalog.installed.FirstOrDefault(item => item.Definition.DirectoryPath == selected?.Definition.DirectoryPath);
            await EditAsync(match);
        }

        async Task EditAsync(Installed? selected) {
            var definition = selected?.Definition ?? new NuSingerDefinition();
            var missing = await Task.Run(() => definition.Members.Select(member => member.BankPath)
                .Where(path => path.Length > 0 && !File.Exists(Path.Combine(path, VoicebankLoader.kCharTxt))).ToHashSet());
            current = selected;
            InstalledBox.SelectedItem = selected;
            ToolTip.SetTip(InstalledBox, selected?.Definition.DirectoryPath);
            model.Edit(definition, banks, missing);
            await LoadPreviewsAsync();
        }

        async Task<bool> ConfirmAsync(string text, string title) =>
            await MessageBox.Show(Host, text, title, MessageBox.MessageBoxButtons.YesNo) == MessageBox.MessageBoxResult.Yes;

        async Task SwitchAsync(Installed? selected) {
            await RunAsync("切换声库", async () => {
                if (model.IsDirty && !await ConfirmAsync("当前更改尚未保存。要放弃更改并继续吗？", "切换聚合声库")) {
                    InstalledBox.SelectedItem = current;
                    return null;
                }
                await EditAsync(selected);
                return null;
            });
        }

        async void SelectInstalled(object? sender, SelectionChangedEventArgs e) {
            if (!model.IsBusy && sender is ComboBox { SelectedItem: Installed selected } && selected != current) {
                await SwitchAsync(selected);
            }
        }

        async void NewClicked(object? sender, RoutedEventArgs e) => await SwitchAsync(null);

        void AddMemberClicked(object? sender, RoutedEventArgs e) {
            model.AddMember();
            Dispatcher.UIThread.Post(() => MemberList.ContainerFromIndex(model.Members.Count - 1)?.BringIntoView(), DispatcherPriority.Loaded);
        }

        void RemoveClicked(object? sender, RoutedEventArgs e) {
            if (sender is Button { DataContext: NuSingerMemberViewModel row }) model.RemoveMember(row);
        }

        void DefaultClicked(object? sender, RoutedEventArgs e) {
            if (sender is Button { DataContext: NuSingerMemberViewModel row }) {
                model.MakeDefault(row);
                Dispatcher.UIThread.Post(() => MemberList.ContainerFromIndex(0)?.BringIntoView(), DispatcherPriority.Loaded);
            }
        }

        async Task<string?> PickAsync(string title, FilePickerFileType type) {
            using var file = (await Host.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions {
                Title = title, AllowMultiple = false, FileTypeFilter = [type],
            })).FirstOrDefault();
            if (file == null) return null;
            return file.TryGetLocalPath() ?? throw new IOException("请选择本机上的文件。");
        }

        static Task<Bitmap> DecodeAsync(string path) => Task.Run(() => {
            using var stream = File.OpenRead(path);
            return Bitmap.DecodeToHeight(stream, 160);
        });

        async Task LoadPreviewsAsync() {
            foreach (var image in model.Artwork) {
                if (!IsLoaded || image.FilePath.Length == 0) continue;
                try {
                    var preview = await DecodeAsync(image.FilePath);
                    if (IsLoaded) image.SetImage(image.FilePath, preview);
                    else preview.Dispose();
                } catch (Exception error) {
                    // A damaged preview should not prevent recovery of the rest of the definition.
                    Log.Warning(error, "Unable to preview NU SINGER artwork {Path}", image.FilePath);
                }
            }
        }

        async void ChooseImageClicked(object? sender, RoutedEventArgs e) {
            if (sender is not Button { DataContext: NuSingerArtwork image }) return;
            await RunAsync($"选择{image.Title}", async () => {
                var path = await PickAsync($"选择{image.Title}", ImageFiles);
                if (path == null) return null;
                try {
                    var preview = await DecodeAsync(path);
                    if (IsLoaded) image.SetImage(path, preview);
                    else preview.Dispose();
                } catch (Exception error) {
                    throw new InvalidDataException("无法读取图片，请尝试其他 PNG 或 JPEG 文件。", error);
                }
                return null;
            }, footer: true);
        }

        void ClearImageClicked(object? sender, RoutedEventArgs e) {
            if (sender is Button { DataContext: NuSingerArtwork image }) image.SetImage("", null);
        }

        async Task<string> RefreshAsync(string root, NuSingerDefinition result, string operation) {
            var saved = new Installed(root, result);
            try {
                DocManager.Inst.ExecuteCmd(new SingersChangedNotification());
                await LoadCatalogAsync(saved);
                return $"已{operation}「{result.Name}」，可在音轨的声库列表中选择。";
            } catch (Exception error) {
                Log.Warning(error, "Failed to refresh NU SINGER after {Operation}", operation);
                current = saved;
                model.Edit(result, banks);
                model.IsError = true;
                return $"「{result.Name}」已{operation}，但声库列表刷新失败。请在路径设置中重新加载声库。";
            }
        }

        async void SaveClicked(object? sender, RoutedEventArgs e) {
            await RunAsync("保存声库", async () => {
                var definition = model.GetDefinition(requireBanks: false);
                var root = current?.Root ?? PathManager.Inst.SingersInstallPath;
                var saved = await Task.Run(() => NuSingerPackage.Save(definition, root));
                return await RefreshAsync(root, saved, "保存");
            }, footer: true);
        }

        async void ExportClicked(object? sender, RoutedEventArgs e) {
            await RunAsync("导出 NU SINGER", async () => {
                var includeBanks = model.IncludeBanks;
                var definition = model.GetDefinition(requireBanks: includeBanks);
                var name = string.Join("_", definition.Name.Split(Path.GetInvalidFileNameChars()));
                using var file = await Host.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions {
                    Title = "导出 NU SINGER", FileTypeChoices = [FilePicker.NUS], DefaultExtension = "nus",
                    SuggestedFileName = name + ".nus", ShowOverwritePrompt = true,
                });
                if (file == null) return null;
                var path = file.TryGetLocalPath() ?? throw new IOException("请选择本机上的保存位置。");
                if (!path.EndsWith(".nus", StringComparison.OrdinalIgnoreCase)) {
                    path += ".nus";
                    if (await Task.Run(() => File.Exists(path)) && !await ConfirmAsync($"「{Path.GetFileName(path)}」已存在。要替换它吗？", "导出 NU SINGER")) return null;
                }
                var singers = SingerManager.Inst.Singers;
                await Task.Run(() => NuSingerPackage.Export(definition, path, singers, includeBanks));
                return $"已导出到 {path}";
            }, footer: true);
        }

        async void InstallClicked(object? sender, RoutedEventArgs e) {
            await RunAsync("安装 NU SINGER", async () => {
                var path = await PickAsync("安装 NU SINGER", FilePicker.NUS);
                if (path == null) return null;
                var info = await Task.Run(() => NuSingerPackage.Inspect(path));
                var embedded = info.Members.Count(member => !string.IsNullOrEmpty(member.BankPath));
                var prompt = $"要安装「{info.Name}」吗？\n\n共 {info.Members.Count} 种语言，其中 {embedded} 种已内嵌声库。";
                if (embedded < info.Members.Count) prompt += "未内嵌的声库需要另行安装。";
                if (model.IsDirty) prompt += "\n\n安装后会打开新声库，当前未保存的更改将丢失。";
                if (!await ConfirmAsync(prompt, "安装 NU SINGER")) return null;
                var root = PathManager.Inst.SingersInstallPath;
                var installed = await Task.Run(() => NuSingerPackage.Install(path, root));
                return await RefreshAsync(root, installed, "安装");
            });
        }
    }
}
