using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using OpenUtau.App.SingerPlugins;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Api;
using OpenUtau.Core.Util;
using OpenUtauMobile.Plugin.Abstractions;
using Serilog;

namespace OpenUtau.App.Views {
    public partial class MainWindow {
        async void OnInstallPlugin(object? sender, RoutedEventArgs args) {
            try {
                var files = await FilePicker.OpenFiles(this, "singerplugin.install", null,
                    new FilePickerFileType(".NET DLL") { Patterns = ["*.dll", "*.DLL"] });
                if (files != null) await InstallPluginsAsync(files);
            } catch (Exception e) {
                await MessageBox.ShowError(this, e);
            }
        }

        void OnOpenPluginsFolder(object? sender, RoutedEventArgs args) => OS.OpenFolder(PathManager.Inst.PluginsPath);

        async Task InstallPluginsAsync(IEnumerable<string> paths) {
            var installed = new List<string>();
            foreach (var path in paths.Distinct()) {
                try {
                    string name = Path.GetFileName(path);
                    if (!name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                            SingerPluginHost.IsHostAssembly(Path.GetFileNameWithoutExtension(name))) {
                        throw new InvalidDataException(name);
                    }
                    // Keep the inspected handle open through confirmation. Do not execute anything until restart.
                    await using var source = File.OpenRead(path);
                    SingerPluginHost.Inspect(source, installing: true);
                    bool replace = File.Exists(Path.Combine(PathManager.Inst.PluginsPath, name));
                    string prompt = path + "\n\n" + ThemeManager.GetString("singerplugin.trust");
                    if (replace) prompt += "\n\n" + ThemeManager.GetString("singerplugin.replace");
                    if (await MessageBox.Show(this, prompt, ThemeManager.GetString("singerplugin.install"),
                            MessageBox.MessageBoxButtons.OkCancel) != MessageBox.MessageBoxResult.Ok) continue;
                    source.Position = 0;
                    await PhonemizerInstaller.InstallAsync(source, name, replace);
                    installed.Add(name);
                } catch (Exception e) {
                    Log.Error(e, "Failed to install plugin {Path}", path);
                    await MessageBox.ShowError(this, e, Path.GetFileName(path));
                }
            }
            if (installed.Count > 0) {
                await MessageBox.Show(this, string.Join("\n", installed) + "\n\n" + ThemeManager.GetString("singerplugin.restart"),
                    ThemeManager.GetString("singerplugin.menu"), MessageBox.MessageBoxButtons.Ok);
            }
        }

        async void OnSingerPluginsReady(object? sender, EventArgs args) {
            Opened -= OnSingerPluginsReady;
            foreach (var plugin in SingerPluginHost.Instance.Plugins) {
                var group = new MenuItem { Header = plugin.Descriptor.DisplayName };
                foreach (var installer in plugin.Installers) {
                    var item = new MenuItem { Header = installer.Descriptor.DisplayName };
                    item.Click += async (_, _) => await PickSingerPackageAsync(installer);
                    group.Items.Add(item);
                }
                try {
                    var context = new PluginWebSettingsContext(plugin.Storage, plugin);
                    if (await plugin.Instance.GetWebSettingsAsync(context, CancellationToken.None) is { } settings) {
                        var item = new MenuItem { Header = settings.Title };
                        item.Click += async (_, _) => await OpenPluginSettingsAsync(plugin);
                        group.Items.Add(item);
                    }
                } catch (Exception e) {
                    Log.Warning(e, "Could not query settings for {PluginId}", plugin.Id);
                }
                group.IsEnabled = group.Items.Count > 0;
                SingerPluginsMenu.Items.Add(group);
            }
        }

        async Task OpenPluginSettingsAsync(PluginRegistration plugin) {
            try {
                var context = new PluginWebSettingsContext(plugin.Storage, plugin);
                if (await plugin.Instance.GetWebSettingsAsync(context, CancellationToken.None) is not { } settings) return;
                Directory.CreateDirectory(plugin.Storage.DataDirectory);
                bool reload;
                await using (var session = await plugin.Instance.OpenWebSettingsAsync(context, CancellationToken.None)) {
                    var address = session.Address;
                    if (!address.IsAbsoluteUri || !address.IsLoopback || address.UserInfo.Length != 0 ||
                            (address.Scheme != Uri.UriSchemeHttp && address.Scheme != Uri.UriSchemeHttps)) {
                        throw new InvalidDataException(ThemeManager.GetString("singerplugin.settings"));
                    }
                    OS.OpenWeb(address.AbsoluteUri);
                    await MessageBox.Show(this, ThemeManager.GetString("singerplugin.browser"), settings.Title, MessageBox.MessageBoxButtons.Ok);
                    reload = session.ReloadResourcesOnClose;
                }
                if (reload) DocManager.Inst.ExecuteCmd(new SingersChangedNotification());
            } catch (Exception e) {
                await MessageBox.ShowError(this, e, plugin.Descriptor.DisplayName);
            }
        }

        static IEnumerable<string> SingerPackageExtensions() => SingerPluginHost.Instance.Installers
            .SelectMany(item => item.Descriptor.Extensions).Distinct(StringComparer.OrdinalIgnoreCase);

        internal async Task PickSingerPackageAsync(PluginInstaller? installer = null) {
            try {
                var filter = new FilePickerFileType(installer?.Descriptor.DisplayName ?? FilePicker.ArchiveFiles.Name) {
                    Patterns = installer == null
                        ? [.. FilePicker.ArchiveFiles.Patterns!, .. SingerPackageExtensions().Select(ext => "*" + ext)]
                        : [.. installer.Descriptor.Extensions.Select(ext => "*" + ext)],
                };
                string? path = await FilePicker.OpenFileAboutSinger(this, "menu.tools.singer.install", filter);
                if (path != null) await InstallSingerPackageAsync(path, installer);
            } catch (Exception e) {
                await MessageBox.ShowError(this, e);
            }
        }

        async Task InstallSingerPackageAsync(string path, PluginInstaller? installer = null) {
            try {
                if (installer == null) {
                    if (path.EndsWith(Core.Vogen.VogenSingerInstaller.FileExt, StringComparison.OrdinalIgnoreCase)) {
                        Core.Vogen.VogenSingerInstaller.Install(path);
                        return;
                    }
                    if (path.EndsWith(PackageManager.OudepExt, StringComparison.OrdinalIgnoreCase)) {
                        await PackageManager.Inst.InstallFromFileAsync(path);
                        return;
                    }
                    var matches = SingerPluginHost.Instance.Installers.Where(item => item.Descriptor.Extensions
                        .Any(ext => path.EndsWith(ext, StringComparison.OrdinalIgnoreCase))).ToList();
                    bool standard = FilePicker.ArchiveFiles.Patterns!.Any(pattern => path.EndsWith(pattern[1..], StringComparison.OrdinalIgnoreCase));
                    if (matches.Count == 1 && !standard) {
                        installer = matches[0];
                    } else if (matches.Count > 0) {
                        int? choice = await ChooseSingerInstallerAsync(path, matches, standard);
                        if (choice == null) return;
                        if (choice >= 0) installer = matches[choice.Value];
                    }
                }
                if (installer != null) {
                    await PluginSingerSetupDialog.InstallAsync(this, installer, path);
                    return;
                }
                var setup = new SingerSetupDialog { DataContext = new SingerSetupViewModel { ArchiveFilePath = path } };
                _ = setup.ShowDialog(this);
                if (setup.Position.Y < 0) setup.Position = setup.Position.WithY(0);
            } catch (Exception e) {
                Log.Error(e, "Failed to install singer {File}", path);
                await MessageBox.ShowError(this, new MessageCustomizableException($"Failed to install singer {path}",
                    $"<translate:errors.failed.installsinger>: {path}", e));
            }
        }

        // A shared extension (notably ZIP) does not grant a plugin access to every archive.
        Task<int?> ChooseSingerInstallerAsync(string path, List<PluginInstaller> matches, bool standard) {
            var panel = new StackPanel { Spacing = 8, Margin = new Thickness(18) };
            var dialog = new Window {
                Title = ThemeManager.GetString("menu.tools.singer.install"), Width = 440, MaxHeight = 520,
                SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Content = new ScrollViewer { Content = panel },
            };
            panel.Children.Add(new TextBlock { Text = Path.GetFileName(path), TextWrapping = Avalonia.Media.TextWrapping.Wrap });
            void AddChoice(string text, int index) {
                var button = new Button { Content = text, HorizontalAlignment = HorizontalAlignment.Stretch };
                button.Click += (_, _) => dialog.Close(index);
                panel.Children.Add(button);
            }
            if (standard) AddChoice(ThemeManager.GetString("singerplugin.standard"), -1);
            for (int i = 0; i < matches.Count; i++) AddChoice(matches[i].Descriptor.DisplayName, i);
            var cancel = new Button { Content = ThemeManager.GetString("button.cancel"), IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right };
            cancel.Click += (_, _) => dialog.Close();
            panel.Children.Add(cancel);
            return dialog.ShowDialog<int?>(this);
        }
    }
}
