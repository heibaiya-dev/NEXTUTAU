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
        public void EnterSendsWhileShiftOrCtrlEnterInsertsNewline() {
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
                    for (int i = 0; i < 100 && chat.Messages.Count == before; i++) {
                        HeadlessUi.Flush();
                        Thread.Sleep(20);
                    }
                    Assert.True(chat.Messages.Count > before, "回车没有触发发送");
                    Assert.Contains(chat.Messages, message => message.Text.Contains("请先选择并启用模型", StringComparison.Ordinal));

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
