using System;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using OpenUtau.App.Views;
using Xunit;

namespace OpenUtau.UiTest {
    public class AssistantComposerTest {
        static void WaitFor(Func<bool> condition) {
            Assert.True(SpinWait.SpinUntil(() => { HeadlessUi.Flush(); return condition(); }, TimeSpan.FromSeconds(6)));
            HeadlessUi.Flush();
        }

        [Theory]
        [InlineData(300, 400)]
        [InlineData(460, 720)]
        public void SendWithoutModelOpensModelSettingsAndPreservesDraft(int width, int height) => HeadlessUi.Run(() => {
            if (!OperatingSystem.IsWindows()) return;
            MainWindowTest.InitCore();
            var old = OpenUtau.Core.Util.Preferences.Default;
            OpenUtau.Core.Util.Preferences.Default = new OpenUtau.Core.Util.Preferences.SerializablePreferences { ReduceAnimations = true };
            var panel = new AssistantSidebar();
            var window = new Window { Width = width, Height = height, Content = panel };
            try {
                window.Show();
                HeadlessUi.Flush();
                var chat = panel.ViewModel.Chat;
                Assert.True(chat.NeedsModelSetup);
                chat.Input = "保留原草稿";
                HeadlessUi.Flush();
                Click(window, panel.FindControl<Button>("AgentSendButton")!);
                WaitFor(() => window.OwnedWindows.OfType<AssistantModelDialog>().Any());
                var dialog = Assert.Single(window.OwnedWindows.OfType<AssistantModelDialog>());
                Assert.Empty(chat.Messages);
                Assert.Equal("保留原草稿", chat.Input);
                Assert.Null(panel.FindControl<Control>("AgentSetupLayer"));
                dialog.Close();
                HeadlessUi.Flush();
                Assert.Equal("保留原草稿", chat.Input);
                Assert.Empty(chat.Messages);
                Assert.True(panel.FindControl<StackPanel>("AgentProviderOffer")!.IsEffectivelyVisible);
            } finally {
                window.Close();
                OpenUtau.Core.Util.Preferences.Default = old;
                OpenUtau.Core.Util.Preferences.Save();
            }
        });

        static void Click(Window window, Control target) {
            var center = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), window);
            Assert.NotNull(center);
            window.MouseDown(center.Value, MouseButton.Left);
            window.MouseUp(center.Value, MouseButton.Left);
            HeadlessUi.Flush();
        }

        static void Press(Window window, Key key, RawInputModifiers modifiers) {
            window.KeyPress(key, modifiers, PhysicalKey.Enter, null);
            HeadlessUi.Flush();
        }

        [Fact]
        public void EnterWithoutAModelOpensSettingsAndPreservesTheDraftAndNewlineShortcuts() {
            HeadlessUi.Run(() => {
                MainWindowTest.InitCore();
                HeadlessUi.Errors.Clear();
                var window = new MainWindow { Width = 1280, Height = 800 };
                try {
                    window.Show();
                    window.InitProject();
                    ((OpenUtau.App.ViewModels.MainWindowViewModel)window.DataContext!).Page = 1;
                    HeadlessUi.Flush();
                    Click(window, window.FindControl<Button>("AssistantToggleButton")!);
                    var panel = Assert.IsType<AssistantSidebar>(window.FindControl<AssistantSidebar>("AssistantPanel"));
                    var input = Assert.IsType<TextBox>(panel.FindControl<TextBox>("ChatInputBox"));
                    var chat = panel.ViewModel.Chat;
                    input.Focus();
                    HeadlessUi.Flush();
                    Assert.True(input.IsFocused);

                    input.Text = "回车发送测试";
                    HeadlessUi.Flush();
                    int before = chat.Messages.Count;
                    Press(window, Key.Enter, RawInputModifiers.None);
                    Assert.Equal(before, chat.Messages.Count);
                    Assert.Equal("回车发送测试", chat.Input);
                    WaitFor(() => window.OwnedWindows.OfType<AssistantModelDialog>().Any());
                    Assert.Single(window.OwnedWindows.OfType<AssistantModelDialog>()).Close();
                    HeadlessUi.Flush();
                    Assert.True(panel.FindControl<StackPanel>("AgentProviderOffer")!.IsEffectivelyVisible);
                    Assert.Null(panel.FindControl<Control>("AgentSetupLayer"));
                    Assert.Equal("回车发送测试", input.Text);
                    input.Focus();

                    input.Text = "第一行";
                    input.CaretIndex = input.Text.Length;
                    HeadlessUi.Flush();
                    Press(window, Key.Enter, RawInputModifiers.Shift);
                    Assert.EndsWith("\n", input.Text, StringComparison.Ordinal);
                    Press(window, Key.Enter, RawInputModifiers.Control);
                    Assert.Equal(2, input.Text.Count(character => character == '\n'));
                } finally {
                    window.Close();
                }
            });
        }
    }
}
