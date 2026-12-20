using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using OpenUtau.App.Views;
using Xunit;

namespace OpenUtau.UiTest {
    public class AssistantComposerTest {
        [Theory]
        [InlineData(300, 400)]
        [InlineData(460, 720)]
        public void SetupFromSendSelectsModelAndDoesNotTransmitDraft(int width, int height) => HeadlessUi.Run(() => {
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
                var setup = Assert.IsType<YegouSetupPanel>(panel.FindControl<ContentControl>("AgentSetupHost")!.Content);
                HeadlessUi.SaveScreenshot(window, $"YegouConnect-{width}");
                Click(window, setup.FindControl<Button>("SwitchButton")!);
                setup.FindControl<TextBox>("KeyBox")!.Text = "fake-key";
                setup.FindControl<TextBox>("ModelId")!.Text = "glm-5.3";
                HeadlessUi.Flush();
                var use = panel.FindControl<Button>("AgentSetupUse")!;
                Assert.True(use.IsEffectivelyVisible);
                Click(window, use);
                Assert.True(chat.IsModelConfigured);
                Assert.False(chat.NeedsModelSetup);
                Assert.Equal("glm-5.3", chat.CurrentModel!.Model);
                Assert.Equal(1000000, chat.CurrentModel.ContextWindow);
                Assert.Equal("保留原草稿", chat.Input);
                Assert.Empty(chat.Messages);
                Assert.False(panel.FindControl<StackPanel>("AgentProviderOffer")!.IsEffectivelyVisible);
                Assert.Null(panel.FindControl<ContentControl>("AgentSetupHost")!.Content);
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
        public void EnterWithoutAModelOffersSetupAndPreservesTheDraftAndNewlineShortcuts() {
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
                    Assert.True(panel.FindControl<Grid>("AgentSetupLayer")!.IsEffectivelyVisible);
                    var setup = Assert.IsType<YegouSetupPanel>(panel.FindControl<ContentControl>("AgentSetupHost")!.Content);
                    Assert.True(setup.FindControl<Button>("RegisterButton")!.IsEffectivelyVisible);
                    Assert.True(setup.FindControl<Button>("LoginButton")!.IsEffectivelyVisible);
                    Click(window, panel.FindControl<Button>("AgentSetupLater")!);
                    Assert.True(panel.FindControl<StackPanel>("AgentProviderOffer")!.IsEffectivelyVisible);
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
