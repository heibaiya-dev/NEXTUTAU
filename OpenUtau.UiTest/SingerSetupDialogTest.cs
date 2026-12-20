using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using OpenUtau.App.ViewModels;
using OpenUtau.App.Views;
using OpenUtau.Classic;
using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.UiTest {
    public class SingerSetupDialogTest {
        static void WaitFor(Func<bool> condition) {
            Assert.True(SpinWait.SpinUntil(() => { HeadlessUi.Flush(); return condition(); }, TimeSpan.FromSeconds(10)));
            HeadlessUi.Flush();
        }

        static void Click(Window window, Button button) {
            var p = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
            Assert.InRange(p.Y, 0, window.Bounds.Height);
            window.MouseDown(p, MouseButton.Left);
            window.MouseUp(p, MouseButton.Left);
            HeadlessUi.Flush();
        }

        [Fact]
        public void DetectsOnOpenAndRechecksManualSettingsBeforeInstalling() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            HeadlessUi.Errors.Clear();
            var temp = Directory.CreateTempSubdirectory("nextutau-singer-ui-");
            var prefs = Preferences.Default;
            var previous = (prefs.AdditionalSingerPath, prefs.InstallToAdditionalSingersPath);
            var dialog = new SingerSetupDialog();
            try {
                var archive = Path.Combine(temp.FullName, "春日音源 CV.zip");
                using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create, Encoding.UTF8)) {
                    void Add(string name, byte[] bytes) {
                        using var output = zip.CreateEntry(name).Open();
                        output.Write(bytes);
                    }
                    Add("character.txt", "name=春日音源"u8.ToArray());
                    Add("C4/oto.ini", "ひかり.wav=ひ,0,50,-120,20,5\n"u8.ToArray());
                    Add("C4/ひかり.wav", Convert.FromBase64String("UklGRiYAAABXQVZFZm10IBAAAAABAAEARKwAAIhYAQACABAAZGF0YQIAAAAAAA=="));
                }
                prefs.AdditionalSingerPath = Path.Combine(temp.FullName, "singers");
                prefs.InstallToAdditionalSingersPath = true;
                var vm = new SingerSetupViewModel { ArchiveFilePath = archive };
                dialog.DataContext = vm;
                dialog.Show();
                WaitFor(() => !vm.IsChecking);
                var install = dialog.FindControl<Button>("InstallButton")!;
                var settings = dialog.FindControl<ToggleButton>("MoreSettings")!;
                var panel = dialog.FindControl<StackPanel>("SettingsPanel")!;
                Assert.True(install.IsEffectivelyEnabled, vm.Warning);
                Assert.False(panel.IsEffectivelyVisible);
                Assert.Empty(dialog.GetVisualDescendants().OfType<Carousel>());
                Assert.Contains("1/1", vm.Status);
                Assert.False(Directory.Exists(prefs.AdditionalSingerPath));
                HeadlessUi.SaveScreenshot(dialog, "VoicebankQuickInstall");
                Click(dialog, settings);
                Assert.True(panel.IsEffectivelyVisible);
                var box = dialog.FindControl<ComboBox>("TextEncodingBox")!;
                Assert.Equal(0, box.SelectedIndex);
                Assert.Contains("ひかり.wav", vm.Preview);
                HeadlessUi.SaveScreenshot(dialog, "VoicebankQuickInstallSettings");
                box.SelectedIndex = Array.IndexOf(vm.EncodingNames, "Shift-JIS");
                WaitFor(() => !vm.IsChecking);
                Assert.False(install.IsEffectivelyEnabled);
                Assert.NotEmpty(vm.Warning);
                var incomplete = dialog.FindControl<CheckBox>("InstallIncomplete")!;
                Assert.True(incomplete.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Bounds.Width > 40));
                HeadlessUi.SaveScreenshot(dialog, "VoicebankQuickInstallWarning");
                box.SelectedIndex = 1;
                box.SelectedIndex = 0;
                WaitFor(() => !vm.IsChecking);
                Assert.True(install.IsEffectivelyEnabled, vm.Warning);
                Click(dialog, settings);
                Click(dialog, install);
                var yaml = Path.Combine(prefs.AdditionalSingerPath, "春日音源 CV", "character.yaml");
                WaitFor(() => !dialog.IsVisible && File.Exists(yaml) && new FileInfo(yaml).Length > 0);
                using var stream = File.OpenRead(yaml);
                Assert.Equal("utf-8", VoicebankConfig.Load(stream).TextFileEncoding);
                Assert.Empty(HeadlessUi.Errors.Snapshot());
            } finally {
                if (dialog.IsVisible) dialog.Close();
                (prefs.AdditionalSingerPath, prefs.InstallToAdditionalSingersPath) = previous;
                temp.Delete(true);
            }
        });
    }
}
