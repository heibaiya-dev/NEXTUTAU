using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace OpenUtau.App.Views {
    sealed class SkillImportDialog : Window {
        public enum Source { None, File, Git }
        public SkillImportDialog() {
            Title = "添加 skill"; Width = 420; SizeToContent = SizeToContent.Height; WindowStartupLocation = WindowStartupLocation.CenterOwner; CanResize = false;
            AssistantFormSizing.Apply(this);
            var file = new Button { Content = "选择本地文件（Markdown / ZIP）", HorizontalAlignment = HorizontalAlignment.Stretch };
            var git = new Button { Content = "从 Git 仓库克隆…", HorizontalAlignment = HorizontalAlignment.Stretch };
            var cancel = new Button { Content = "取消", HorizontalAlignment = HorizontalAlignment.Right };
            file.Click += (_, _) => Close(Source.File);
            git.Click += (_, _) => Close(Source.Git);
            cancel.Click += (_, _) => Close(Source.None);
            Content = new StackPanel { Margin = new Thickness(18), Spacing = 10, Children = {
                new TextBlock { Text = "仅导入技能的 Markdown 正文，不运行脚本。", TextWrapping = TextWrapping.Wrap }, file, git, cancel,
            } };
        }
        public static Task<string?> AskForRepository(Window owner) {
            var dialog = new Window { Title = "从 Git 仓库导入", Width = 450, SizeToContent = SizeToContent.Height, CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner };
            AssistantFormSizing.Apply(dialog);
            var input = new TextBox { PlaceholderText = "https://github.com/owner/repo.git" };
            Avalonia.Automation.AutomationProperties.SetName(input, "Git 仓库地址");
            var accept = new Button { Content = "克隆并导入", Classes = { "accent" }, IsDefault = true };
            var cancel = new Button { Content = "取消", IsCancel = true };
            accept.Click += (_, _) => dialog.Close(input.Text?.Trim());
            cancel.Click += (_, _) => dialog.Close(null);
            dialog.Content = new StackPanel { Margin = new Thickness(18), Spacing = 10, Children = {
                new TextBlock { Text = "输入公开的 HTTPS Git 仓库地址。", TextWrapping = TextWrapping.Wrap }, input,
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Children = { cancel, accept } },
            } };
            dialog.Opened += (_, _) => input.Focus();
            return dialog.ShowDialog<string?>(owner);
        }
    }
}
