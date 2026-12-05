using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.VisualTree;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels.Assistant;
using OpenUtau.App.Views;
using Xunit;

namespace OpenUtau.UiTest {
    public class AssistantMarkdownTest {
        [Fact]
        public void ConversationUsesMarkdownForBothSpeakers() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var sidebar = new AssistantSidebar();
            var window = new Window { Width = 380, Height = 680, Content = sidebar };
            try {
                window.Show();
                var chat = sidebar.ViewModel.Chat;
                chat.Messages.Clear();
                chat.Messages.Add(AssistantMessageViewModel.User("查看 **主唱**"));
                var answer = AssistantMessageViewModel.Assistant("## 建议\n\n");
                chat.Messages.Add(answer);
                HeadlessUi.Flush();
                answer.AppendText("1. 检查 `DYN`");
                HeadlessUi.Flush();
                var views = sidebar.GetVisualDescendants().OfType<MarkdownView>().Where(v => v.IsEffectivelyVisible).ToArray();
                Assert.Equal(2, views.Length);
                var blocks = views.SelectMany(v => v.GetVisualDescendants().OfType<SelectableTextBlock>()).ToArray();
                Assert.Contains(blocks, t => t.Inlines?.Text == "查看 主唱");
                Assert.Contains(blocks, t => t.Inlines?.Text == "建议");
                Assert.Contains(blocks, t => t.Inlines?.Text == "检查 DYN");
            } finally { window.Close(); }
        });

        [Theory]
        [InlineData(1.0)]
        [InlineData(1.5)]
        [InlineData(2.0)]
        public void BothLinesFitInEverySkillRow(double scale) => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var window = new AssistantExtensionsDialog { Width = 680, Height = 500 };
            window.SetRenderScaling(scale);
            try {
                window.Show();
                HeadlessUi.Flush();
                var list = window.FindControl<ListBox>("SkillList")!;
                var rows = list.GetVisualDescendants().OfType<ListBoxItem>().ToArray();
                Assert.NotEmpty(rows);
                foreach (var row in rows) {
                    var lines = row.GetVisualDescendants().OfType<TextBlock>().ToArray();
                    Assert.Equal(2, lines.Length);
                    foreach (var line in lines) {
                        line.Measure(new Size(line.Bounds.Width, double.PositiveInfinity));
                        var bottom = line.TranslatePoint(new Point(0, line.DesiredSize.Height), row)!.Value.Y;
                        Assert.True(bottom <= row.Bounds.Height - row.Padding.Bottom + 1);
                    }
                }
                if (scale == 1.5) HeadlessUi.SaveScreenshot(window, "SkillMarkdown-150");
            } finally { window.Close(); }
        });

        [Fact]
        public void RendersSelectableBlocksAndUpdatesAnIncompleteMessage() => HeadlessUi.Run(() => {
            var markdown = new MarkdownView { Text = "## 标题\n\n**" };
            var window = new Window { Width = 300, Height = 480, Content = markdown };
            try {
                window.Show();
                HeadlessUi.Flush();
                markdown.Text += "粗体** 与 `代码`\n\n1. 第一个\n2. 第二个\n\n> 引用\n\n```text\n**原样**\n```\n\n|键|值|\n|---|---|\n|a|b|\n\n![封面](file:///missing.png)";
                HeadlessUi.Flush();
                var labels = markdown.GetVisualDescendants().OfType<SelectableTextBlock>().ToArray();
                Assert.Contains(labels, t => t.Inlines?.Text == "标题" && t.FontWeight == FontWeight.SemiBold);
                var body = Assert.Single(labels.Where(t => t.Inlines?.Text == "粗体 与 代码"));
                Assert.Contains(body.Inlines!.OfType<Span>(), s => s.FontWeight == FontWeight.Bold);
                Assert.Contains(body.Inlines!.OfType<Run>(), r => r.Classes.Contains("code"));
                Assert.Contains(labels, t => t.Classes.Contains("code") && t.Text!.TrimEnd() == "**原样**");
                Assert.Contains(labels, t => t.Inlines?.Text == "引用");
                Assert.Equal(4, markdown.GetVisualDescendants().OfType<Border>().Count(b => b.Classes.Contains("cell")));
                Assert.Empty(markdown.GetVisualDescendants().OfType<Image>());
                markdown.Text = "";
                HeadlessUi.Flush();
                Assert.Empty(markdown.GetVisualDescendants().OfType<SelectableTextBlock>());
            } finally { window.Close(); }
        });
    }
}
